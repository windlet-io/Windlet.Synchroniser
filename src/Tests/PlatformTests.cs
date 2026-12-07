using Microsoft.Extensions.Configuration;
using Windlet.Synchroniser.Contracts.Events.Accounting;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform;
using Windlet.Synchroniser.Platform.Model;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

/// <summary>
/// ONE projection, ONE store: every Windlet stream folded into its partition of the one index, each entity told apart by
/// DocType: the document Windlet.Api's data reader reads.
/// </summary>
public class PlatformTests
{
    private const string Tenant = "be9e0176-d898-40a0-b558-eaa6f748b6aa";
    private const string Workspace = "0b7f3c1e-5d2a-4e8f-9a6b-1c2d3e4f5a6b";
    private static readonly DateTime T0 = new(2026, 10, 23, 9, 0, 0, DateTimeKind.Utc);

    private FakePlatformStore _store = null!;
    private RecordingLogger _log = null!;
    private FakeChangeStream _stream = null!;
    private SynchroniserService _sut = null!;

    [SetUp]
    public void Setup()
    {
        _store = new FakePlatformStore();
        _log = new RecordingLogger();
        _stream = new FakeChangeStream();
        _sut = new SynchroniserService(_store, Events.Params(_store, "Windlet.Synchroniser.Platform"), _log, _stream);
        _sut.StartLiveProcessing();
        _store.MadeSearchable.Clear(); // the hand-over refreshes the index once; a test counts what its own events make searchable
    }

    /// <summary>What the stream told of one type: to whom, and the event its data names.</summary>
    private IEnumerable<(string TenantId, string? Event)> Told(string type) => _stream.Told.Where(t => t.Type == type).Select(t => (t.TenantId, t.Event));

    private void Send(object evt, string correlationId, string? tenant = Tenant, DateTime? at = null)
    {
        var (data, meta) = Events.Of(evt, correlationId, tenant, at ?? T0);
        _sut.ProcessEventAppeared(evt.GetType().Name, data, meta);
    }

    private PlatformDoc Doc(string id, string partition = Tenant) => _store[id, partition];
    private bool Holds(string id, string partition = Tenant) => _store.TryGet(id, partition, out _);

    private void Onboard(string tenant = Tenant, string email = "person@company.com") =>
        Send(new IndividualOnboardedV1 { Email = email, OnboardedAt = T0 }, tenant, tenant);

    // ── the account ──

    [Test]
    public void A_person_is_onboarded_as_an_account_of_their_own_with_no_key()
    {
        Onboard();

        var account = Doc(Tenant);
        Assert.That((account.DocType, account.Kind, account.TenantId, account.Email, account.CreatedAt, account.KeyHash, account.KeyLabel, account.ClosedAt),
            Is.EqualTo((DocTypes.Account, (string?)"individual", (string?)Tenant, (string?)"person@company.com", (DateTime?)T0, (string?)null, (string?)"", (DateTime?)null)));
    }

    [Test]
    public void A_sign_in_with_no_readable_email_onboards_an_account_with_none()
    {
        Send(new IndividualOnboardedV1 { Email = "", OnboardedAt = T0 }, Tenant, Tenant);
        Assert.That(Doc(Tenant).Email, Is.Null);
    }

    [Test]
    public void A_key_minted_on_the_account_page_and_one_claimed_by_an_agent_each_replace_the_last()
    {
        Onboard();
        Send(new ApiKeyGeneratedV1 { Hash = new string('a', 64) }, Tenant, at: T0.AddMinutes(1));
        Assert.That((Doc(Tenant).KeyHash, Doc(Tenant).KeyLabel, Doc(Tenant).KeyCreatedAt), Is.EqualTo(((string?)new string('a', 64), (string?)"", (DateTime?)T0.AddMinutes(1))),
            "a key from the account page has no label; it was issued when its command applied");

        // A key claimed through a registration is recorded on the account's stream with the account's own correlation and tenant-id.
        Send(new ApiKeyGeneratedV1 { Hash = new string('b', 64), KeyLabel = "Claude Desktop" }, Tenant, Tenant, T0.AddMinutes(2));
        Assert.That((Doc(Tenant).KeyHash, Doc(Tenant).KeyLabel, Doc(Tenant).KeyCreatedAt), Is.EqualTo(((string?)new string('b', 64), (string?)"Claude Desktop", (DateTime?)T0.AddMinutes(2))));
    }

    [Test]
    public void Closing_an_account_takes_its_key_with_it()
    {
        Onboard();
        Send(new ApiKeyGeneratedV1 { Hash = new string('a', 64), KeyLabel = "agent" }, Tenant, at: T0.AddMinutes(1));
        Send(new AccountClosedV1 { Reason = "moving on", ClosedAt = T0.AddDays(1) }, Tenant, at: T0.AddDays(1));

        var account = Doc(Tenant);
        Assert.That((account.ClosedAt, account.ClosedReason, account.KeyHash, account.KeyLabel, account.KeyCreatedAt, account.Applies),
            Is.EqualTo(((DateTime?)T0.AddDays(1), (string?)"moving on", (string?)null, (string?)null, (DateTime?)null, T0.AddDays(1))));
    }

