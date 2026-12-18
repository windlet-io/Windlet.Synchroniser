using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Windlet.Synchroniser.Contracts.Events.Accounting;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform.Model;

namespace Windlet.Synchroniser.Platform;

/// <summary>
/// Workspaces (Windlet.Ui#93, Sudio's pattern). A workspace is an account of its own: its Account document has Kind
/// "workspace", in its own partition, folded by every per-account fact like a person's. Its people are three documents: a Member
/// in the WORKSPACE's partition (what the gates read by id: member:{personId}), a Membership in the PERSON's partition (their list
/// of workspaces: membership:{workspaceId}), and an Invitation in the PLATFORM's partition (found by the invited email, before that
/// person may even have an account). Every Collaborating event carries the workspace as its tenant-id.
/// WHAT IS TOLD IS READABLE: before a WorkspaceChanged goes out, the index is made searchable (the projector's writes do not wait
/// for Elasticsearch's refresh), so a page or an agent that re-reads on the message reads the change, once, with no polling. These
/// facts are rare, so the refresh costs nothing the projection would notice. Each is told on the change stream as WorkspaceChanged
/// on the workspace's, its people's and the invited accounts' streams (Windlet.Ui#136), in the event's one append; the person an
/// invitation is for is found by the invited email among the accounts, and the email itself never travels.
/// </summary>
public partial class SynchroniserService
{
    private const string WorkspaceKind = "workspace";
    private const string OwnerRole = "owner";
    private const string MemberRole = "member";

