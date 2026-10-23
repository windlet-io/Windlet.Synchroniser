using System.Text.Json;
using Contracts.Events.Accounting;
using Core;
using Microsoft.Extensions.Logging;
using Synchroniser.Platform.Model;

namespace Synchroniser.Platform;

/// <summary>
/// Shared workspaces (2026-10-14, Synion.Docs#94). A workspace is an account of its own: its account's profile is a UserProfile
/// with Kind "workspace" in its own partition, folded by every per-account fact like a person's. Its people are three documents:
/// a Member in the WORKSPACE's partition (what the gates read by id: member:{personId}), a Membership in the PERSON's partition
/// (their list of workspaces: membership:{workspaceId}), and an Invitation in the PLATFORM's partition (found by the invited email,
/// before that person may even have an account). Every Collaborating event carries the workspace as its tenant-id.
/// WHAT IS TOLD IS READABLE: before a WorkspaceChanged goes out, the partitions it touched are made searchable (the projector's
/// writes do not wait for Elasticsearch's refresh), so a page or an agent that re-reads on the message reads the change, once,
/// with no polling. These facts are rare, so the refresh costs nothing the projection would notice. The person an invitation
/// is for hears it on their own group, found by the invited email among the accounts; the email itself never travels.
/// </summary>
public partial class SynchroniserService
{
    private const string WorkspaceKind = "workspace";
    private const string OwnerRole = "owner";
    private const string MemberRole = "member";

    private static string MemberDocId(string personId) => $"member:{personId}";
    private static string MembershipDocId(string workspaceId) => $"membership:{workspaceId}";
    private static string PersonId(string? id) => (id ?? string.Empty).Trim().ToLowerInvariant();

    private void HandleWorkspaceOnboardedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<WorkspaceOnboardedV1>();
        var workspace = AccountOf(ctx);
        var doc = new PlatformDoc
        {
            Id = workspace, DocType = DocTypes.UserProfile, CorrelationId = workspace, TenantId = workspace, Applies = ctx.Applies == default ? e.BillingStart : ctx.Applies,
            LicenseName = e.License, BillingStart = e.BillingStart, LicenseExpiration = e.LicenseExpiration, FeaturesJson = Flat.Json(e.Features ?? []), ApiKeyLabel = string.Empty,
            Kind = WorkspaceKind, Name = e.Name, OwnerId = PersonId(e.OwnerId)
        };
        Indexer.Index(doc, workspace);
        TellProfile(workspace, nameof(WorkspaceOnboardedV1), doc.Applies);
        // The account is the last of the workspace's opening facts (its people were saved first): only now is it whole, so only now is it told.
        TellWorkspace(workspace, nameof(WorkspaceOnboardedV1), doc.Applies, [doc.OwnerId]);
    }

    private void HandleWorkspaceCreatedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var workspace)) return;
        var e = data.ToEvent<WorkspaceCreatedV1>();
        var owner = PersonId(e.OwnerId);
        IndexMember(workspace, owner, e.OwnerEmail, OwnerRole, e.Name, e.CreatedAt);
    }

    private void HandleMemberInvitedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var workspace)) return;
        var e = data.ToEvent<MemberInvitedV1>();
        Indexer.Index(new PlatformDoc
        {
            Id = e.InvitationId, DocType = DocTypes.Invitation, CorrelationId = workspace, TenantId = workspace, WorkspaceId = workspace, Applies = e.InvitedAt,
            Name = e.WorkspaceName, Email = e.Email, InvitedBy = PersonId(e.InvitedBy), InvitedByEmail = e.InvitedByEmail,
            Status = "pending", CreatedAt = e.InvitedAt, UpdatedAt = e.InvitedAt, ExpiresAt = e.ExpiresAt,
            // Who sent the invitation (Synion.Docs#98): its email names them, even one sent again at an alignment.
            SenderId = ctx.SenderId, SenderKind = ctx.SenderKind
        }, PlatformTenantId);
        TellWorkspace(workspace, nameof(MemberInvitedV1), e.InvitedAt, invited: [e.Email]);
    }

    private void HandleMemberJoinedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var workspace)) return;
        var e = data.ToEvent<MemberJoinedV1>();
        var member = PersonId(e.MemberId);
        var name = AnswerInvitation(e.InvitationId, "accepted", e.JoinedAt)?.Name
                   ?? (Load(workspace, workspace, DocTypes.UserProfile, nameof(MemberJoinedV1), out var profile) ? profile.Name : null);
        IndexMember(workspace, member, e.Email, MemberRole, name, e.JoinedAt);
        TellWorkspace(workspace, nameof(MemberJoinedV1), e.JoinedAt, [member]);
    }

    private void HandleInvitationDeclinedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var workspace)) return;
        var e = data.ToEvent<InvitationDeclinedV1>();
        var invitation = AnswerInvitation(e.InvitationId, "declined", e.DeclinedAt);
        TellWorkspace(workspace, nameof(InvitationDeclinedV1), e.DeclinedAt, invited: [invitation?.Email]);
    }

    private void HandleInvitationCancelledV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var workspace)) return;
        var e = data.ToEvent<InvitationCancelledV1>();
        var invitation = AnswerInvitation(e.InvitationId, "cancelled", e.CancelledAt);
        TellWorkspace(workspace, nameof(InvitationCancelledV1), e.CancelledAt, invited: [invitation?.Email]);
    }

    private void HandleMemberRemovedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var workspace)) return;
        var e = data.ToEvent<MemberRemovedV1>();
        var member = PersonId(e.MemberId);
        DropMember(workspace, member);
        TellWorkspace(workspace, nameof(MemberRemovedV1), e.RemovedAt, [member]);
    }

    private void HandleMemberLeftV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var workspace)) return;
        var e = data.ToEvent<MemberLeftV1>();
        var member = PersonId(e.MemberId);
        DropMember(workspace, member);
        TellWorkspace(workspace, nameof(MemberLeftV1), e.LeftAt, [member]);
    }

    /// <summary>
    /// Nobody works in a closed workspace: every Member and Membership goes, so every gate says no at once, and the invitations still
    /// waiting read closed. The workspace's ACCOUNT closes by its own AccountClosedV1 (projects, files), raised in the same act.
    /// </summary>
    private void HandleWorkspaceClosedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var workspace)) return;
        var e = data.ToEvent<WorkspaceClosedV1>();
        // ONE tell for the whole act: every partition refreshed once, every group told once, however many people and invitations.
        var people = _dataReader.GetByTenant(DocTypes.Member, workspace).Select(m => PersonId(m.MemberId)).Where(p => p.Length > 0).ToList();
        foreach (var person in people) DropMember(workspace, person, closing: true);
        var waiting = _dataReader.GetByTenant(DocTypes.Invitation, PlatformTenantId).Where(i => i.WorkspaceId == workspace && i.Status == "pending").ToList();
        foreach (var invitation in waiting) AnswerInvitation(invitation.Id, "closed", e.ClosedAt);
        TellWorkspace(workspace, nameof(WorkspaceClosedV1), e.ClosedAt, people, waiting.Select(i => i.Email));
    }

    /// <summary>
    /// The owner handed the workspace to a member (Synion.Docs#97): the two roles swap in both people's documents (what the gates
    /// read, what their lists show) and the workspace's account names its new owner. Its keys and settings are untouched.
    /// </summary>
    private void HandleWorkspaceHandedOverV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var workspace)) return;
        var e = data.ToEvent<WorkspaceHandedOverV1>();
        var from = PersonId(e.FromOwnerId);
        var to = PersonId(e.ToOwnerId);
        SetRole(workspace, from, MemberRole, e.HandedOverAt);
        SetRole(workspace, to, OwnerRole, e.HandedOverAt);
        if (Load(workspace, workspace, DocTypes.UserProfile, nameof(WorkspaceHandedOverV1), out var profile))
        {
            profile.OwnerId = to; profile.Applies = e.HandedOverAt;
            Indexer.Index(profile, workspace);
            TellProfile(workspace, nameof(WorkspaceHandedOverV1), e.HandedOverAt);
        }
        TellWorkspace(workspace, nameof(WorkspaceHandedOverV1), e.HandedOverAt, [from, to]);
    }

    private void SetRole(string workspace, string person, string role, DateTime at)
    {
        if (Load(MemberDocId(person), workspace, DocTypes.Member, nameof(WorkspaceHandedOverV1), out var member))
        {
            member.Role = role; member.UpdatedAt = at; member.Applies = at;
            Indexer.Index(member, workspace);
        }
        if (Load(MembershipDocId(workspace), person, DocTypes.Membership, nameof(WorkspaceHandedOverV1), out var membership))
        {
            membership.Role = role; membership.UpdatedAt = at; membership.Applies = at;
            Indexer.Index(membership, person);
        }
    }

    private void HandleInvitationEmailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var workspace)) return;
        var e = data.ToEvent<InvitationEmailedV1>();
        if (!Load(e.InvitationId, PlatformTenantId, DocTypes.Invitation, nameof(InvitationEmailedV1), out var doc)) return;
        doc.EmailedAt = e.EmailedAt; doc.EmailError = null; doc.Applies = e.EmailedAt;
        Indexer.Index(doc, PlatformTenantId);
        TellWorkspace(workspace, nameof(InvitationEmailedV1), e.EmailedAt);
    }

    private void HandleInvitationEmailRejectedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out _, out var workspace)) return;
        var e = data.ToEvent<InvitationEmailRejectedV1>();
        if (!Load(e.InvitationId, PlatformTenantId, DocTypes.Invitation, nameof(InvitationEmailRejectedV1), out var doc)) return;
        doc.EmailError = string.IsNullOrWhiteSpace(e.Reason) ? "refused" : e.Reason; doc.Applies = e.RejectedAt;
        Indexer.Index(doc, PlatformTenantId);
        TellWorkspace(workspace, nameof(InvitationEmailRejectedV1), e.RejectedAt);
    }

    private void IndexMember(string workspace, string person, string? email, string role, string? workspaceName, DateTime at)
    {
        if (person.Length == 0) { Logger.LogError("A member of workspace {Workspace} without a person: not projected", workspace); return; }
        Indexer.Index(new PlatformDoc
        {
            Id = MemberDocId(person), DocType = DocTypes.Member, CorrelationId = workspace, TenantId = workspace, WorkspaceId = workspace, MemberId = person,
            Email = string.IsNullOrWhiteSpace(email) ? null : email, Role = role, Name = workspaceName, CreatedAt = at, UpdatedAt = at, Applies = at
        }, workspace);
        // A lane's account in a real workspace: the workspace keeps its member, the lane's own index is not made again (TestAccounts).
        if (TestAccounts.Skips(LiveProcessingStarted, at, person)) return;
        Indexer.Index(new PlatformDoc
        {
            Id = MembershipDocId(workspace), DocType = DocTypes.Membership, CorrelationId = workspace, TenantId = person, WorkspaceId = workspace, MemberId = person,
            Role = role, Name = workspaceName, CreatedAt = at, UpdatedAt = at, Applies = at
        }, person);
    }

    /// <summary>The person is no longer in: both documents go, and their open connections leave the workspace's group at once.</summary>
    private void DropMember(string workspace, string person, bool closing = false)
    {
        if (person.Length == 0) return;
        Indexer.Remove(MemberDocId(person), workspace);
        Indexer.Remove(MembershipDocId(workspace), person);
        // A close takes everyone out: their places end untold, the workspace's close is the one tell.
        _publisherService.RemoveFromGroup(person, workspace, LiveProcessingStarted, tellPresence: !closing);
    }

    /// <summary>Marks an invitation answered; returns it (null when it was never projected).</summary>
    private PlatformDoc? AnswerInvitation(string invitationId, string status, DateTime at)
    {
        if (!Load(invitationId, PlatformTenantId, DocTypes.Invitation, $"Invitation {status}", out var doc)) return null;
        doc.Status = status; doc.UpdatedAt = at; doc.Applies = at;
        Indexer.Index(doc, PlatformTenantId);
        return doc;
    }

    /// <summary>
    /// The workspace's group re-reads its people; the person it concerns re-reads their list of workspaces; the accounts an invitation
    /// is for re-read theirs. Only once live (a catch-up tells nobody), and only after what they will read is searchable.
    /// </summary>
    private void TellWorkspace(string workspace, string eventName, DateTime at, IEnumerable<string?>? people = null, IEnumerable<string?>? invited = null)
    {
        var groups = new List<string> { workspace };
        groups.AddRange((people ?? []).Where(p => !string.IsNullOrEmpty(p)).Select(p => p!));
        if (LiveProcessingStarted)
        {
            foreach (var email in (invited ?? []).Where(e => !string.IsNullOrWhiteSpace(e)).Distinct(StringComparer.OrdinalIgnoreCase))
                groups.AddRange(_dataReader.FindAccountsByEmail(email!));
            foreach (var partition in groups.Append(PlatformTenantId).Distinct()) Indexer.WaitForIndex(partition);
        }
        foreach (var group in groups.Distinct())
            _publisherService.PublishToTenant(group, new WorkspaceChanged { TenantId = group, WorkspaceId = workspace, Event = eventName, Applies = at }, LiveProcessingStarted);
    }
}
