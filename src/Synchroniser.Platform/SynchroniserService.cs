using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Windlet.Synchroniser.Contracts.Events.Accounting;
using Market = Windlet.Synchroniser.Contracts.Events.Market;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform.Model;

[assembly: InternalsVisibleTo("Tests")]

namespace Windlet.Synchroniser.Platform;

/// <summary>
/// THE Windlet projection (the DotQuant `Synchroniser.Alerts` pattern, by way of Sudio's synchroniser): one service, one flat
/// <see cref="PlatformDoc"/>, one index every account shares, every event of every Windlet stream folded into the document it
/// names (an Account, a Registration, a support message, an administrator), told apart by <c>DocType</c>. Facts a handler
/// needs must be ON THE EVENT; the only lookups are into this same read model (the document to fold onto). It sends no
/// command. THE RULE: a fold that changed a document ends by telling the change stream (<see cref="IChangeStream"/>,
/// Windlet.Ui#136), in one append, what a page or an agent must re-read: a change to the account itself as AccountChanged (the event's
/// name and when, never its data), the market's facts as data, once what they will read is searchable. Every fact is offered,
/// replay included; the stream tells what is after its own checkpoint.
/// </summary>
public partial class SynchroniserService : SyncroniserServiceBase<PlatformDoc>
{
    /// <summary>Documents that belong to nobody yet (a pending registration, an administrator) live in the platform's own partition.</summary>
    public const string PlatformTenantId = "platform-001";

    private readonly IPlatformDataReader _dataReader;
    private readonly IChangeStream _changes;
    private readonly string _fleetTenantId;

    public SynchroniserService(IPlatformDataReader dataReader, SyncroniserParams<PlatformDoc> p, ILogger logger, IChangeStream? changes = null, string fleetTenantId = "fleet-001") : base(p, logger)
    {
        _fleetTenantId = Account(fleetTenantId);
        _dataReader = dataReader;
        _changes = changes ?? NoChangeStream.Instance;
        LiveProcessingHandler += (_, _) => OpenTheStreamOnceSearchable();
    }

    /// <summary>
    /// The hand-over to live flushed the catch-up's writes (WithNoDelay): once none is held, the index is refreshed and the change
    /// stream sends what the replay told, so a node that hears a fact and reads its order at once finds it. Writes Elasticsearch
    /// did not take at the hand-over hold the stream until a flush takes them.
    /// </summary>
    private void OpenTheStreamOnceSearchable()
    {
        if (Indexer is IFlushSignalling { PendingWrites: > 0 } held)
        {
            void Drained()
            {
                if (held.PendingWrites > 0) return;
                held.FlushSucceeded -= Drained;
                Open();
            }
            held.FlushSucceeded += Drained;
            Drained(); // a pass that ended between the check and the subscription
            return;
        }
        Open();

        void Open()
        {
            try { Indexer.WaitForIndex(null); }
            catch (Exception e) { Logger.LogError("The index could not be refreshed before the change stream opened ({Reason}); it is searchable within its refresh interval", e.GetBaseException().Message); }
            _changes.Live();
        }
    }