    [Test]
    public void Revoking_the_key_clears_it_and_tells_the_account()
    {
        Onboard();
        Send(new ApiKeyGeneratedV1 { Hash = new string('a', 64), KeyLabel = "account page" }, Tenant, at: T0.AddMinutes(1));
        Send(new ApiKeyRevokedV1 { RevokedAt = T0.AddMinutes(5) }, Tenant, at: T0.AddMinutes(5));

        var account = Doc(Tenant);
        Assert.That((account.KeyHash, account.KeyLabel, account.KeyCreatedAt, account.ClosedAt, account.Applies),
            Is.EqualTo(((string?)null, (string?)null, (DateTime?)null, (DateTime?)null, T0.AddMinutes(5))), "no key, still open");
        Assert.That(Told("AccountChanged").Last(), Is.EqualTo((Tenant, "ApiKeyRevoked")));
    }

    [Test]
    public void Several_keys_stand_beside_the_one_from_before_and_each_goes_on_its_own()
    {
        Onboard();
        Send(new ApiKeyGeneratedV1 { Hash = new string('a', 64), KeyLabel = "windlet" }, Tenant, at: T0.AddMinutes(1));
        Send(new ApiKeyGeneratedV2 { KeyId = "k1", Hash = new string('b', 64), KeyLabel = "best-cli on one" }, Tenant, at: T0.AddMinutes(2));
        Send(new ApiKeyGeneratedV2 { KeyId = "k2", Hash = new string('c', 64), KeyLabel = "best-cli on two" }, Tenant, at: T0.AddMinutes(3));
        Send(new ApiKeyGeneratedV2 { KeyId = "k2", Hash = new string('c', 64), KeyLabel = "best-cli on two" }, Tenant, at: T0.AddMinutes(3));

        var account = Doc(Tenant);
        Assert.That(account.KeyHash, Is.EqualTo(new string('a', 64)), "a new key replaces nothing");
        Assert.That(account.KeyHashes, Is.EqualTo(new[] { new string('b', 64), new string('c', 64) }), "the same key redelivered is one");

        Send(new ApiKeyRevokedV2 { KeyId = "k1", RevokedAt = T0.AddMinutes(4) }, Tenant, at: T0.AddMinutes(4));
        Assert.That(Doc(Tenant).KeyHashes, Is.EqualTo(new[] { new string('c', 64) }));
        Assert.That(Doc(Tenant).KeyHash, Is.EqualTo(new string('a', 64)));

        Send(new ApiKeyRevokedV2 { KeyId = "default", RevokedAt = T0.AddMinutes(5) }, Tenant, at: T0.AddMinutes(5));
        account = Doc(Tenant);
        Assert.That((account.KeyHash, account.KeyLabel), Is.EqualTo(((string?)null, (string?)null)), "default names the one from before");
        Assert.That(account.KeyHashes, Is.EqualTo(new[] { new string('c', 64) }));
        Assert.That(account.ApiKeysJson, Does.Contain("best-cli on two").And.Contain("k2"));
        Assert.That(Told("AccountChanged").Last(), Is.EqualTo((Tenant, "ApiKeyRevoked")));
    }

    [Test]
    public void Closing_an_account_takes_every_key()
    {
        Onboard();
        Send(new ApiKeyGeneratedV1 { Hash = new string('a', 64) }, Tenant, at: T0.AddMinutes(1));
        Send(new ApiKeyGeneratedV2 { KeyId = "k1", Hash = new string('b', 64) }, Tenant, at: T0.AddMinutes(2));
        Send(new AccountClosedV1 { ClosedAt = T0.AddMinutes(3) }, Tenant, at: T0.AddMinutes(3));

        var account = Doc(Tenant);
        Assert.That((account.KeyHash, account.KeyHashes, account.ApiKeysJson), Is.EqualTo(((string?)null, (List<string>?)null, (string?)null)));
    }