    private static string MemberDocId(string personId) => $"member:{personId}";
    private static string MembershipDocId(string workspaceId) => $"membership:{workspaceId}";
    private static string RemovedDocId(string personId) => $"removed-member:{personId}";
    public static string DirectoryDocId(string provider, string directory) => $"directory:{provider}:{directory}";
    /// <summary>A digest, so neither the provider's id of a person nor their directory is read off a document's id.</summary>
    public static string IdentityDocId(string provider, string directory, string subject) =>
        "identity:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{provider}|{directory}|{subject}"))).ToLowerInvariant();

    private bool Tenant(JsonElement metadata, out EventContext ctx, out string tenant)
    {
        ctx = EventContext.From(metadata);
        tenant = ctx.TenantId ?? string.Empty;
        if (tenant.Length > 0) return true;
        Logger.LogError("Event on stream {Id} carries no tenant-id: not projected", ctx.CorrelationId);
        return false;
    }

    /// <summary>A workspace is an account of its own (its partition is its id, the tenant-id its mapper stamps), with its name and its owner. It opens after its people, so only now is it told.</summary>
    private void HandleWorkspaceOnboardedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<WorkspaceOnboardedV1>();
        var workspace = AccountOf(ctx);
        var at = At(e.CreatedAt, ctx);
        var doc = new PlatformDoc
        {
            Id = workspace, DocType = DocTypes.Account, CorrelationId = ctx.CorrelationId, TenantId = workspace, Applies = at,
            Kind = WorkspaceKind, Name = e.Name, OwnerId = Account(e.OwnerId), CreatedAt = at, KeyLabel = string.Empty
        };
        Indexer.Index(doc, workspace);
        TellWorkspace(workspace, nameof(WorkspaceOnboardedV1), at, [doc.OwnerId], alsoTold: AccountChangedOn(workspace, nameof(WorkspaceOnboardedV1), at));
    }

    private void HandleWorkspaceCreatedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<WorkspaceCreatedV1>();
        IndexMember(workspace, Account(e.OwnerId), e.OwnerEmail, OwnerRole, e.Name, At(e.CreatedAt, ctx));
    }

    private void HandleMemberInvitedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<MemberInvitedV1>();
        var at = At(e.InvitedAt, ctx);
        Indexer.Index(new PlatformDoc
        {
            Id = e.InvitationId, DocType = DocTypes.Invitation, CorrelationId = ctx.CorrelationId, TenantId = workspace, WorkspaceId = workspace, Applies = at,
            Name = e.WorkspaceName, Email = e.Email, Role = RoleOf(e.Role), InvitedBy = Account(e.InvitedBy), InvitedByEmail = Text(e.InvitedByEmail),
            Status = "pending", CreatedAt = at, UpdatedAt = at, ExpiresAt = e.ExpiresAt, SenderId = ctx.SenderId, SenderKind = ctx.SenderKind
        }, PlatformTenantId);
        TellWorkspace(workspace, nameof(MemberInvitedV1), at, invited: [e.Email]);
    }

    private void HandleMemberJoinedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<MemberJoinedV1>();
        var at = At(e.JoinedAt, ctx);
        var member = Account(e.MemberId);
        var name = AnswerInvitation(e.InvitationId, "accepted", at)?.Name
                   ?? (Load(workspace, workspace, DocTypes.Account, nameof(MemberJoinedV1), out var account) ? account.Name : null);
        IndexMember(workspace, member, e.Email, RoleOf(e.Role), name, at);
        Indexer.Remove(RemovedDocId(member), workspace);
        TellWorkspace(workspace, nameof(MemberJoinedV1), at, [member]);
    }

    /// <summary>
    /// The workspace's account names its directory, which the gates read, and the directory names the workspace, which a sign-in reads. A
    /// directory another workspace holds stays that one's: the edge refuses a second, and the first recorded wins when two ran at once.
    /// </summary>
    private void HandleDirectoryConnectedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<DirectoryConnectedV1>();
        var at = At(e.ConnectedAt, ctx);
        if (!Load(workspace, workspace, DocTypes.Account, nameof(DirectoryConnectedV1), out var account)) return;
        (account.DirectoryProvider, account.DirectoryId, account.DirectoryConnectedAt, account.Applies) = (e.Provider, e.Directory, at, at);
        Indexer.Index(account, workspace);
        var id = DirectoryDocId(e.Provider, e.Directory);
        if (_dataReader.TryGet(id, PlatformTenantId, out var held) && held.WorkspaceId != workspace)
            Logger.LogWarning("Workspace {Workspace} connected a directory that opens another workspace: it stays that one's", workspace);
        else
            Indexer.Index(new PlatformDoc { Id = id, DocType = DocTypes.Directory, CorrelationId = ctx.CorrelationId, TenantId = workspace, WorkspaceId = workspace, CreatedAt = at, Applies = at }, PlatformTenantId);
        TellWorkspace(workspace, nameof(DirectoryConnectedV1), at);
    }

    private void HandleDirectoryDisconnectedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<DirectoryDisconnectedV1>();
        var at = At(e.DisconnectedAt, ctx);
        if (Load(workspace, workspace, DocTypes.Account, nameof(DirectoryDisconnectedV1), out var account))
        {
            (account.DirectoryProvider, account.DirectoryId, account.DirectoryConnectedAt, account.Applies) = (null, null, null, at);
            Indexer.Index(account, workspace);
        }
        FreeDirectory(workspace, e.Provider, e.Directory);
        TellWorkspace(workspace, nameof(DirectoryDisconnectedV1), at);
    }

    private void FreeDirectory(string workspace, string? provider, string? directory)
    {
        if (provider is null || directory is null) return;
        var id = DirectoryDocId(provider, directory);
        if (_dataReader.TryGet(id, PlatformTenantId, out var held) && held.WorkspaceId == workspace) Indexer.Remove(id, PlatformTenantId);
    }

    /// <summary>An identity that signs in to an account already keeps it: no later workspace takes it to another's. Told to nobody, since nothing a reader shows changed.</summary>
    private void HandleMemberIdentityLinkedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<MemberIdentityLinkedV1>();
        var at = At(e.LinkedAt, ctx);
        var member = Account(e.MemberId);
        var id = IdentityDocId(e.Provider, e.Directory, e.Subject);
        if (_dataReader.TryGet(id, PlatformTenantId, out var held) && held.MemberId != member)
        {
            Logger.LogWarning("An identity linked in workspace {Workspace} signs in to another account already: it stays that one's", workspace);
            return;
        }
        Indexer.Index(new PlatformDoc { Id = id, DocType = DocTypes.Identity, CorrelationId = ctx.CorrelationId, TenantId = member, MemberId = member, CreatedAt = at, Applies = at }, PlatformTenantId);
    }

    private void HandleMemberAdmittedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<MemberAdmittedV1>();
        var at = At(e.AdmittedAt, ctx);
        var member = Account(e.MemberId);
        var name = Load(workspace, workspace, DocTypes.Account, nameof(MemberAdmittedV1), out var account) ? account.Name : null;
        IndexMember(workspace, member, e.Email, RoleOf(e.Role), name, at);
        Indexer.Remove(RemovedDocId(member), workspace);
        TellWorkspace(workspace, nameof(MemberAdmittedV1), at, [member]);
    }

    private void HandleInvitationDeclinedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<InvitationDeclinedV1>();
        var at = At(e.DeclinedAt, ctx);
        var invitation = AnswerInvitation(e.InvitationId, "declined", at);
        TellWorkspace(workspace, nameof(InvitationDeclinedV1), at, invited: [invitation?.Email]);
    }

    private void HandleInvitationCancelledV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<InvitationCancelledV1>();
        var at = At(e.CancelledAt, ctx);
        var invitation = AnswerInvitation(e.InvitationId, "cancelled", at);
        TellWorkspace(workspace, nameof(InvitationCancelledV1), at, invited: [invitation?.Email]);
    }

    private void HandleMemberRemovedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<MemberRemovedV1>();
        var member = Account(e.MemberId);
        var at = At(e.RemovedAt, ctx);
        // A fold tried again finds the member gone already, and their address on what the first try wrote.
        var email = _dataReader.TryGet(MemberDocId(member), workspace, out var was) || _dataReader.TryGet(RemovedDocId(member), workspace, out was) ? was.Email : null;
        DropMember(workspace, member);
        if (member.Length > 0)
            Indexer.Index(new PlatformDoc { Id = RemovedDocId(member), DocType = DocTypes.RemovedMember, CorrelationId = ctx.CorrelationId, TenantId = workspace, WorkspaceId = workspace, MemberId = member, Email = email, CreatedAt = at, Applies = at }, workspace);
        TellWorkspace(workspace, nameof(MemberRemovedV1), at, [member]);
    }

    private void HandleMemberLeftV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<MemberLeftV1>();
        var member = Account(e.MemberId);
        DropMember(workspace, member);
        TellWorkspace(workspace, nameof(MemberLeftV1), At(e.LeftAt, ctx), [member]);
    }

    /// <summary>
    /// Nobody works in a closed workspace: every Member and Membership goes, so every gate says no at once, and the invitations still
    /// waiting read closed. ONE tell for the whole act, however many people and invitations. The workspace's ACCOUNT closes by its own
    /// AccountClosedV1, raised in the same act.
    /// </summary>
    private void HandleWorkspaceClosedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<WorkspaceClosedV1>();
        var at = At(e.ClosedAt, ctx);
        var closing = Closing(workspace, at);
        foreach (var person in closing.People) DropMember(workspace, person);
        foreach (var invitation in closing.Invitations) AnswerInvitation(invitation, "closed", at);
        if (_dataReader.TryGet(workspace, workspace, out var account)) FreeDirectory(workspace, account.DirectoryProvider, account.DirectoryId);
        TellWorkspace(workspace, nameof(WorkspaceClosedV1), at, [.. closing.People, .. closing.Invited]);
    }

    private sealed record ClosingAudience(List<string> People, List<string> Invitations, List<string> Invited);

    /// <summary>
    /// Who a close takes out and tells: as its first try found them, kept on the workspace's account (ClosingJson) before anything is
    /// removed, since a close tried again after one of its writes failed reads no member and no invitation it had already taken.
    /// Who an invitation is for is looked up first too: an unanswered search tries the fold again.
    /// </summary>
    private ClosingAudience Closing(string workspace, DateTime at)
    {
        var found = Load(workspace, workspace, DocTypes.Account, nameof(WorkspaceClosedV1), out var account);
        if (found && account.ClosingJson is { Length: > 0 } kept && JsonSerializer.Deserialize<ClosingAudience>(kept) is { } again)
            return again;
        var people = _dataReader.MembersOf(workspace).Select(m => Account(m.MemberId ?? string.Empty)).Where(p => p.Length > 0).ToList();
        var waiting = _dataReader.PendingInvitationsOf(workspace);
        var closing = new ClosingAudience(people, waiting.Select(i => i.Id).ToList(), Invited(waiting.Select(i => i.Email)).ToList());
        if (found)
        {
            account.ClosingJson = JsonSerializer.Serialize(closing); account.Applies = at;
            Indexer.Index(account, workspace);
        }
        return closing;
    }

    /// <summary>
    /// The owner handed the workspace to a member: the two roles swap in both people's documents (what the gates read, what their lists
    /// show) and the workspace's account names its new owner. Nothing else of it changes.
    /// </summary>
    private void HandleWorkspaceHandedOverV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<WorkspaceHandedOverV1>();
        var at = At(e.HandedOverAt, ctx);
        var from = Account(e.FromOwnerId);
        var to = Account(e.ToOwnerId);
        SetRole(workspace, from, MemberRole, at, nameof(WorkspaceHandedOverV1));
        SetRole(workspace, to, OwnerRole, at, nameof(WorkspaceHandedOverV1));
        AccountEvent[] owner = [];
        if (Load(workspace, workspace, DocTypes.Account, nameof(WorkspaceHandedOverV1), out var account))
        {
            account.OwnerId = to; account.Applies = at;
            Indexer.Index(account, workspace);
            owner = [AccountChangedOn(workspace, nameof(WorkspaceHandedOverV1), at)];
        }
        TellWorkspace(workspace, nameof(WorkspaceHandedOverV1), at, [from, to], alsoTold: owner);
    }

    /// <summary>The owner set a member's role: their two documents say it from now, and the gates read it on the member's next request.</summary>
    private void HandleMemberRoleSetV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<MemberRoleSetV1>();
        var at = At(e.SetAt, ctx);
        var member = Account(e.MemberId);
        SetRole(workspace, member, RoleOf(e.RoleId), at, nameof(MemberRoleSetV1));
        TellWorkspace(workspace, nameof(MemberRoleSetV1), at, [member]);
    }

    private void HandleInvitationEmailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<InvitationEmailedV1>();
        var at = At(e.EmailedAt, ctx);
        if (!Load(e.InvitationId, PlatformTenantId, DocTypes.Invitation, nameof(InvitationEmailedV1), out var doc)) return;
        doc.EmailedAt = at; doc.EmailError = null; doc.Applies = at;
        Indexer.Index(doc, PlatformTenantId);
        TellWorkspace(workspace, nameof(InvitationEmailedV1), at);
    }

    private void HandleInvitationEmailRejectedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<InvitationEmailRejectedV1>();
        var at = At(e.RejectedAt, ctx);
        if (!Load(e.InvitationId, PlatformTenantId, DocTypes.Invitation, nameof(InvitationEmailRejectedV1), out var doc)) return;
        doc.EmailError = string.IsNullOrWhiteSpace(e.Reason) ? "refused" : e.Reason; doc.Applies = at;
        Indexer.Index(doc, PlatformTenantId);
        TellWorkspace(workspace, nameof(InvitationEmailRejectedV1), at);
    }

    private void SetRole(string workspace, string person, string role, DateTime at, string because)
    {
        if (Load(MemberDocId(person), workspace, DocTypes.Member, because, out var member))
        {
            member.Role = role; member.UpdatedAt = at; member.Applies = at;
            Indexer.Index(member, workspace);
        }
        // A lane's account in a real workspace has no list to change (TestAccounts).
        if (TestAccounts.Skips(LiveProcessingStarted, at, person)) return;
        if (Load(MembershipDocId(workspace), person, DocTypes.Membership, because, out var membership))
        {
            membership.Role = role; membership.UpdatedAt = at; membership.Applies = at;
            Indexer.Index(membership, person);
        }
    }

    private void IndexMember(string workspace, string person, string? email, string role, string? workspaceName, DateTime at)
    {
        if (person.Length == 0) { Logger.LogError("A member of workspace {Workspace} without a person: not projected", workspace); return; }
        Indexer.Index(new PlatformDoc
        {
            Id = MemberDocId(person), DocType = DocTypes.Member, CorrelationId = workspace, TenantId = workspace, WorkspaceId = workspace, MemberId = person,
            Email = Text(email), Role = role, Name = workspaceName, CreatedAt = at, UpdatedAt = at, Applies = at
        }, workspace);
        // A lane's account in a real workspace: the workspace keeps its member, the lane's own partition is not made again (TestAccounts).
        if (TestAccounts.Skips(LiveProcessingStarted, at, person)) return;
        Indexer.Index(new PlatformDoc
        {
            Id = MembershipDocId(workspace), DocType = DocTypes.Membership, CorrelationId = workspace, TenantId = person, WorkspaceId = workspace, MemberId = person,
            Role = role, Name = workspaceName, CreatedAt = at, UpdatedAt = at, Applies = at
        }, person);
    }

    /// <summary>The person is no longer in: both documents go, so the API's gates and their list of workspaces no longer find it.</summary>
    private void DropMember(string workspace, string person)
    {
        if (person.Length == 0) return;
        Indexer.Remove(MemberDocId(person), workspace);
        Indexer.Remove(MembershipDocId(workspace), person);
    }

    /// <summary>Marks an invitation answered; returns it (null when it was never projected).</summary>
    private PlatformDoc? AnswerInvitation(string invitationId, string status, DateTime at)
    {
        if (!Load(invitationId, PlatformTenantId, DocTypes.Invitation, $"Invitation {status}", out var doc)) return null;
        doc.Status = status; doc.UpdatedAt = at; doc.Applies = at;
        Indexer.Index(doc, PlatformTenantId);
        return doc;
    }

    private static string RoleOf(string? role) => string.IsNullOrWhiteSpace(role) ? MemberRole : role.Trim();

    /// <summary>
    /// The workspace re-reads its people; the person it concerns re-reads their list of workspaces; the accounts an invitation is for
    /// re-read theirs: told on the change stream, as <c>WorkspaceChanged</c> to each of them in one append with
    /// <paramref name="alsoTold"/>, replay included, from its checkpoint on, and once live only after what they will read is
    /// searchable: the one index, refreshed once. Who an invitation is for is looked up by its email only when someone will hear
    /// it: an event the change stream has not told yet.
    /// </summary>
    private void TellWorkspace(string workspace, string eventName, DateTime at, IEnumerable<string?>? people = null, IEnumerable<string?>? invited = null, params AccountEvent[] alsoTold)
    {
        var accounts = new List<string> { workspace };
        accounts.AddRange((people ?? []).Where(p => !string.IsNullOrEmpty(p)).Select(p => p!));
        accounts.AddRange(Invited(invited ?? []));
        if (LiveProcessingStarted) Indexer.WaitForIndex(workspace);
        var told = accounts.Distinct().ToList();
        _changes.Append(Recorded, [.. alsoTold, .. told.Select(account => WorkspaceChangedOn(account, workspace, eventName, at))]);
    }

    /// <summary>
    /// The accounts holding these emails, looked up only when someone will hear it: an event the change stream has not told yet. A
    /// search Elasticsearch does not answer fails the event, which is tried again, so a fold whose writes would change what a second
    /// try reads looks up before them. A search it refuses is logged and finds nobody: the fold is projected and told to the rest.
    /// </summary>
    private IEnumerable<string> Invited(IEnumerable<string?> emails)
    {
        var wanted = emails.Where(e => !string.IsNullOrWhiteSpace(e)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (wanted.Count == 0 || !_changes.Tells(Recorded)) return [];
        try
        {
            return wanted.SelectMany(email => _dataReader.FindAccountsByEmail(email!)).ToList();
        }
        catch (InvalidOperationException e) when (e is not StoreUnavailableException)
        {
            Logger.LogError("Who an invitation is for was not found, the search refused: {Reason}; the invited are not told", e.Message);
            return [];
        }
    }

    /// <summary>
    /// <c>WorkspaceChanged</c> on one account's stream (Windlet.Ui#136): the workspace's id and the event's name without its version,
    /// correlated by the workspace; never an email, a role or a name. The reader re-reads list-workspace-members, list-workspaces or
    /// list-invitations.
    /// </summary>
    public static AccountEvent WorkspaceChangedOn(string account, string workspace, string eventName, DateTime at) =>
        new(account, Envelope("WorkspaceChanged", new JsonObject { ["workspace"] = workspace, ["event"] = Unversioned(eventName) }, workspace, at, node: null, nodeOnly: false));
}