    protected override Dictionary<string, Action<JsonElement, JsonElement>> CreateHandlers() => new()
    {
        // ── ManagingAccount (Windlet.Accounting): the account, of either kind, and what it holds ──
        { nameof(IndividualOnboardedV1), HandleIndividualOnboardedV1 },
        { nameof(WorkspaceOnboardedV1), HandleWorkspaceOnboardedV1 },
        { nameof(BillingIdentitySetV1), (d, m) => FoldAccount<BillingIdentitySetV1>(d, m, (doc, e, _) =>
            {
                SetBilling(doc, e.LegalName, e.RegistrationNumber, e.AddressLines, e.Country, e.BillingEmail, e.PostalCode, e.State);
                doc.BillingSetAt = e.SetAt;
            }, (e, ctx) => At(e.SetAt, ctx)) },
        // History: the one agent key an account held before it could hold several, which stays the account's default.
        { nameof(ApiKeyGeneratedV1), (d, m) => FoldAccount<ApiKeyGeneratedV1>(d, m, (doc, e, ctx) =>
            {
                doc.KeyHash = e.Hash;
                doc.KeyLabel = e.KeyLabel ?? string.Empty;
                doc.KeyCreatedAt = ctx.Applies;
            }, (_, ctx) => ctx.Applies) },
        { nameof(ApiKeyRevokedV1), (d, m) => FoldAccount<ApiKeyRevokedV1>(d, m, (doc, _, _) => ClearDefaultKey(doc), (e, ctx) => At(e.RevokedAt, ctx)) },
        // A key beside those the account holds, minted on the account page or claimed by an agent; redelivered, the same one.
        { nameof(ApiKeyGeneratedV2), (d, m) => FoldAccount<ApiKeyGeneratedV2>(d, m, (doc, e, ctx) =>
            {
                var keys = ApiKeys(doc);
                if (keys.All(k => k.Id != e.KeyId)) keys.Add(new ApiKeyEntry(e.KeyId, e.KeyLabel ?? string.Empty, e.Hash, ctx.Applies));
                SetApiKeys(doc, keys);
            }, (_, ctx) => ctx.Applies) },
        // Revoked: the gate's read of the account stops answering that key, and the others stand.
        { nameof(ApiKeyRevokedV2), (d, m) => FoldAccount<ApiKeyRevokedV2>(d, m, (doc, e, _) =>
            {
                if (e.KeyId == DefaultKeyId) ClearDefaultKey(doc);
                else SetApiKeys(doc, ApiKeys(doc).Where(k => k.Id != e.KeyId).ToList());
            }, (e, ctx) => At(e.RevokedAt, ctx)) },
        // Closed for good: its keys go with it, and the gate's read of the account says so at once. Its inbox thread's end is told
        // in the same append as the account's change. A person's account then leaves nothing else in the read model (Windlet.Ui#72): what
        // its partition held goes, the closed Account staying for the gates. A workspace's keeps what WorkspaceClosedV1 reads and removes.
        { nameof(AccountClosedV1), (d, m) =>
            {
                AccountEvent[] closed = [];
                FoldAccount<AccountClosedV1>(d, m, (doc, e, ctx) =>
                {
                    doc.ClosedAt = At(e.ClosedAt, ctx);
                    doc.ClosedReason = e.Reason;
                    ClearDefaultKey(doc);
                    SetApiKeys(doc, []);
                    Indexer.Remove(ModelKeyId(OpenAi), doc.Id);
                    closed = CloseThread(AccountOf(ctx), doc.ClosedAt.Value) is { } thread ? [thread] : [];
                    if (doc.Kind != WorkspaceKind) RemoveWhatItLeft(doc.Id);
                }, (e, ctx) => At(e.ClosedAt, ctx), () => closed);
            } },
        { nameof(ObjectStoredV1), HandleObjectStoredV1 },
        { nameof(ObjectDeletedV1), HandleObjectDeletedV1 },
        { nameof(ObjectKeepSetV1), HandleObjectKeepSetV1 },
        { nameof(ModelTagAddedV1), (d, m) => FoldModel<ModelTagAddedV1>(d, m, e => (e.Model, e.Anchor, e.AddedAt), (doc, e) => SetTag(doc, e.Tag, true)) },
        { nameof(ModelTagRemovedV1), (d, m) => FoldModel<ModelTagRemovedV1>(d, m, e => (e.Model, e.Anchor, e.RemovedAt), (doc, e) => SetTag(doc, e.Tag, false)) },
        { nameof(ModelNameSetV1), (d, m) => FoldModel<ModelNameSetV1>(d, m, e => (e.Model, e.Anchor, e.SetAt), (doc, e) => (doc.ModelName, doc.ModelNamed) = (Text(e.Name), true)) },
        // ── Support: the thread on an account, one document per message ──
        { nameof(FeedbackSubmittedV1), (d, m) =>
            {
                var e = d.ToEvent<FeedbackSubmittedV1>();
                PutMessage(m, DocTypes.Feedback, e.FeedbackId, nameof(FeedbackSubmittedV1), doc => { doc.Message = e.Message; doc.Page = Text(e.Page); doc.Email = Text(e.Email); });
            } },
        { nameof(FeedbackSubmittedV2), (d, m) =>
            {
                var e = d.ToEvent<FeedbackSubmittedV2>();
                PutMessage(m, DocTypes.Feedback, e.FeedbackId, nameof(FeedbackSubmittedV2), doc =>
                {
                    doc.Message = e.Message; doc.Page = Text(e.Page);
                    doc.ContextJson = e.Context is { Count: > 0 } ? Flat.Json(e.Context) : null;
                    doc.TrailJson = e.Trail is { Count: > 0 } ? Flat.Json(e.Trail) : null;
                });
            } },
        { nameof(SupportReplyPostedV1), (d, m) =>
            {
                var e = d.ToEvent<SupportReplyPostedV1>();
                PutMessage(m, DocTypes.SupportReply, e.ReplyId, nameof(SupportReplyPostedV1), doc => { doc.Message = e.Message; doc.Email = Text(e.Email); doc.SupportAuthorEmail = Text(e.AuthorEmail); });
            } },
        { nameof(SupportReplyPostedV2), (d, m) =>
            {
                var e = d.ToEvent<SupportReplyPostedV2>();
                PutMessage(m, DocTypes.SupportReply, e.ReplyId, nameof(SupportReplyPostedV2), doc =>
                {
                    doc.Message = e.Message; doc.Email = Text(e.Email); doc.SupportAuthorEmail = Text(e.AuthorEmail); doc.SupportAuthorId = Text(e.AuthorId);
                });
            } },
        { nameof(SupportReplyPostedV3), (d, m) =>
            {
                var e = d.ToEvent<SupportReplyPostedV3>();
                PutMessage(m, DocTypes.SupportReply, e.ReplyId, nameof(SupportReplyPostedV3), doc => { doc.Message = e.Message; doc.SupportEmail = "pending"; });
            } },
        { nameof(SupportReplyEmailedV1), (d, m) => SettleReplyEmail(m, d.ToEvent<SupportReplyEmailedV1>().ReplyId, "sent", nameof(SupportReplyEmailedV1), "SupportReplyEmailed") },
        { nameof(SupportReplyEmailRejectedV1), (d, m) => SettleReplyEmail(m, d.ToEvent<SupportReplyEmailRejectedV1>().ReplyId, "refused", nameof(SupportReplyEmailRejectedV1), "SupportReplyEmailRejected") },
        // ── Collaborating: a workspace's people, SynchroniserService.Workspaces.cs ──
        { nameof(WorkspaceCreatedV1), HandleWorkspaceCreatedV1 },
        { nameof(MemberInvitedV1), HandleMemberInvitedV1 },
        { nameof(MemberJoinedV1), HandleMemberJoinedV1 },
        { nameof(DirectoryConnectedV1), HandleDirectoryConnectedV1 },
        { nameof(DirectoryDisconnectedV1), HandleDirectoryDisconnectedV1 },
        { nameof(MemberIdentityLinkedV1), HandleMemberIdentityLinkedV1 },
        { nameof(MemberAdmittedV1), HandleMemberAdmittedV1 },
        { nameof(InvitationDeclinedV1), HandleInvitationDeclinedV1 },
        { nameof(InvitationCancelledV1), HandleInvitationCancelledV1 },
        { nameof(MemberRemovedV1), HandleMemberRemovedV1 },
        { nameof(MemberLeftV1), HandleMemberLeftV1 },
        { nameof(WorkspaceClosedV1), HandleWorkspaceClosedV1 },
        { nameof(WorkspaceHandedOverV1), HandleWorkspaceHandedOverV1 },
        { nameof(MemberRoleSetV1), HandleMemberRoleSetV1 },
        { nameof(InvitationEmailedV1), HandleInvitationEmailedV1 },
        { nameof(InvitationEmailRejectedV1), HandleInvitationEmailRejectedV1 },
        // ── Memorising (Windlet.Memorising): a workspace's memories of an issue, SynchroniserService.Memorising.cs ──
        { nameof(Contracts.Events.Memorising.MemoryRememberedV1), HandleMemoryRememberedV1 },
        { nameof(Contracts.Events.Memorising.MemoryForgottenV1), HandleMemoryForgottenV1 },
        { nameof(Contracts.Events.Memorising.MemoryRefusedV1), HandleMemoryRefusedV1 },
        // ── Registering: an agent's registration, in the platform's partition until a person decides ──
        { nameof(RegistrationRequestedV1), HandleRegistrationRequestedV1 },
        { nameof(RegistrationApprovedV1), (d, m) => FoldRegistration<RegistrationApprovedV1>(d, m, DocTypes.Registration, (doc, e) => { doc.Status = "approved"; doc.TenantId = Account(e.TenantId); doc.ApprovedAt = e.ApprovedAt; }, e => e.ApprovedAt) },
        { nameof(RegistrationDeniedV1), (d, m) => FoldRegistration<RegistrationDeniedV1>(d, m, DocTypes.Registration, (doc, e) => { doc.Status = "denied"; doc.TenantId = Account(e.TenantId); doc.DeniedAt = e.DeniedAt; }, e => e.DeniedAt) },
        { nameof(RegistrationClaimedV1), (d, m) => FoldRegistration<RegistrationClaimedV1>(d, m, DocTypes.Registration, (doc, e) => { doc.Status = "claimed"; doc.TenantId = Account(e.TenantId); doc.ClaimedAt = e.ClaimedAt; }, e => e.ClaimedAt) },
        // ── An administrator's agent (AdminRegistering, Administering): the request and the key, both in the platform's partition ──
        { nameof(AdminRegistrationRequestedV1), HandleAdminRegistrationRequestedV1 },
        { nameof(AdminRegistrationApprovedV1), (d, m) => FoldRegistration<AdminRegistrationApprovedV1>(d, m, DocTypes.AdminRegistration, (doc, e) => { doc.Status = "approved"; doc.AdminId = e.AdminId; doc.Email = Text(e.AdminEmail); doc.ApprovedAt = e.ApprovedAt; }, e => e.ApprovedAt) },
        { nameof(AdminRegistrationDeniedV1), (d, m) => FoldRegistration<AdminRegistrationDeniedV1>(d, m, DocTypes.AdminRegistration, (doc, e) => { doc.Status = "denied"; doc.AdminId = e.AdminId; doc.DeniedAt = e.DeniedAt; }, e => e.DeniedAt) },
        { nameof(AdminRegistrationClaimedV1), (d, m) => FoldRegistration<AdminRegistrationClaimedV1>(d, m, DocTypes.AdminRegistration, (doc, e) => { doc.Status = "claimed"; doc.AdminId = e.AdminId; doc.ClaimedAt = e.ClaimedAt; }, e => e.ClaimedAt) },
        { nameof(AdminKeyIssuedV1), HandleAdminKeyIssuedV1 },
        { nameof(AdminKeyRevokedV1), HandleAdminKeyRevokedV1 },
        // ── ConfiguringPlatform (Windlet.Accounting): the platform's settings, one document each in the platform's partition ──
        { nameof(PlatformSettingSetV1), HandlePlatformSettingSetV1 },
        { nameof(TenantSettingSetV1), HandleTenantSettingSetV1 },
        { nameof(ModelProviderKeySetV1), HandleModelProviderKeySetV1 },
        { nameof(ModelProviderKeyClearedV1), HandleModelProviderKeyClearedV1 },
        { nameof(TemplateSavedV1), HandleTemplateSavedV1 },
        { nameof(TemplateRemovedV1), HandleTemplateRemovedV1 },
        // ── Funding (Windlet.Accounting): an account's cash, SynchroniserService.Funding.cs ──
        { nameof(CashGrantedV1), (d, m) => HandleCashGrantedV1(d, m) },
        { nameof(CashBoughtV1), (d, m) => HandleCashBoughtV1(d, m) },
        { nameof(CashTakenBackV1), (d, m) => HandleCashTakenBackV1(d, m) },
        { nameof(CashRestoredV1), (d, m) => HandleCashRestoredV1(d, m) },
        { nameof(CashDrawnV1), (d, m) => HandleCashDrawnV1(d, m) },
        // ── Ordering and Hosting (Windlet.Market): the orders and the nodes, SynchroniserService.Market.cs ──
        { nameof(Market.JobQueuedV1), HandleJobQueuedV1 },
        { nameof(Market.JobQueuedV2), HandleJobQueuedV2 },
        { nameof(Market.JobQueuedV3), HandleJobQueuedV3 },
        { nameof(Market.JobQueuedV4), HandleJobQueuedV4 },
        { nameof(Market.JobQueuedV6), HandleJobQueuedV6 },
        { nameof(Market.JobQueuedV7), HandleJobQueuedV7 },
        { nameof(Market.JobListeningV1), HandleJobListeningV1 },
        { nameof(Market.JobQueuedV8), HandleJobQueuedV8 },
        { nameof(Market.JobQueuedV9), HandleJobQueuedV9 },
        { nameof(Market.JobQueuedV10), HandleJobQueuedV10 },
        { nameof(Market.JobQueuedV11), HandleJobQueuedV11 },
        { nameof(Market.ResultLandedV1), HandleResultLandedV1 },
        { nameof(Market.ResultLandedV2), HandleResultLandedV2 },
        { nameof(Market.JobPlacedV1), HandleJobPlacedV1 },
        { nameof(Market.JobPlacedV2), HandleJobPlacedV2 },
        { nameof(Market.JobPlacedV3), HandleJobPlacedV3 },
        { nameof(Market.InputsResolvedV1), HandleInputsResolvedV1 },
        { nameof(Market.InputsResolvedV2), HandleInputsResolvedV2 },
        { nameof(Market.OutputsStoredV1), HandleOutputsStoredV1 },
        { nameof(Market.OutputListedV1), HandleOutputListedV1 },
        { nameof(Market.OutputsStoredV2), HandleOutputsStoredV2 },
        { nameof(Market.OutputsStoredV3), HandleOutputsStoredV3 },
        { nameof(Market.OutputListedV2), HandleOutputListedV2 },
        { nameof(Market.OutputFailedV1), HandleOutputFailedV1 },
        { nameof(Market.OutputForgottenV1), HandleOutputForgottenV1 },
        { nameof(Market.OutputKeepSetV1), HandleOutputKeepSetV1 },
        { nameof(Market.OrderNamedV1), HandleOrderNamedV1 },
        { nameof(Market.JobHeldToNodeV1), HandleJobHeldToNodeV1 },
        { nameof(Market.OutputFileNamedV1), HandleOutputFileNamedV1 },
        { nameof(Market.OrderResultsSetV1), HandleOrderResultsSetV1 },
        { nameof(Market.OutputExpiredV1), HandleOutputExpiredV1 },
        { nameof(Market.JobStoppingV1), HandleJobStoppingV1 },
        { nameof(Market.NodeFactReportedV1), HandleNodeFactReportedV1 },
        { nameof(Market.JobFailedV1), HandleJobFailedV1 },
        { nameof(Market.RunMeteredV1), HandleRunMeteredV1 },
        { nameof(Market.JobRequeuedV1), HandleJobRequeuedV1 },
        { nameof(Market.JobStoppedV1), HandleJobStoppedV1 },
        { nameof(Market.NodeRegisteredV1), HandleNodeRegisteredV1 },
        { nameof(Market.NodeKeyReplacedV1), HandleNodeKeyReplacedV1 },
        { nameof(Market.NodeKeyRevokedV1), HandleNodeKeyRevokedV1 },
        { nameof(Market.NodeStateChangedV1), HandleNodeStateChangedV1 },
        { nameof(Market.NodeOnboardingStartedV1), HandleNodeOnboardingStartedV1 },
        { nameof(Market.NodeOnboardedV1), HandleNodeOnboardedV1 },
        { nameof(Market.NodeOpenedV1), (d, m) => FoldNode<Market.NodeOpenedV1>(d, m, (doc, e, ctx) => { doc.Status = NodeStatuses.Open; return At(e.OpenedAt, ctx); }, WithStatus) },
        { nameof(Market.NodeClosedV1), (d, m) => FoldNode<Market.NodeClosedV1>(d, m, (doc, e, ctx) => { doc.Status = NodeStatuses.Closed; doc.IdleSince = null; return At(e.ClosedAt, ctx); }, WithStatus) },
        { nameof(Market.NodeRetiredV1), HandleNodeRetiredV1 },
        { nameof(Market.NodeSettingSetV1), HandleNodeSettingSetV1 },
        { nameof(Market.NodeIdledV1), (d, m) => FoldNode<Market.NodeIdledV1>(d, m, (doc, e, ctx) => { doc.IdleSince = At(e.Since, ctx); return At(e.IdledAt, ctx); }) },
        { nameof(Market.NodeIdleEndedV1), (d, m) => FoldNode<Market.NodeIdleEndedV1>(d, m, (doc, e, ctx) => { doc.IdleSince = null; return At(e.EndedAt, ctx); }) },
    };