    [Test]
    public void Closing_a_persons_account_removes_what_it_left_in_the_read_model_and_keeps_it_closed()
    {
        const string other = "7f313501-d05b-4b12-b369-8b5f2045ab1d";
        const string node = "3dc9fe21-8192-5ec7-8c4d-93f91caf2156";
        Onboard();
        Onboard(other, "other@company.com");
        Send(new TenantSettingSetV1 { Name = "nodes.upgrades", Value = "automatic", SetAt = T0.AddMinutes(1) }, Tenant, at: T0.AddMinutes(1));
        Send(new ObjectStoredV1 { Key = "data/train.txt", Bytes = 10, Upload = "u-1", StoredAt = T0.AddMinutes(2) }, Tenant, at: T0.AddMinutes(2));
        Send(new FeedbackSubmittedV2 { FeedbackId = "f-1", Message = "hello" }, Tenant, at: T0.AddMinutes(3));
        Send(new Contracts.Events.Market.NodeRegisteredV1 { TenantId = Tenant, Name = "lab-a", KeyHash = new string('a', 64), RegisteredAt = T0.AddMinutes(4) }, node, Tenant, T0.AddMinutes(4));
        Send(new CashGrantedV1 { GrantId = "g-1", Amount = 5_000_000, Reason = "welcome", At = T0.AddMinutes(5) }, Tenant, at: T0.AddMinutes(5));
        Send(new TenantSettingSetV1 { Name = "nodes.upgrades", Value = "automatic", SetAt = T0.AddMinutes(1) }, other, other, T0.AddMinutes(1));
        Send(new ObjectStoredV1 { Key = "data/theirs.txt", Bytes = 10, Upload = "u-2", StoredAt = T0.AddMinutes(2) }, other, other, T0.AddMinutes(2));

        IEnumerable<string?> KindsOf(string account) => _store.Docs.Where(kv => kv.Key.StartsWith(account + "|")).Select(kv => kv.Value.DocType).Order();
        Assert.That(KindsOf(Tenant), Is.SupersetOf(new[] { DocTypes.Account, DocTypes.TenantSetting, DocTypes.StorageObject, DocTypes.Feedback, DocTypes.Node }));
        var theirs = KindsOf(other).ToList();
        var toldBefore = Told("AccountChanged").Count(t => t.TenantId == Tenant);

        Send(new AccountClosedV1 { Reason = "moving on", ClosedAt = T0.AddDays(1) }, Tenant, at: T0.AddDays(1));

        Assert.That(KindsOf(Tenant), Is.EquivalentTo(new[] { DocTypes.Account, DocTypes.Node, DocTypes.Feedback, DocTypes.SupportThread, DocTypes.Cash, DocTypes.CashFact }),
            "its settings and stored objects are gone; the account stays, closed, for the gates, the node is the market's to end, its conversation with support stays, closed, for the administrators, and its cash stays for the facts that still move it");
        Assert.That((Doc(Tenant).ClosedAt, Doc(Tenant).ClosedReason), Is.EqualTo(((DateTime?)T0.AddDays(1), (string?)"moving on")));
        Assert.That(KindsOf(other), Is.EqualTo(theirs), "another account's documents are untouched");
        Assert.That(Told("AccountChanged").Count(t => t.TenantId == Tenant) - toldBefore, Is.EqualTo(1), "the account's own change is the one telling of the close");

        var after = _store.Docs.Count;
        Send(new AccountClosedV1 { Reason = "moving on", ClosedAt = T0.AddDays(1) }, Tenant, at: T0.AddDays(1));
        Assert.That((_store.Docs.Count, KindsOf(Tenant).Count()), Is.EqualTo((after, 6)), "a redelivery finds nothing left to remove");
    }

    [Test]
    public void Closing_a_workspaces_account_leaves_what_its_own_close_reads_and_removes()
    {
        Onboard();
        Send(new WorkspaceOnboardedV1 { Name = "Acme", OwnerId = Tenant, CreatedAt = T0 }, Workspace, Workspace, T0);
        Send(new TenantSettingSetV1 { Name = "nodes.upgrades", Value = "automatic", SetAt = T0.AddMinutes(1) }, Workspace, Workspace, T0.AddMinutes(1));
        var before = _store.Docs.Where(kv => kv.Key.StartsWith(Workspace + "|")).Select(kv => kv.Value.DocType).Order().ToList();

        Send(new AccountClosedV1 { Reason = "workspace closed", ClosedAt = T0.AddDays(1) }, Workspace, Workspace, T0.AddDays(1));

        Assert.That(_store.Docs.Where(kv => kv.Key.StartsWith(Workspace + "|")).Select(kv => kv.Value.DocType).Order(), Is.EqualTo(before),
            "its people and invitations are WorkspaceClosedV1's to read, tell and remove: the account's own close removes nothing of them");
        Assert.That(Doc(Workspace, Workspace).ClosedAt, Is.EqualTo(T0.AddDays(1)));
    }

    [Test]
    public void A_fact_about_an_account_never_onboarded_is_a_gap_never_a_document()
    {
        Send(new ApiKeyGeneratedV1 { Hash = new string('a', 64) }, Tenant);
        Send(new AccountClosedV1 { ClosedAt = T0 }, Tenant);
        Send(new BillingIdentitySetV1 { LegalName = "X", Country = "GB", BillingEmail = "b@x.com", SetAt = T0 }, Tenant);

        Assert.That(_store.Docs, Is.Empty);
        Assert.That(_log.Errors.Count(e => e.Contains("never declared")), Is.EqualTo(3));
    }

    [Test]
    public void A_workspace_is_an_account_of_its_own_with_its_name_and_its_owner_and_its_owners_account_is_untouched()
    {
        Onboard();
        // create-workspace's mapper keys the stream on the workspace's id and stamps it as the tenant-id.
        Send(new WorkspaceOnboardedV1 { Name = "Acme GPU", OwnerId = Tenant.ToUpperInvariant(), CreatedAt = T0.AddMinutes(1) }, Workspace, Workspace, T0.AddMinutes(1));

        var workspace = Doc(Workspace, Workspace);
        Assert.That((workspace.DocType, workspace.Kind, workspace.TenantId, workspace.Name, workspace.OwnerId, workspace.Email, workspace.CreatedAt, workspace.BillingSetAt),
            Is.EqualTo((DocTypes.Account, (string?)"workspace", (string?)Workspace, (string?)"Acme GPU", (string?)Tenant, (string?)null, (DateTime?)T0.AddMinutes(1), (DateTime?)null)));
        Assert.That(Doc(Tenant).Kind, Is.EqualTo("individual"), "the owner's own account is untouched");
    }

    [Test]
    public void A_billing_identity_set_replaces_the_whole_of_the_last_one_on_either_kind_of_account()
    {
        Onboard();
        Send(new BillingIdentitySetV1 { LegalName = "Jo Bloggs Trading", RegistrationNumber = "VAT1", AddressLines = ["2 Low Rd"], Country = "IE", BillingEmail = "jo@x.com", SetAt = T0.AddHours(1) }, Tenant);
        Send(new BillingIdentitySetV1 { LegalName = "Jo Bloggs Trading", RegistrationNumber = "VAT1", AddressLines = ["2 Low Rd"], Country = "US", BillingEmail = "jo@x.com", PostalCode = "94105", State = "CA", SetAt = T0.AddHours(1).AddMinutes(30) }, Tenant);
        Assert.That((Doc(Tenant).BillingPostalCode, Doc(Tenant).BillingState, Doc(Tenant).Country), Is.EqualTo(((string?)"94105", (string?)"CA", (string?)"US")));
        Send(new BillingIdentitySetV1 { LegalName = "Jo Bloggs Ltd", AddressLines = ["3 Mid Ln", "Cork"], Country = "IE", BillingEmail = "accounts@x.com", SetAt = T0.AddHours(2) }, Tenant);

        var account = Doc(Tenant);
        Assert.That((account.LegalName, account.RegistrationNumber, account.AddressLinesJson, account.BillingEmail, account.BillingPostalCode, account.BillingState, account.BillingSetAt, account.Applies),
            Is.EqualTo(((string?)"Jo Bloggs Ltd", (string?)null, (string?)Flat.Json(new List<string> { "3 Mid Ln", "Cork" }), (string?)"accounts@x.com", (string?)null, (string?)null, (DateTime?)T0.AddHours(2), T0.AddHours(2))),
            "the identity is whole: a number the new one does not carry is gone");
    }

    // ── the support thread ──

    [Test]
    public void Each_message_on_the_thread_is_a_document_of_its_own_in_the_accounts_partition()
    {
        Onboard();
        Send(new FeedbackSubmittedV1 { FeedbackId = "f-1", Message = "My job never started", Page = "/orders", Email = "person@company.com" }, Tenant, at: T0.AddMinutes(1));
        Send(new SupportReplyPostedV1 { ReplyId = "r-1", Message = "Looking now", AuthorEmail = "support@windlet.io", Email = "person@company.com" }, Tenant, at: T0.AddMinutes(2));
        Send(new SupportReplyPostedV2 { ReplyId = "r-2", Message = "Fixed", AuthorId = "admin-7", AuthorEmail = "ops@windlet.io", Email = "person@company.com" }, Tenant, at: T0.AddMinutes(3));

        Assert.That((Doc("f-1").DocType, Doc("f-1").Message, Doc("f-1").Page, Doc("f-1").CreatedAt), Is.EqualTo((DocTypes.Feedback, (string?)"My job never started", (string?)"/orders", (DateTime?)T0.AddMinutes(1))));
        Assert.That((Doc("r-1").DocType, Doc("r-1").SupportAuthorEmail, Doc("r-1").SupportAuthorId), Is.EqualTo((DocTypes.SupportReply, (string?)"support@windlet.io", (string?)null)));
        Assert.That((Doc("r-2").DocType, Doc("r-2").SupportAuthorId, Doc("r-2").TenantId), Is.EqualTo((DocTypes.SupportReply, (string?)"admin-7", (string?)Tenant)));
    }

    [Test]
    public void A_message_id_the_client_minted_never_writes_over_a_document_of_another_kind()
    {
        Onboard();
        Send(new FeedbackSubmittedV1 { FeedbackId = Tenant, Message = "overwrite me" }, Tenant, at: T0.AddMinutes(1));
        Send(new FeedbackSubmittedV1 { FeedbackId = "f-1", Message = "first" }, Tenant, at: T0.AddMinutes(2));
        Send(new SupportReplyPostedV1 { ReplyId = "f-1", Message = "reply over it" }, Tenant, at: T0.AddMinutes(3));

        Assert.That((Doc(Tenant).DocType, Doc(Tenant).Message), Is.EqualTo((DocTypes.Account, (string?)null)), "the account stays the account");
        Assert.That((Doc("f-1").DocType, Doc("f-1").Message), Is.EqualTo((DocTypes.Feedback, (string?)"first")));
        Assert.That(_log.Errors.Count(e => e.Contains("not projected over it")), Is.EqualTo(2));
    }

    [Test]
    public void A_message_id_used_again_keeps_the_first_message_and_the_same_message_again_changes_nothing()
    {
        Onboard();
        Send(new FeedbackSubmittedV1 { FeedbackId = "f-1", Message = "first" }, Tenant, at: T0.AddMinutes(1));
        Send(new FeedbackSubmittedV1 { FeedbackId = "f-1", Message = "first" }, Tenant, at: T0.AddMinutes(1));
        Assert.That(_log.Errors.Count(e => e.Contains("reuses the id")), Is.Zero, "the same message again is a replay, not a fault");

        Send(new FeedbackSubmittedV1 { FeedbackId = "f-1", Message = "second" }, Tenant, at: T0.AddMinutes(2));
        Assert.That((Doc("f-1").Message, Doc("f-1").CreatedAt), Is.EqualTo(((string?)"first", (DateTime?)T0.AddMinutes(1))));
        Assert.That(_log.Errors.Count(e => e.Contains("reuses the id")), Is.EqualTo(1));
    }

    // ── registrations ──