    // ── Account (ManagingAccount, id = the account id, its own partition) ──

    private void HandleIndividualOnboardedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<IndividualOnboardedV1>();
        var account = AccountOf(ctx);
        var at = At(e.OnboardedAt, ctx);
        Indexer.Index(new PlatformDoc
        {
            Id = account, DocType = DocTypes.Account, CorrelationId = ctx.CorrelationId, TenantId = account, Applies = at,
            Kind = "individual", Email = Text(e.Email), CreatedAt = at, KeyLabel = string.Empty
        }, account);
        TellAccount(account, nameof(IndividualOnboardedV1), at);
    }

    private static void SetBilling(PlatformDoc doc, string legalName, string? registrationNumber, List<string>? addressLines, string country, string billingEmail, string? postalCode, string? state)
    {
        doc.LegalName = legalName;
        doc.RegistrationNumber = Text(registrationNumber);
        doc.AddressLinesJson = Flat.Json(addressLines ?? []);
        doc.Country = country;
        doc.BillingEmail = billingEmail;
        doc.BillingPostalCode = Text(postalCode);
        doc.BillingState = Text(state);
    }

    /// <summary>The id of the one key an account held before it could hold several: what a revoke names to end it.</summary>
    private const string DefaultKeyId = "default";

    private sealed record ApiKeyEntry(string Id, string Label, string Hash, DateTime CreatedAt);

    private static List<ApiKeyEntry> ApiKeys(PlatformDoc doc) =>
        doc.ApiKeysJson is { Length: > 0 } json ? JsonSerializer.Deserialize<List<ApiKeyEntry>>(json) ?? [] : [];

    private static void SetApiKeys(PlatformDoc doc, List<ApiKeyEntry> keys)
    {
        doc.ApiKeysJson = keys.Count > 0 ? JsonSerializer.Serialize(keys) : null;
        doc.KeyHashes = keys.Count > 0 ? keys.Select(k => k.Hash).ToList() : null;
    }

    private static void ClearDefaultKey(PlatformDoc doc)
    {
        doc.KeyHash = null;
        doc.KeyLabel = null;
        doc.KeyCreatedAt = null;
    }

    /// <summary>A fact about an account folded onto its document. An account never onboarded is a gap, logged: never a document made from half a history.</summary>
    private void FoldAccount<TEvent>(JsonElement data, JsonElement metadata, Action<PlatformDoc, TEvent, EventContext> apply, Func<TEvent, EventContext, DateTime> appliesOf, Func<AccountEvent[]>? alsoTold = null)
    {
        var ctx = EventContext.From(metadata);
        var account = AccountOf(ctx);
        if (!Load(account, account, DocTypes.Account, typeof(TEvent).Name, out var doc)) return;
        var e = data.ToEvent<TEvent>();
        apply(doc, e, ctx);
        doc.Applies = appliesOf(e, ctx);
        Indexer.Index(doc, account);
        TellAccount(account, typeof(TEvent).Name, doc.Applies, alsoTold?.Invoke() ?? []);
    }

    private void HandleObjectStoredV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<ObjectStoredV1>();
        var account = AccountOf(ctx);
        var at = At(e.StoredAt, ctx);
        Indexer.Index(new PlatformDoc
        {
            Id = ObjectId(e.Key), DocType = DocTypes.StorageObject, CorrelationId = ctx.CorrelationId, TenantId = account, Applies = at, CreatedAt = at,
            Name = e.Key, ObjectBytes = e.Bytes, ObjectUpload = Text(e.Upload), StoredAt = at
        }, account);
        TellStorage(account, nameof(ObjectStoredV1), at);
    }

    private void HandleObjectDeletedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<ObjectDeletedV1>();
        var account = AccountOf(ctx);
        Indexer.Remove(ObjectId(e.Key), account);
        TellStorage(account, nameof(ObjectDeletedV1), At(e.DeletedAt, ctx));
    }

    private void HandleObjectKeepSetV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<ObjectKeepSetV1>();
        var account = AccountOf(ctx);
        if (!Load(ObjectId(e.Key), account, DocTypes.StorageObject, nameof(ObjectKeepSetV1), out var doc)) return;
        var at = At(e.SetAt, ctx);
        (doc.KeepDays, doc.KeepUntil, doc.Applies) = (e.Days, e.Until, at);
        Indexer.Index(doc, account);
        TellStorage(account, nameof(ObjectKeepSetV1), at);
    }

    /// <summary>A fact of a model, folded onto its document (Windlet.Ui#276): one for another anchor than the document holds starts it again, with no tags and no name.</summary>
    private void FoldModel<TEvent>(JsonElement data, JsonElement metadata, Func<TEvent, (string Model, string Anchor, DateTime At)> of, Action<PlatformDoc, TEvent> apply)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<TEvent>();
        var account = AccountOf(ctx);
        var (model, anchor, own) = of(e);
        var at = At(own, ctx);
        var id = ModelId(model);
        if (!_dataReader.TryGet(id, account, out var doc) || doc.DocType != DocTypes.Model || doc.ModelAnchor != anchor)
            doc = new PlatformDoc { Id = id, DocType = DocTypes.Model, CorrelationId = ctx.CorrelationId, TenantId = account, CreatedAt = at, Name = model, ModelAnchor = anchor };
        apply(doc, e);
        doc.Applies = at;
        Indexer.Index(doc, account);
        TellStorage(account, typeof(TEvent).Name, at);
    }

    private static void SetTag(PlatformDoc doc, string tag, bool held)
    {
        var tags = Flat.Parse<List<string>>(doc.ModelTagsJson) ?? [];
        tags.Remove(tag);
        if (held) tags.Add(tag);
        doc.ModelTagsJson = tags.Count == 0 ? null : Flat.Json(tags.Order(StringComparer.Ordinal).ToList());
    }

    private static string ModelId(string model) => "model:" + ObjectId(model);

    private static string ObjectId(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

    /// <summary>
    /// The account's storage changed: told on its stream as <c>StorageChanged</c> (Windlet.Ui#136), the event's name and when, never the
    /// object's key, once the partition is searchable; the page and the agent re-read get-storage.
    /// </summary>
    private void TellStorage(string account, string eventName, DateTime applies)
    {
        if (LiveProcessingStarted) Indexer.WaitForIndex(account);
        _changes.Append(Recorded, [StorageChangedOn(account, eventName, applies)]);
    }

    public static AccountEvent StorageChangedOn(string account, string eventName, DateTime applies) =>
        new(account, Envelope("StorageChanged", new JsonObject { ["event"] = Unversioned(eventName) }, account, applies, node: null, nodeOnly: false));

    /// <summary>
    /// <c>RegistrationChanged</c> on the deciding account's stream (Windlet.Ui#136): the registration's status, the label the agent gave
    /// itself (what the approving page showed the person) and the event's name, correlated by the account; never the
    /// registration's id, which is its device code, nor the code the agent showed.
    /// </summary>
    public static AccountEvent RegistrationChangedOn(string account, PlatformDoc registration, string eventName) =>
        new(account, Envelope("RegistrationChanged", new JsonObject { ["status"] = registration.Status, ["agent"] = registration.AgentLabel, ["event"] = Unversioned(eventName) }, account, registration.Applies, node: null, nodeOnly: false));

    /// <summary>A forgotten account's documents are gone: its open pages hear it, as of any other change.</summary>
    protected override void HandleTenantForgottenV1(JsonElement data, JsonElement metadata)
    {
        base.HandleTenantForgottenV1(data, metadata);
        if (data.TryGetProperty("TenantId", out var id) && id.GetString() is { Length: > 0 } tenant)
            TellAccount(Account(tenant), "TenantForgottenV1", EventContext.From(metadata).Applies);
    }

    /// <summary>
    /// The account's pages re-read get-account, a GET by id, real-time once the write landed: told on the account's stream as
    /// <c>AccountChanged</c> (Windlet.Ui#136), with whatever else the event tells in the same append.
    /// </summary>
    private void TellAccount(string account, string eventName, DateTime applies, params AccountEvent[] alsoTold) =>
        _changes.Append(Recorded, [AccountChangedOn(account, eventName, applies), .. alsoTold]);

    /// <summary>
    /// <c>AccountChanged</c> on the account's stream: the event's name without its version, and when, never its data; the page and
    /// the agent re-read get-account under the API's rules.
    /// </summary>
    public static AccountEvent AccountChangedOn(string account, string eventName, DateTime applies) =>
        new(account, Envelope("AccountChanged", new JsonObject { ["event"] = Unversioned(eventName) }, account, applies, node: null, nodeOnly: false));

    private static string Unversioned(string eventName) => System.Text.RegularExpressions.Regex.Replace(eventName, "V[0-9]+$", "");

    /// <summary>
    /// The account IS the partition: `tenant-id`, which every event on an account's stream carries (Accounting's mappers stamp
    /// it, and a key claimed through a registration is recorded with the account's own `$correlationId` and `tenant-id`), else
    /// the stream key, `$correlationId`.
    /// </summary>
    private static string AccountOf(EventContext ctx) => ctx.TenantId ?? Account(ctx.CorrelationId);

    private static string Account(string id) => id.Trim().ToLowerInvariant();

    // ── Support thread (ManagingAccount) ──
    // ONE DOCUMENT PER MESSAGE, id = the message id the client minted, in the account's partition. A client mints the id, so
    // one that names a document of another kind there (the account itself: its id is the stream's correlation) is refused,
    // never written over it. A message is written once: the same id again with the same words is the same message (a replay
    // over the last start's index), and with other words a second message the thread keeps out, logged, rather than losing
    // the first. Beside the messages, one SupportThread says where the thread stands, what the administrators' inbox reads,
    // so the inbox is one search with no cap to hit.

    /// <summary>The id of an account's one SupportThread in its partition.</summary>
    public const string SupportThreadId = "support-thread";

    private void PutMessage(JsonElement metadata, string docType, string messageId, string eventName, Action<PlatformDoc> fill)
    {
        var ctx = EventContext.From(metadata);
        var account = AccountOf(ctx);
        if (string.IsNullOrWhiteSpace(messageId)) { Logger.LogError("{Event} on account {Account} names no message id: not projected", eventName, account); return; }
        var doc = new PlatformDoc { Id = messageId, DocType = docType, CorrelationId = ctx.CorrelationId, TenantId = account, Applies = ctx.Applies, CreatedAt = ctx.Applies };
        fill(doc);
        doc.SenderId = ctx.SenderId;
        doc.SenderKind = ctx.SenderKind;
        var author = docType == DocTypes.Feedback ? "user" : "support";
        var written = true;
        if (_dataReader.TryGet(messageId, account, out var held))
        {
            if (held.DocType != docType)
            {
                Logger.LogError("{Event} {Id} names a {DocType} of account {Account}: not projected over it", eventName, messageId, held.DocType, account);
                return;
            }
            if (held.Message != doc.Message)
            {
                Logger.LogError("{Event} {Id} on account {Account} reuses the id of an earlier message: the earlier one is kept", eventName, messageId, account);
                return;
            }
            written = false;
        }
        else
        {
            Indexer.Index(doc, account);
        }
        FoldThread(ctx, account, author, doc, written);
        // The thread is read by a search, which lags a write by a refresh: make it searchable before the stream tells it.
        if (written && LiveProcessingStarted) Indexer.WaitForIndex(account);
        var type = docType == DocTypes.Feedback ? "FeedbackSubmitted" : "SupportReplyPosted";
        JsonObject Told() => new() { ["message_id"] = messageId, ["author"] = author };
        var admin = Told();
        admin["account"] = account;
        _changes.Append(Recorded, [new AccountEvent(account, Envelope(type, Told(), messageId, ctx.Applies, node: null, nodeOnly: false)), new AccountEvent(AdminFeed, Envelope(type, admin, messageId, ctx.Applies, node: null, nodeOnly: false))]);
    }

    /// <summary>
    /// Where the thread stands after one more message. Every start replays over the last start's index, so a message counts once by
    /// its store position, the whole position, as an account's cash does; with no position, by whether it was just written.
    /// </summary>
    private void FoldThread(EventContext ctx, string account, string author, PlatformDoc message, bool written)
    {
        var thread = _dataReader.TryGet(SupportThreadId, account, out var held) ? held : null;
        if (thread is not null && thread.DocType != DocTypes.SupportThread)
        {
            Logger.LogError("A message on account {Account} finds a {DocType} where its thread stands: the thread is not moved", account, thread.DocType);
            return;
        }
        if (Recorded is { } here ? thread is { SupportPosition: { } commit, SupportPreparePosition: { } prepare } && new KurrentDB.Client.Position((ulong)commit, (ulong)prepare) >= here : !written) return;
        thread ??= new PlatformDoc { Id = SupportThreadId, DocType = DocTypes.SupportThread, CorrelationId = ctx.CorrelationId, TenantId = account, CreatedAt = ctx.Applies };
        thread.Applies = ctx.Applies;
        thread.Message = message.Message;
        thread.Page = message.Page;
        thread.SupportLastAuthor = author;
        thread.SupportLastMessageAt = ctx.Applies;
        thread.SupportMessages = (thread.SupportMessages ?? 0) + 1;
        thread.SupportUnanswered = author == "user" ? (thread.SupportUnanswered ?? 0) + 1 : 0;
        thread.SupportWaitingSince = author == "user" ? thread.SupportWaitingSince ?? ctx.Applies : null;
        thread.SupportWaitingKey = thread.SupportWaitingSince is { } waiting ? CashKey(waiting, account) : null;
        thread.SupportPosition = (long?)Recorded?.CommitPosition ?? thread.SupportPosition;
        thread.SupportPreparePosition = (long?)Recorded?.PreparePosition ?? thread.SupportPreparePosition;
        Indexer.Index(thread, account);
    }

    /// <summary>
    /// An account closed leaves the inbox: it takes no more messages, so nobody can answer whoever waits there. What the
    /// administrators are told, when the thread was listed, for the caller's one append; null when nothing is.
    /// </summary>
    /// <summary>
    /// A closed person's account leaves nothing in the read model but its own closed document (Windlet.Ui#72): every other document of its
    /// partition goes, but those other streams' facts end (<see cref="PlatformDocumentRepo.KeptOnClose"/>). Silent: the account's own
    /// AccountChanged, told by the fold that calls this, is the one telling of the close, and a closed account has no page open to re-read.
    /// A read at its cap leaves the rest for the next start's replay, said in the log, never a second read of its own removals.
    /// </summary>
    private void RemoveWhatItLeft(string account)
    {
        var left = _dataReader.LeftBy(account);
        foreach (var doc in left) Indexer.Remove(doc.Id, account);
        if (left.Count >= PlatformDocumentRepo.MaxClosedRead)
            Logger.LogWarning("Platform: the closed account {Account} left more than {Cap} documents; the rest go on the next start's replay", account, PlatformDocumentRepo.MaxClosedRead);
    }

    private AccountEvent? CloseThread(string account, DateTime closedAt)
    {
        if (!_dataReader.TryGet(SupportThreadId, account, out var thread) || thread.DocType != DocTypes.SupportThread) return null;
        var listed = thread.SupportWaitingSince is not null;
        thread.ClosedAt = closedAt;
        Indexer.Index(thread, account);
        foreach (var reply in _dataReader.PendingRepliesOf(account))
        {
            reply.SupportEmail = "closed";
            Indexer.Index(reply, account);
        }
        if (!listed) return null;
        // The list is read by a search, which lags a write by a refresh: make it searchable before the administrators are told to re-read.
        if (LiveProcessingStarted) Indexer.WaitForIndex(account);
        return new AccountEvent(AdminFeed, Envelope("SupportThreadClosed", new JsonObject { ["account"] = account }, account, closedAt, node: null, nodeOnly: false));
    }

    /// <summary>What came of an answer's email: told to the administrators, who read it on the thread, and never on the account's own stream.</summary>
    private void SettleReplyEmail(JsonElement metadata, string replyId, string outcome, string eventName, string type)
    {
        var ctx = EventContext.From(metadata);
        var account = AccountOf(ctx);
        if (!Load(replyId, account, DocTypes.SupportReply, eventName, out var doc)) return;
        doc.SupportEmail = outcome;
        Indexer.Index(doc, account);
        if (LiveProcessingStarted) Indexer.WaitForIndex(account);
        _changes.Append(Recorded, [new AccountEvent(AdminFeed, Envelope(type, new JsonObject { ["account"] = account, ["message_id"] = replyId, ["email"] = outcome }, replyId, ctx.Applies, node: null, nodeOnly: false))]);
    }

    // ── Registration (Registering, platform partition, id = the registration id: a device code, never logged) ──

    private void HandleRegistrationRequestedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<RegistrationRequestedV1>();
        // Accounting raises durable or session (none before 0.9.17, durable); any other word is projected durable, and said.
        if (e.CredentialLifetime is not (null or "durable" or "session"))
            Logger.LogError("{Event} names a credential lifetime that is neither durable nor session: projected as durable", nameof(RegistrationRequestedV1));
        Indexer.Index(new PlatformDoc
        {
            Id = ctx.CorrelationId, DocType = DocTypes.Registration, CorrelationId = ctx.CorrelationId, TenantId = null, Applies = e.CreatedAt,
            Status = "pending", UserCode = e.UserCode, AgentLabel = e.AgentLabel, Email = Text(e.Email), ExpiresAt = e.ExpiresAt, CreatedAt = e.CreatedAt,
            Connection = Text(e.Connection), CredentialLifetime = e.CredentialLifetime == "session" ? "session" : "durable"
        }, PlatformTenantId);
    }

    private void HandleAdminRegistrationRequestedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<AdminRegistrationRequestedV1>();
        Indexer.Index(new PlatformDoc
        {
            Id = ctx.CorrelationId, DocType = DocTypes.AdminRegistration, CorrelationId = ctx.CorrelationId, TenantId = null, Applies = e.CreatedAt,
            Status = "pending", UserCode = e.UserCode, AgentLabel = e.AgentLabel, ExpiresAt = e.ExpiresAt, CreatedAt = e.CreatedAt
        }, PlatformTenantId);
    }

    /// <summary>A decision on a registration, or its claim, folded onto the request in the platform's partition. The request stays there: its account is a field.</summary>
    private void FoldRegistration<TEvent>(JsonElement data, JsonElement metadata, string docType, Action<PlatformDoc, TEvent> apply, Func<TEvent, DateTime> appliesOf)
    {
        var ctx = EventContext.From(metadata);
        if (!Load(ctx.CorrelationId, PlatformTenantId, docType, typeof(TEvent).Name, out var doc)) return;
        var e = data.ToEvent<TEvent>();
        apply(doc, e);
        doc.Applies = appliesOf(e);
        Indexer.Index(doc, PlatformTenantId);
        // The account that decided hears it, without the registration's id (its device code); an administrator's goes on the admin feed.
        // The page that hears it looks the code up again by a search, so the request is searchable first.
        var told = docType == DocTypes.AdminRegistration || (docType == DocTypes.Registration && doc.TenantId is { Length: > 0 });
        if (told && LiveProcessingStarted) Indexer.WaitForIndex(PlatformTenantId);
        if (docType == DocTypes.Registration && doc.TenantId is { Length: > 0 } account)
            _changes.Append(Recorded, [RegistrationChangedOn(account, doc, typeof(TEvent).Name)]);
        else if (docType == DocTypes.AdminRegistration)
            _changes.Append(Recorded, [AdminRegistrationChangedOn(doc, typeof(TEvent).Name)]);
    }

    /// <summary>An administrator's registration decided or claimed, on the admin feed: its status, the agent's label and the event's name, with the deciding administrator as correlation id; never its id (a device code), its code or an email.</summary>
    public static AccountEvent AdminRegistrationChangedOn(PlatformDoc registration, string eventName) =>
        new(AdminFeed, Envelope("AdminRegistrationChanged", new JsonObject { ["status"] = registration.Status, ["agent"] = registration.AgentLabel, ["event"] = Unversioned(eventName) }, registration.AdminId ?? AdminFeed, registration.Applies, node: null, nodeOnly: false));

    /// <summary>The administrator's document is born with their first key and kept after: one key, the newest hash.</summary>
    private void HandleAdminKeyIssuedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<AdminKeyIssuedV1>();
        var at = At(e.IssuedAt, ctx);
        PlatformDoc doc;
        if (_dataReader.TryGet(ctx.CorrelationId, PlatformTenantId, out var found))
        {
            if (found.DocType != DocTypes.Administrator)
            {
                Logger.LogError("{Event} names a {DocType} in the platform's partition: not projected over it", nameof(AdminKeyIssuedV1), found.DocType);
                return;
            }
            doc = found;
        }
        else
            doc = new PlatformDoc { Id = ctx.CorrelationId, DocType = DocTypes.Administrator, CorrelationId = ctx.CorrelationId, TenantId = null, AdminId = ctx.CorrelationId, CreatedAt = at };
        doc.KeyHash = e.Hash; doc.KeyLabel = e.Label ?? string.Empty; doc.KeyCreatedAt = at; doc.Applies = at;
        if (Text(e.Email) is { } email) doc.Email = email;
        Indexer.Index(doc, PlatformTenantId);
        if (LiveProcessingStarted) Indexer.WaitForIndex(PlatformTenantId);
        _changes.Append(Recorded, [new AccountEvent(AdminFeed, Envelope("AdminKeyIssued", new JsonObject { ["admin"] = ctx.CorrelationId }, ctx.CorrelationId, at, node: null, nodeOnly: false))]);
    }

    private void HandleAdminKeyRevokedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        if (!Load(ctx.CorrelationId, PlatformTenantId, DocTypes.Administrator, nameof(AdminKeyRevokedV1), out var doc)) return;
        var e = data.ToEvent<AdminKeyRevokedV1>();
        var at = At(e.RevokedAt, ctx);
        doc.KeyHash = null; doc.KeyLabel = string.Empty; doc.KeyCreatedAt = null; doc.Applies = at;
        Indexer.Index(doc, PlatformTenantId);
        if (LiveProcessingStarted) Indexer.WaitForIndex(PlatformTenantId);
        _changes.Append(Recorded, [new AccountEvent(AdminFeed, Envelope("AdminKeyRevoked", new JsonObject { ["admin"] = ctx.CorrelationId }, ctx.CorrelationId, at, node: null, nodeOnly: false))]);
    }

    /// <summary>
    /// A platform setting's value, one document per setting, searchable before the admin feed hears it as
    /// <c>PlatformSettingSet</c> (its name, its value, who set it), so an administrator's page or agent told of it reads it.
    /// Who set it is the event's sender, in its metadata (Windlet.Ui#48), never a field of the event.
    /// </summary>
    private void HandlePlatformSettingSetV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<PlatformSettingSetV1>();
        if (string.IsNullOrWhiteSpace(e.Name)) { Logger.LogError("{Event} names no setting: not projected", nameof(PlatformSettingSetV1)); return; }
        if (_dataReader.TryGet(e.Name, PlatformTenantId, out var held) && held.DocType != DocTypes.PlatformSetting)
        {
            Logger.LogError("{Event} names a {DocType} in the platform's partition: not projected over it", nameof(PlatformSettingSetV1), held.DocType);
            return;
        }
        var at = At(e.SetAt, ctx);
        Indexer.Index(new PlatformDoc
        {
            Id = e.Name, DocType = DocTypes.PlatformSetting, CorrelationId = ctx.CorrelationId, TenantId = null, Name = e.Name,
            SettingValue = e.Value, SenderId = ctx.SenderId, SenderKind = ctx.SenderKind, Applies = at
        }, PlatformTenantId);
        if (LiveProcessingStarted) Indexer.WaitForIndex(PlatformTenantId);
        _changes.Append(Recorded, [new AccountEvent(AdminFeed, Envelope("PlatformSettingSet", new JsonObject { ["name"] = e.Name, ["value"] = e.Value, ["set_by"] = ctx.SenderId }, e.Name, at, node: null, nodeOnly: false))]);
    }

    /// <summary>
    /// The id of one of an account's own settings in its partition. A message's id is the client's, so one may take it first:
    /// the fold then refuses the setting rather than write over the message.
    /// </summary>
    public static string TenantSettingId(string name) => "setting:" + name;

    private const string OpenAi = "openai";

    /// <summary>The document of an account's own key for a model provider, in the account's partition.</summary>
    public static string ModelKeyId(string provider) => "model-key:" + provider;

    /// <summary>
    /// An account's own key for a model provider, one document per provider in the account's partition, searchable before the account
    /// is told. The ciphertext stays in that document: the account is told the event's name and when, as for any change.
    /// </summary>
    private void HandleModelProviderKeySetV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<ModelProviderKeySetV1>();
        var account = AccountOf(ctx);
        if (string.IsNullOrWhiteSpace(e.Provider) || string.IsNullOrWhiteSpace(e.KeyCiphertext)) { Logger.LogError("{Event} names no provider or holds no key: not projected", nameof(ModelProviderKeySetV1)); return; }
        if (!Load(account, account, DocTypes.Account, nameof(ModelProviderKeySetV1), out _)) return;
        var at = At(e.SetAt, ctx);
        Indexer.Index(new PlatformDoc
        {
            Id = ModelKeyId(e.Provider), DocType = DocTypes.ModelKey, CorrelationId = ctx.CorrelationId, TenantId = account, Name = e.Provider,
            ModelKeyCiphertext = e.KeyCiphertext, ModelKeyHint = e.KeyHint, SenderId = ctx.SenderId, SenderKind = ctx.SenderKind, Applies = at
        }, account);
        if (LiveProcessingStarted) Indexer.WaitForIndex(account);
        TellAccount(account, nameof(ModelProviderKeySetV1), at);
    }

    private void HandleModelProviderKeyClearedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<ModelProviderKeyClearedV1>();
        var account = AccountOf(ctx);
        if (string.IsNullOrWhiteSpace(e.Provider)) { Logger.LogError("{Event} names no provider: not projected", nameof(ModelProviderKeyClearedV1)); return; }
        if (!Load(account, account, DocTypes.Account, nameof(ModelProviderKeyClearedV1), out _)) return;
        if (!_dataReader.TryGet(ModelKeyId(e.Provider), account, out _)) return;
        Indexer.Remove(ModelKeyId(e.Provider), account);
        if (LiveProcessingStarted) Indexer.WaitForIndex(account);
        TellAccount(account, nameof(ModelProviderKeyClearedV1), At(e.ClearedAt, ctx));
    }

    /// <summary>The document of one of an account's own training templates, in the account's partition.</summary>
    public static string TemplateId(string name) => "template:" + name;

    /// <summary>
    /// One of an account's own training templates (windlet-io/Windlet.Ui#24), one document per name in the account's partition, searchable
    /// before the account is told. A name saved again is written over; an account never declared takes none, nor an id another kind
    /// of document took first.
    /// </summary>
    private void HandleTemplateSavedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<TemplateSavedV1>();
        var account = AccountOf(ctx);
        if (string.IsNullOrWhiteSpace(e.Name) || string.IsNullOrWhiteSpace(e.Template)) { Logger.LogError("{Event} names no template or holds none: not projected", nameof(TemplateSavedV1)); return; }
        if (!Load(account, account, DocTypes.Account, nameof(TemplateSavedV1), out _)) return;
        if (_dataReader.TryGet(TemplateId(e.Name), account, out var held) && held.DocType != DocTypes.Template)
        {
            Logger.LogError("{Event} names a {DocType} in the account's partition: not projected over it", nameof(TemplateSavedV1), held.DocType);
            return;
        }
        var at = At(e.SavedAt, ctx);
        Indexer.Index(new PlatformDoc
        {
            Id = TemplateId(e.Name), DocType = DocTypes.Template, CorrelationId = ctx.CorrelationId, TenantId = account, Name = e.Name,
            TemplateJson = e.Template, SenderId = ctx.SenderId, SenderKind = ctx.SenderKind, Applies = at
        }, account);
        if (LiveProcessingStarted) Indexer.WaitForIndex(account);
        TellAccount(account, nameof(TemplateSavedV1), at);
    }

    private void HandleTemplateRemovedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<TemplateRemovedV1>();
        var account = AccountOf(ctx);
        if (string.IsNullOrWhiteSpace(e.Name)) { Logger.LogError("{Event} names no template: not projected", nameof(TemplateRemovedV1)); return; }
        if (!Load(account, account, DocTypes.Account, nameof(TemplateRemovedV1), out _)) return;
        if (!_dataReader.TryGet(TemplateId(e.Name), account, out var held) || held.DocType != DocTypes.Template) return;
        Indexer.Remove(TemplateId(e.Name), account);
        if (LiveProcessingStarted) Indexer.WaitForIndex(account);
        TellAccount(account, nameof(TemplateRemovedV1), At(e.RemovedAt, ctx));
    }

    /// <summary>
    /// One of the account's own settings (Windlet.Ui#47 decision 9), one document per setting in the account's partition, searchable
    /// before the account is told, so its page, its agent and its nodes' readings read the new value. Who set it is the event's
    /// sender, in its metadata (Windlet.Ui#48). An account never declared takes none.
    /// </summary>
    private void HandleTenantSettingSetV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<TenantSettingSetV1>();
        var account = AccountOf(ctx);
        if (string.IsNullOrWhiteSpace(e.Name)) { Logger.LogError("{Event} names no setting: not projected", nameof(TenantSettingSetV1)); return; }
        if (!Load(account, account, DocTypes.Account, nameof(TenantSettingSetV1), out _)) return;
        if (_dataReader.TryGet(TenantSettingId(e.Name), account, out var held) && held.DocType != DocTypes.TenantSetting)
        {
            Logger.LogError("{Event} names a {DocType} in the account's partition: not projected over it", nameof(TenantSettingSetV1), held.DocType);
            return;
        }
        var at = At(e.SetAt, ctx);
        Indexer.Index(new PlatformDoc
        {
            Id = TenantSettingId(e.Name), DocType = DocTypes.TenantSetting, CorrelationId = ctx.CorrelationId, TenantId = account, Name = e.Name,
            SettingValue = e.Value, SenderId = ctx.SenderId, SenderKind = ctx.SenderKind, Applies = at
        }, account);
        if (LiveProcessingStarted) Indexer.WaitForIndex(account);
        // A price only an administrator sets for this account (Windlet.Ui#94), or the account's own value of a platform setting an
        // administrator gave it (Windlet.Ui#47 slice 2): told to the administrators, the price never to the account, not even as
        // AccountChanged on its stream. Told by the setting's name, as the edge takes each name from one command alone, whoever sent it.
        var price = e.Name.StartsWith("price.", StringComparison.Ordinal);
        var told = price ? "AccountPriceSet" : AccountOwnSettings.Contains(e.Name) ? "AccountSettingSet" : null;
        AccountEvent[] admin = told is null ? [] : [new AccountEvent(AdminFeed, Envelope(told, new JsonObject { ["account"] = account, ["name"] = e.Name, ["value"] = e.Value, ["set_by"] = ctx.SenderId }, e.Name, at, node: null, nodeOnly: false))];
        if (price) _changes.Append(Recorded, admin);
        else TellAccount(account, nameof(TenantSettingSetV1), at, admin);
    }

    /// <summary>The platform settings one account can hold its own value of, which only set-account-setting gives (Windlet.Api's PlatformSettings.AccountOwn).</summary>
    public static readonly IReadOnlySet<string> AccountOwnSettings = new HashSet<string>(StringComparer.Ordinal) { "registry.quota_bytes", "storage.keep_days" };

    // ── helpers ──

    /// <summary>Loads the document to fold onto and checks it IS the entity the event names (DocType partitioning happens here, in C#, after the fetch).</summary>
    private bool Load(string id, string partition, string docType, string eventName, out PlatformDoc doc)
    {
        if (_dataReader.TryGet(id, partition, out var found) && found.DocType == docType) { doc = found; return true; }
        Logger.LogError("{Event} for a {DocType} never declared: {Id} (partition {Partition})", eventName, docType, LogId(docType, id), partition);
        doc = null!;
        return false;
    }

    /// <summary>A registration's id is its device code, which redeems a key until claimed: a log line names a digest of it, never the id.</summary>
    private static string LogId(string docType, string id) =>
        docType is DocTypes.Registration or DocTypes.AdminRegistration
            ? "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..12].ToLowerInvariant()
            : id;

    /// <summary>An event's own instant when it carries one, else when its command applied.</summary>
    private static DateTime At(DateTime own, EventContext ctx) => own > DateTime.UnixEpoch ? own : ctx.Applies;

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