    [Test]
    public void A_registration_lives_in_the_platforms_partition_and_names_the_account_that_approved_it()
    {
        const string deviceCode = "k3y-th4t-r3d33ms-4-k3y";
        Send(new RegistrationRequestedV1 { AgentLabel = "Claude Desktop", Email = "x@y.z", UserCode = "7HGDC6W7", CreatedAt = T0, ExpiresAt = T0.AddMinutes(15) }, deviceCode, tenant: null);
        var pending = Doc(deviceCode, SynchroniserService.PlatformTenantId);
        Assert.That((pending.DocType, pending.Status, pending.TenantId, pending.UserCode, pending.AgentLabel, pending.ExpiresAt),
            Is.EqualTo((DocTypes.Registration, (string?)"pending", (string?)null, (string?)"7HGDC6W7", (string?)"Claude Desktop", (DateTime?)T0.AddMinutes(15))));

        Send(new RegistrationApprovedV1 { TenantId = Tenant.ToUpperInvariant(), ApprovedAt = T0.AddMinutes(1) }, deviceCode, Tenant);
        Send(new RegistrationClaimedV1 { TenantId = Tenant, KeyLabel = "Claude Desktop", ClaimedAt = T0.AddMinutes(2) }, deviceCode, Tenant);
        var claimed = Doc(deviceCode, SynchroniserService.PlatformTenantId);
        Assert.That((claimed.Status, claimed.TenantId, claimed.ApprovedAt, claimed.ClaimedAt, claimed.Applies),
            Is.EqualTo(((string?)"claimed", (string?)Tenant, (DateTime?)T0.AddMinutes(1), (DateTime?)T0.AddMinutes(2), T0.AddMinutes(2))));
        Assert.That(Holds(deviceCode), Is.False, "the registration stays the platform's: its account is a field");
    }

    [Test]
    public void A_registration_keeps_the_connection_name_and_the_credential_lifetime_the_agent_asked_for()
    {
        Send(new RegistrationRequestedV1 { AgentLabel = "best", UserCode = "CDFGHJKM", CreatedAt = T0, ExpiresAt = T0.AddMinutes(15), Connection = "windlet", CredentialLifetime = "session" }, "named", tenant: null);
        Send(new RegistrationRequestedV1 { AgentLabel = "best", UserCode = "CDFGHJKN", CreatedAt = T0, ExpiresAt = T0.AddMinutes(15) }, "written-before-0-9-17", tenant: null);
        Assert.That((Doc("named", SynchroniserService.PlatformTenantId).Connection, Doc("named", SynchroniserService.PlatformTenantId).CredentialLifetime),
            Is.EqualTo(((string?)"windlet", (string?)"session")));
        Assert.That((Doc("written-before-0-9-17", SynchroniserService.PlatformTenantId).Connection, Doc("written-before-0-9-17", SynchroniserService.PlatformTenantId).CredentialLifetime),
            Is.EqualTo(((string?)null, (string?)"durable")), "an event written before the fields is a durable, unnamed connection");
    }

    [Test]
    public void A_credential_lifetime_that_is_neither_durable_nor_session_is_projected_durable_and_said_so()
    {
        Send(new RegistrationRequestedV1 { AgentLabel = "best", UserCode = "CDFGHJKM", CreatedAt = T0, ExpiresAt = T0.AddMinutes(15), CredentialLifetime = "Session" }, "odd", tenant: null);
        Assert.That(Doc("odd", SynchroniserService.PlatformTenantId).CredentialLifetime, Is.EqualTo("durable"));
        Assert.That(_log.Errors.Count(e => e.Contains("neither durable nor session")), Is.EqualTo(1));
        Assert.That(_log.Errors.Any(e => e.Contains("odd")), Is.False, "a registration id never reaches a log line");
    }

    [Test]
    public void A_denied_registration_says_so()
    {
        const string deviceCode = "another-device-code";
        Send(new RegistrationRequestedV1 { AgentLabel = "agent", UserCode = "CDFGHJKM", CreatedAt = T0, ExpiresAt = T0.AddMinutes(15) }, deviceCode, tenant: null);
        Send(new RegistrationDeniedV1 { TenantId = Tenant, DeniedAt = T0.AddMinutes(3) }, deviceCode, Tenant);
        var denied = Doc(deviceCode, SynchroniserService.PlatformTenantId);
        Assert.That((denied.Status, denied.TenantId, denied.DeniedAt), Is.EqualTo(((string?)"denied", (string?)Tenant, (DateTime?)T0.AddMinutes(3))));
    }

    [Test]
    public void A_decision_on_a_registration_never_seen_is_a_gap_whose_log_never_names_the_device_code()
    {
        const string deviceCode = "secret-device-code-1234";
        Send(new RegistrationApprovedV1 { TenantId = Tenant, ApprovedAt = T0 }, deviceCode, Tenant);
        Assert.That(_store.Docs, Is.Empty);
        Assert.That(_log.Errors.Count(e => e.Contains("never declared")), Is.EqualTo(1));
        Assert.That(_log.ToString(), Does.Not.Contain(deviceCode));
    }

    [Test]
    public void An_administrators_agent_and_key_live_in_the_platforms_partition()
    {
        const string registration = "admin-device-code"; const string admin = "a9b8c7d6-0000-4000-8000-000000000001";
        Send(new AdminRegistrationRequestedV1 { AgentLabel = "Claude Code", UserCode = "CDFGHJKM", CreatedAt = T0, ExpiresAt = T0.AddMinutes(15) }, registration, tenant: null);
        Send(new AdminRegistrationApprovedV1 { AdminId = admin, AdminEmail = "owner@windlet.io", ApprovedAt = T0.AddMinutes(1) }, registration, tenant: null);
        Send(new AdminRegistrationClaimedV1 { AdminId = admin, KeyLabel = "Claude Code", ClaimedAt = T0.AddMinutes(2) }, registration, tenant: null);
        Send(new AdminKeyIssuedV1 { Hash = new string('c', 64), Label = "Claude Code", Email = "owner@windlet.io", IssuedAt = T0.AddMinutes(2) }, admin, tenant: null);

        var request = Doc(registration, SynchroniserService.PlatformTenantId);
        Assert.That((request.DocType, request.Status, request.AdminId, request.Email), Is.EqualTo((DocTypes.AdminRegistration, (string?)"claimed", (string?)admin, (string?)"owner@windlet.io")));
        var holder = Doc(admin, SynchroniserService.PlatformTenantId);
        Assert.That((holder.DocType, holder.AdminId, holder.KeyHash, holder.KeyLabel, holder.Email, holder.KeyCreatedAt),
            Is.EqualTo((DocTypes.Administrator, (string?)admin, (string?)new string('c', 64), (string?)"Claude Code", (string?)"owner@windlet.io", (DateTime?)T0.AddMinutes(2))));

        Send(new AdminKeyRevokedV1 { RevokedAt = T0.AddMinutes(5) }, admin, tenant: null);
        Assert.That((Doc(admin, SynchroniserService.PlatformTenantId).KeyHash, Doc(admin, SynchroniserService.PlatformTenantId).Email), Is.EqualTo(((string?)null, (string?)"owner@windlet.io")));
    }

    // ── what the account is told (the change stream) ──

    [Test]
    public void Every_change_to_an_account_tells_it_once_and_a_gap_tells_nothing()
    {
        Send(new ApiKeyGeneratedV1 { Hash = new string('a', 64) }, Tenant);   // never onboarded: a gap
        Assert.That(_stream.Appended, Is.Empty);

        Onboard();
        Send(new BillingIdentitySetV1 { LegalName = "Jo Ltd", Country = "IE", BillingEmail = "b@x.com", SetAt = T0.AddMinutes(1) }, Tenant, at: T0.AddMinutes(1));
        Send(new ApiKeyGeneratedV1 { Hash = new string('a', 64) }, Tenant, at: T0.AddMinutes(2));
        Send(new AccountClosedV1 { ClosedAt = T0.AddDays(1) }, Tenant, at: T0.AddDays(1));

        Assert.That(Told("AccountChanged"), Is.EqualTo(new (string, string?)[]
        {
            (Tenant, "IndividualOnboarded"), (Tenant, "BillingIdentitySet"), (Tenant, "ApiKeyGenerated"), (Tenant, "AccountClosed")
        }));
    }

    [Test]
    public void Every_change_to_an_account_is_told_on_its_stream_as_AccountChanged_by_the_events_name_alone()
    {
        Send(new ApiKeyGeneratedV2 { KeyId = "k-1", Hash = new string('a', 64), KeyLabel = "laptop" }, Tenant);   // never onboarded: a gap
        Assert.That(_stream.Appended, Is.Empty);

        Onboard();
        Send(new ApiKeyGeneratedV2 { KeyId = "k-1", Hash = new string('a', 64), KeyLabel = "laptop" }, Tenant, at: T0.AddMinutes(1));
        Send(new ApiKeyRevokedV2 { KeyId = "k-1", RevokedAt = T0.AddMinutes(2) }, Tenant, at: T0.AddMinutes(2));

        Assert.That(_stream.Appended.Select(t => (t.TenantId, t.Envelope["type"]!.GetValue<string>(), t.Envelope["data"]!["event"]!.GetValue<string>())), Is.EqualTo(new[]
        {
            (Tenant, "AccountChanged", "IndividualOnboarded"), (Tenant, "AccountChanged", "ApiKeyGenerated"), (Tenant, "AccountChanged", "ApiKeyRevoked")
        }), "Windlet.Ui#136: an open page and the account's agents hear it, by name with no version");
        var told = _stream.Appended[1].Envelope;
        Assert.Multiple(() =>
        {
            Assert.That(_stream.Positions, Has.Count.EqualTo(3), "one append an event");
            Assert.That(((System.Text.Json.Nodes.JsonObject)told["data"]!).Select(p => p.Key), Is.EqualTo(new[] { "event" }), "never the key's label, id or hash");
            Assert.That(told["correlationid"]!.GetValue<string>(), Is.EqualTo(Tenant));
            Assert.That(told["time"]!.GetValue<string>(), Does.StartWith("2026-10-23T09:01:00"));
            Assert.That(told.ToJsonString(), Does.Not.Contain(new string('a', 64)).And.Not.Contain("laptop"));
        });
    }

    [Test]
    public void A_forgotten_account_is_deleted_and_its_pages_hear_it()
    {
        Onboard();
        var (data, metadata) = Events.Of(new { TenantId = Tenant.ToUpperInvariant() }, Tenant, Tenant, T0.AddDays(1));
        _sut.ProcessEventAppeared("TenantForgottenV1", data, metadata);

        Assert.That(Holds(Tenant), Is.False);
        Assert.That(Told("AccountChanged").Last(), Is.EqualTo((Tenant, "TenantForgotten")));
    }

    [Test]
    public void A_workspace_tells_itself_and_its_owner()
    {
        Send(new WorkspaceOnboardedV1 { Name = "Acme", OwnerId = Tenant, CreatedAt = T0 }, Workspace, Workspace);
        Assert.That(Told("AccountChanged").Select(t => t.TenantId), Is.EqualTo(new[] { Workspace }));
        Assert.That(_stream.Appended.Where(a => a.Envelope["type"]!.GetValue<string>() == "WorkspaceChanged").Select(a => (a.TenantId, a.Envelope["data"]!["workspace"]!.GetValue<string>())),
            Is.EquivalentTo(new[] { (Workspace, Workspace), (Tenant, Workspace) }));
    }

    [Test]
    public void A_registration_tells_the_account_that_decided_and_never_names_the_registration()
    {
        const string deviceCode = "k3y-th4t-r3d33ms-4-k3y";
        var searchableWhenTold = new List<string[]>();
        _stream.OnAppend = (_, envelope) => { if (envelope["type"]!.GetValue<string>() == "RegistrationChanged") searchableWhenTold.Add(_store.MadeSearchable.ToArray()); _store.MadeSearchable.Clear(); };
        Send(new RegistrationRequestedV1 { AgentLabel = "agent", UserCode = "7HGDC6W7", CreatedAt = T0, ExpiresAt = T0.AddMinutes(15) }, deviceCode, tenant: null);
        Assert.That(_stream.Appended, Is.Empty, "a request belongs to nobody yet");
        Send(new RegistrationApprovedV1 { TenantId = Tenant, ApprovedAt = T0.AddMinutes(1) }, deviceCode, Tenant);
        Send(new RegistrationClaimedV1 { TenantId = Tenant, ClaimedAt = T0.AddMinutes(2) }, deviceCode, Tenant);

        var told = _stream.Appended.Where(a => a.Envelope["type"]!.GetValue<string>() == "RegistrationChanged").ToList();
        Assert.That(told.Select(t => (t.TenantId, t.Envelope["correlationid"]!.GetValue<string>(), t.Envelope["data"]!["status"]!.GetValue<string>(), t.Envelope["data"]!["agent"]!.GetValue<string>())),
            Is.EqualTo(new[] { (Tenant, Tenant, "approved", "agent"), (Tenant, Tenant, "claimed", "agent") }), "the approving page follows its agent by the label it showed");
        Assert.That(string.Join("", told.Select(t => t.Envelope.ToJsonString())), Does.Not.Contain(deviceCode).And.Not.Contain("7HGDC6W7"));
        Assert.That(searchableWhenTold, Has.Count.EqualTo(2).And.All.Contain(SynchroniserService.PlatformTenantId), "the request is searchable before its account is told");
    }

    [Test]
    public void A_message_on_the_thread_is_made_searchable_and_then_told_with_its_author_never_its_words()
    {
        Onboard();
        Send(new FeedbackSubmittedV1 { FeedbackId = "f-1", Message = "my job never started" }, Tenant, at: T0.AddMinutes(1));
        Send(new SupportReplyPostedV1 { ReplyId = "r-1", Message = "looking now" }, Tenant, at: T0.AddMinutes(2));
        Send(new SupportReplyPostedV1 { ReplyId = "f-1", Message = "over the person's" }, Tenant, at: T0.AddMinutes(3));   // refused: nothing told

        var told = _stream.Appended.Where(a => a.TenantId == Tenant && a.Envelope["type"]!.GetValue<string>() is "FeedbackSubmitted" or "SupportReplyPosted").ToList();
        Assert.That(told.Select(t => (t.Envelope["data"]!["message_id"]!.GetValue<string>(), t.Envelope["data"]!["author"]!.GetValue<string>())), Is.EqualTo(new[] { ("f-1", "user"), ("r-1", "support") }));
        Assert.That(_store.MadeSearchable, Is.EqualTo(new[] { Tenant, Tenant }), "the thread is a search: searchable before the page re-reads it");
        Assert.That(_stream.Appended.Select(t => t.Envelope.ToJsonString()), Has.None.Contain("my job never started"));
    }

    [Test]
    public void An_administrators_agent_and_key_tell_no_account()
    {
        Send(new AdminRegistrationRequestedV1 { AgentLabel = "a", UserCode = "CDFGHJKM", CreatedAt = T0, ExpiresAt = T0.AddMinutes(15) }, "admin-code", tenant: null);
        Send(new AdminRegistrationApprovedV1 { AdminId = "admin-1", ApprovedAt = T0 }, "admin-code", tenant: null);
        Send(new AdminKeyIssuedV1 { Hash = new string('c', 64), IssuedAt = T0 }, "admin-1", tenant: null);
        Assert.That(_stream.Appended.Select(t => t.TenantId), Is.All.EqualTo(SynchroniserService.AdminFeed));
    }

    [Test]
    public void An_administrators_registration_decided_or_claimed_and_their_key_issued_are_told_on_the_admin_feed_naming_no_code_nor_email()
    {
        const string registration = "admin-device-code-secret"; const string admin = "admin-1";
        var searchableWhenTold = new List<string[]>();
        _stream.OnAppend = (_, envelope) => { if (envelope["type"]!.GetValue<string>() == "AdminRegistrationChanged") searchableWhenTold.Add(_store.MadeSearchable.ToArray()); _store.MadeSearchable.Clear(); };
        Send(new AdminRegistrationRequestedV1 { AgentLabel = "Claude Code", UserCode = "CDFGHJKM", CreatedAt = T0, ExpiresAt = T0.AddMinutes(15) }, registration, tenant: null);
        Send(new AdminRegistrationApprovedV1 { AdminId = admin, AdminEmail = "owner@windlet.io", ApprovedAt = T0.AddMinutes(1) }, registration, tenant: null);
        Send(new AdminRegistrationClaimedV1 { AdminId = admin, KeyLabel = "Claude Code", ClaimedAt = T0.AddMinutes(2) }, registration, tenant: null);
        Send(new AdminKeyIssuedV1 { Hash = new string('c', 64), Label = "Claude Code", Email = "owner@windlet.io", IssuedAt = T0.AddMinutes(2) }, admin, tenant: null);
        Send(new AdminRegistrationRequestedV1 { AgentLabel = "Other", UserCode = "BCDFGHJK", CreatedAt = T0, ExpiresAt = T0.AddMinutes(15) }, "other-device-code", tenant: null);
        Send(new AdminRegistrationDeniedV1 { AdminId = admin, DeniedAt = T0.AddMinutes(3) }, "other-device-code", tenant: null);

        var told = _stream.Appended.Select(t => (t.TenantId, Type: t.Envelope["type"]!.GetValue<string>(), Data: t.Envelope["data"]!)).ToList();
        Assert.That(told.Select(t => t.TenantId), Is.All.EqualTo(SynchroniserService.AdminFeed));
        Assert.That(told.Select(t => (t.Type, t.Type == "AdminKeyIssued" ? t.Data["admin"]!.GetValue<string>() : t.Data["status"]!.GetValue<string>() + "/" + t.Data["event"]!.GetValue<string>())),
            Is.EqualTo(new[] { ("AdminRegistrationChanged", "approved/AdminRegistrationApproved"), ("AdminRegistrationChanged", "claimed/AdminRegistrationClaimed"), ("AdminKeyIssued", admin), ("AdminRegistrationChanged", "denied/AdminRegistrationDenied") }),
            "a request alone tells nothing: the page that looks a code up reads it");
        Assert.That(told.Where(t => t.Type == "AdminRegistrationChanged").Select(t => t.Data["agent"]!.GetValue<string>()), Is.EqualTo(new[] { "Claude Code", "Claude Code", "Other" }));
        var all = string.Join("", _stream.Appended.Select(t => t.Envelope.ToJsonString()));
        Assert.That(new[] { "device-code", "CDFGHJKM", "BCDFGHJK", "owner@windlet.io", new string('c', 64) }.Where(all.Contains), Is.Empty, "no registration id, code, email or hash");
        Assert.That(searchableWhenTold, Has.Count.EqualTo(3).And.All.Contain(SynchroniserService.PlatformTenantId),
            "the activate page looks the code up again by a search: the request is searchable before it is told");
    }

    // ── the streams read ──

    /// <summary>
    /// The subscription is filtered SERVER-side on the stream prefix (Core): nothing downstream filters again, so a same-named event
    /// of DotQuant's or Sudio's would fold if the prefix ever went. The code's default and the shipped settings both name Windlet's,
    /// so Windlet.Accounting's streams must be in a `Windlet…` category to be read at all.
    /// </summary>
    [Test]
    public void Only_windlets_streams_are_read_and_the_siblings_accounts_never_are()
    {
        var shipped = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json", optional: false).Build().Get<Contracts.Settings>()!;
        Assert.That((new Contracts.Settings().StreamPrefix, shipped.StreamPrefix), Is.EqualTo(("Windlet", "Windlet")), "an empty prefix would read the whole shared store");
        bool Read(string stream) => stream.StartsWith(shipped.StreamPrefix, StringComparison.Ordinal);   // what StreamFilter.Prefix lets through
        Assert.That(new[] { $"WindletAccounting-ManagingAccount-{Tenant}", "WindletAccounting-Registering-x", "WindletAccounting-Administering-y" }.All(Read), Is.True);
        Assert.That(new[] { $"Accounting-ManagingAccount-{Tenant}", $"SynionAccounting-ManagingIndividual-{Tenant}" }.Any(Read), Is.False,
            "DotQuant's account streams (category Accounting) and Sudio's are never read");
    }

    [Test]
    public void An_image_started_without_an_environment_reads_no_testbed_settings()
    {
        Assert.That((Program.EnvironmentName(null), Program.EnvironmentName(" "), Program.EnvironmentName("dev")), Is.EqualTo(("Production", "Production", "dev")));
    }

    [Test]
    public void The_shipped_index_is_one_windlet_index_and_the_position_stream_is_windlets()
    {
        var shipped = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json", optional: false).Build().Get<Contracts.Settings>()!;
        Assert.That((shipped.PlatformElasticSearchIndex, shipped.PlatformPositionStreamName, shipped.CatchUpFrom), Is.EqualTo(("windlet-platform", "windlet-platform-position", 0)));
    }
}
