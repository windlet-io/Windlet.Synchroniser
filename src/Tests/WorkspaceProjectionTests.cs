using Contracts.Events.Accounting;
using Core;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Synchroniser.Platform;
using Synchroniser.Platform.Model;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// Shared workspaces (Synion.Docs#94): the workspace's account is a profile in its own partition; its people are a Member in the
/// workspace's partition (what the gates read), a Membership in the person's (their list), and an Invitation in the platform's.
/// </summary>
public class WorkspaceProjectionTests
{
    private const string Workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string Owner = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Maria = "6f2a1c4e-2222-4bbb-9ccc-000000000002";
    private const string Invitation = "a1b2c3d4-0000-4000-8000-000000000001";
    private const string Platform = "platform-001";
    private static readonly DateTime T0 = new(2026, 10, 14, 9, 0, 0, DateTimeKind.Utc);

    private FakePlatformStore _store = null!;
    private FakePublisher _hub = null!;
    private SynchroniserService _sut = null!;

    [SetUp]
    public void Setup()
    {
        _store = new FakePlatformStore(); _hub = new FakePublisher();
        _sut = new SynchroniserService(_store, _hub, Events.Params(_store, "Synchroniser.Platform"), NullLogger.Instance);
    }

    private void Send(object evt, DateTime at, string tenant = Workspace)
    {
        var (data, metadata) = Events.Of(evt, tenant, tenant, at);
        _sut.ProcessEventAppeared(evt.GetType().Name, data, metadata);
    }

    private PlatformDoc? Find(string id, string tenant) => _store.TryGet(id, tenant, out var doc) ? doc : null;
    private List<(string Group, WorkspaceChanged Message)> Told() =>
        _hub.TenantMessages.Where(m => m.Message is WorkspaceChanged).Select(m => (m.TenantId, (WorkspaceChanged)m.Message)).ToList();

    private void Open()
    {
        Send(new WorkspaceCreatedV1 { Name = "Acme video team", OwnerId = Owner, OwnerEmail = "owner@example.com", CreatedAt = T0 }, T0);
        Send(new WorkspaceOnboardedV1 { Name = "Acme video team", OwnerId = Owner, License = "Beta", Features = ["Video generation"], BillingStart = T0 }, T0);
    }

    private void InviteAndJoin()
    {
        Send(new MemberInvitedV1 { InvitationId = Invitation, Email = "maria@example.com", WorkspaceName = "Acme video team", InvitedBy = Owner, InvitedByEmail = "owner@example.com", InvitedAt = T0.AddMinutes(5), ExpiresAt = T0.AddDays(14) }, T0.AddMinutes(5));
        Send(new MemberJoinedV1 { InvitationId = Invitation, MemberId = Maria, Email = "maria@example.com", JoinedAt = T0.AddHours(1) }, T0.AddHours(1));
    }

    [Test]
    public void The_workspace_account_is_a_profile_of_its_own_and_its_owner_is_a_member_who_holds_it_in_their_list()
    {
        Open();

        var profile = Find(Workspace, Workspace)!;
        Assert.That((profile.DocType, profile.Kind, profile.Name, profile.OwnerId, profile.LicenseName, profile.Email, profile.Hash),
            Is.EqualTo((DocTypes.UserProfile, "workspace", "Acme video team", Owner, "Beta", (string?)null, (string?)null)));
        var member = Find($"member:{Owner}", Workspace)!;
        Assert.That((member.DocType, member.MemberId, member.Role, member.Email, member.WorkspaceId), Is.EqualTo((DocTypes.Member, Owner, "owner", "owner@example.com", Workspace)));
        var membership = Find($"membership:{Workspace}", Owner)!;
        Assert.That((membership.DocType, membership.TenantId, membership.Role, membership.Name), Is.EqualTo((DocTypes.Membership, Owner, "owner", "Acme video team")));
        Assert.That(Told().Select(t => t.Group), Is.EquivalentTo(new[] { Workspace, Owner }), "the workspace's page and the owner's list both re-read");
    }

    [Test]
    public void The_workspace_account_folds_per_account_facts_as_a_persons_does()
    {
        Open();
        Send(new ModelProviderKeySetV1 { Provider = "openai", KeyCiphertext = "cipher", KeyHint = "…abcd", SetAt = T0.AddMinutes(2) }, T0.AddMinutes(2));

        Assert.That(Find(Workspace, Workspace)!.ModelProviderKeysJson, Does.Contain("cipher"), "the keys every member's work uses live on the workspace's own profile");
    }

    [Test]
    public void An_invitation_waits_in_the_platform_partition_and_joining_makes_a_member_in_both_partitions()
    {
        Open();
        _hub.TenantMessages.Clear();
        InviteAndJoin();

        var invitation = Find(Invitation, Platform)!;
        Assert.That((invitation.DocType, invitation.Status, invitation.Email, invitation.WorkspaceId, invitation.Name, invitation.InvitedBy, invitation.ExpiresAt),
            Is.EqualTo((DocTypes.Invitation, "accepted", "maria@example.com", Workspace, "Acme video team", Owner, (DateTime?)T0.AddDays(14))));
        Assert.That(Find($"member:{Maria}", Workspace)!.Role, Is.EqualTo("member"));
        Assert.That(Find($"membership:{Workspace}", Maria)!.Name, Is.EqualTo("Acme video team"));
        Assert.That(Told().Select(t => t.Group), Is.EqualTo(new[] { Workspace, Workspace, Maria }), "the invitation told the workspace; the join told it and Maria");
        Assert.That(System.Text.Json.JsonSerializer.Serialize(Told().Select(t => t.Message)), Does.Not.Contain("maria@"), "never the invited email on the wire");
    }

    [Test]
    public void A_declined_or_withdrawn_invitation_reads_so_and_makes_nobody_a_member()
    {
        Open();
        Send(new MemberInvitedV1 { InvitationId = Invitation, Email = "maria@example.com", WorkspaceName = "Acme video team", InvitedBy = Owner, InvitedAt = T0, ExpiresAt = T0.AddDays(14) }, T0);
        Send(new InvitationDeclinedV1 { InvitationId = Invitation, DeclinedAt = T0.AddMinutes(30) }, T0.AddMinutes(30));
        Assert.That(Find(Invitation, Platform)!.Status, Is.EqualTo("declined"));

        const string second = "a1b2c3d4-0000-4000-8000-000000000002";
        Send(new MemberInvitedV1 { InvitationId = second, Email = "luca@example.com", WorkspaceName = "Acme video team", InvitedBy = Owner, InvitedAt = T0, ExpiresAt = T0.AddDays(14) }, T0);
        Send(new InvitationCancelledV1 { InvitationId = second, CancelledBy = Owner, CancelledAt = T0.AddMinutes(40) }, T0.AddMinutes(40));
        Assert.That(Find(second, Platform)!.Status, Is.EqualTo("cancelled"));
        Assert.That(_store.GetByTenant(DocTypes.Member, Workspace), Has.Count.EqualTo(1), "the owner alone");
    }

    [Test]
    public void A_removed_or_departed_member_is_gone_from_both_partitions_at_once()
    {
        Open();
        InviteAndJoin();
        _hub.TenantMessages.Clear();

        Send(new MemberRemovedV1 { MemberId = Maria, RemovedBy = Owner, RemovedAt = T0.AddHours(2) }, T0.AddHours(2));

        Assert.That(Find($"member:{Maria}", Workspace), Is.Null, "the gates say no at her next call");
        Assert.That(_hub.RemovedFromGroups, Does.Contain((Maria, Workspace)), "and her open connections leave the workspace's group now");
        Assert.That(Find($"membership:{Workspace}", Maria), Is.Null, "and her list no longer holds it");
        Assert.That(Told().Select(t => (t.Group, t.Message.Event)), Is.EqualTo(new[] { (Workspace, nameof(MemberRemovedV1)), (Maria, nameof(MemberRemovedV1)) }));

        InviteAndJoin();
        Send(new MemberLeftV1 { MemberId = Maria, LeftAt = T0.AddHours(3) }, T0.AddHours(3));
        Assert.That(Find($"member:{Maria}", Workspace), Is.Null);
        Assert.That(Find($"membership:{Workspace}", Maria), Is.Null);
    }

    [Test]
    public void A_hand_over_swaps_the_two_roles_in_both_partitions_and_the_account_names_its_new_owner()
    {
        Open();
        InviteAndJoin();
        Send(new ModelProviderKeySetV1 { Provider = "openai", KeyCiphertext = "cipher", KeyHint = "…abcd", SetAt = T0.AddMinutes(90) }, T0.AddMinutes(90));
        _hub.TenantMessages.Clear();

        Send(new WorkspaceHandedOverV1 { FromOwnerId = Owner, ToOwnerId = Maria, HandedOverAt = T0.AddHours(2) }, T0.AddHours(2));

        Assert.That((Find($"member:{Maria}", Workspace)!.Role, Find($"member:{Owner}", Workspace)!.Role), Is.EqualTo(("owner", "member")), "what the gates read");
        Assert.That((Find($"membership:{Workspace}", Maria)!.Role, Find($"membership:{Workspace}", Owner)!.Role), Is.EqualTo(("owner", "member")), "what their lists show");
        var profile = Find(Workspace, Workspace)!;
        Assert.That(profile.OwnerId, Is.EqualTo(Maria));
        Assert.That(profile.ModelProviderKeysJson, Does.Contain("cipher"), "the keys stay as they were");
        Assert.That(Told().Select(t => (t.Group, t.Message.Event)), Is.EqualTo(new[] {
            (Workspace, nameof(WorkspaceHandedOverV1)), (Owner, nameof(WorkspaceHandedOverV1)), (Maria, nameof(WorkspaceHandedOverV1)) }), "both people hear it");
    }

    [Test]
    public void Live_what_is_told_is_searchable_first_and_the_invited_person_hears_it_on_their_own_group_without_the_email()
    {
        _sut.StartLiveProcessing();
        // Maria has an account already; Luca does not.
        _store.Index(new PlatformDoc { Id = Maria, DocType = DocTypes.UserProfile, TenantId = Maria, Email = "maria@example.com" }, Maria);
        Open();
        _hub.TenantMessages.Clear(); _store.MadeSearchable.Clear();

        Send(new MemberInvitedV1 { InvitationId = Invitation, Email = "maria@example.com", WorkspaceName = "Acme video team", InvitedBy = Owner, InvitedAt = T0, ExpiresAt = T0.AddDays(14) }, T0);
        Assert.That(Told().Select(t => t.Group), Is.EquivalentTo(new[] { Workspace, Maria }), "the workspace's members page and Maria's own page re-read");
        Assert.That(_store.MadeSearchable, Is.SupersetOf(new[] { Workspace, Maria, Platform }), "what they will read is searchable before they are told");
        Assert.That(System.Text.Json.JsonSerializer.Serialize(Told().Select(t => t.Message)), Does.Not.Contain("maria@"));

        _hub.TenantMessages.Clear();
        Send(new MemberInvitedV1 { InvitationId = "a1b2c3d4-0000-4000-8000-000000000009", Email = "luca@example.com", WorkspaceName = "Acme video team", InvitedBy = Owner, InvitedAt = T0, ExpiresAt = T0.AddDays(14) }, T0);
        Assert.That(Told().Select(t => t.Group), Is.EqualTo(new[] { Workspace }), "nobody else to tell until Luca has an account");

        _hub.TenantMessages.Clear();
        Send(new InvitationCancelledV1 { InvitationId = Invitation, CancelledBy = Owner, CancelledAt = T0.AddMinutes(5) }, T0.AddMinutes(5));
        Assert.That(Told().Select(t => t.Group), Is.EquivalentTo(new[] { Workspace, Maria }), "the withdrawal reaches her too");
    }

    [Test]
    public void Live_a_close_tells_everyone_once_and_makes_each_partition_searchable_once()
    {
        _sut.StartLiveProcessing();
        _store.Index(new PlatformDoc { Id = "luca", DocType = DocTypes.UserProfile, TenantId = "luca", Email = "Luca@Example.com" }, "luca");
        Open();
        InviteAndJoin();
        Send(new MemberInvitedV1 { InvitationId = "a1b2c3d4-0000-4000-8000-000000000003", Email = "luca@example.com", WorkspaceName = "Acme video team", InvitedBy = Maria, InvitedAt = T0.AddHours(2), ExpiresAt = T0.AddDays(15) }, T0.AddHours(2));
        _hub.TenantMessages.Clear(); _store.MadeSearchable.Clear();

        Send(new WorkspaceClosedV1 { ClosedBy = Owner, ClosedAt = T0.AddDays(1) }, T0.AddDays(1));

        Assert.That(Told().Select(t => t.Group), Is.EquivalentTo(new[] { Workspace, Owner, Maria, "luca" }), "the owner, the member, and Luca whose invitation closed: once each");
        Assert.That(_store.MadeSearchable, Is.Unique, "each partition refreshed once, whatever the number of people");
        Assert.That(_hub.RemovedFromGroups, Is.EquivalentTo(new[] { (Owner, Workspace), (Maria, Workspace) }));
    }

    [Test]
    public void A_key_revoked_or_replaced_and_an_account_closed_end_the_connections_its_agents_opened()
    {
        Send(new IndividualOnboardedV1 { Email = "ana@example.com", License = "Beta", BillingStart = T0 }, T0, Owner);
        Send(new ApiKeyGeneratedV1 { Hash = new string('a', 64), Label = "agent", GeneratedAt = T0.AddMinutes(1) }, T0.AddMinutes(1), Owner);
        Send(new ApiKeyRevokedV1 { RevokedAt = T0.AddMinutes(2) }, T0.AddMinutes(2), Owner);
        Send(new AccountClosedV1 { ClosedAt = T0.AddMinutes(3) }, T0.AddMinutes(3), Owner);
        Assert.That(_hub.AgentConnectionsEnded, Is.EqualTo(new[] { Owner, Owner, Owner }));
    }

    [Test]
    public void The_invitation_says_whether_its_email_went_out_or_was_refused_for_good()
    {
        Open();
        InviteAndJoin();
        Send(new InvitationEmailedV1 { InvitationId = Invitation, EmailedAt = T0.AddMinutes(6) }, T0.AddMinutes(6));
        Assert.That((Find(Invitation, Platform)!.EmailedAt, Find(Invitation, Platform)!.EmailError), Is.EqualTo(((DateTime?)T0.AddMinutes(6), (string?)null)));

        const string other = "a1b2c3d4-0000-4000-8000-000000000004";
        Send(new MemberInvitedV1 { InvitationId = other, Email = "nobody@invalid", WorkspaceName = "Acme video team", InvitedBy = Owner, InvitedAt = T0, ExpiresAt = T0.AddDays(14) }, T0);
        Send(new InvitationEmailRejectedV1 { InvitationId = other, Reason = "HTTP 400", RejectedAt = T0.AddMinutes(1) }, T0.AddMinutes(1));
        Assert.That(Find(other, Platform)!.EmailError, Is.EqualTo("HTTP 400"));
        Assert.That(Told().Last().Message.Event, Is.EqualTo(nameof(InvitationEmailRejectedV1)), "the members page re-reads");
    }

    [Test]
    public void Closing_takes_every_member_out_and_closes_the_invitations_still_waiting()
    {
        Open();
        InviteAndJoin();
        const string waiting = "a1b2c3d4-0000-4000-8000-000000000003";
        Send(new MemberInvitedV1 { InvitationId = waiting, Email = "luca@example.com", WorkspaceName = "Acme video team", InvitedBy = Maria, InvitedAt = T0.AddHours(2), ExpiresAt = T0.AddDays(15) }, T0.AddHours(2));

        Send(new WorkspaceClosedV1 { ClosedBy = Owner, ClosedAt = T0.AddDays(1) }, T0.AddDays(1));

        Assert.That(_store.GetByTenant(DocTypes.Member, Workspace), Is.Empty);
        Assert.That(Find($"membership:{Workspace}", Owner), Is.Null);
        Assert.That(Find($"membership:{Workspace}", Maria), Is.Null);
        Assert.That(Find(waiting, Platform)!.Status, Is.EqualTo("closed"));
        Assert.That(Find(Invitation, Platform)!.Status, Is.EqualTo("accepted"), "an answered invitation keeps its answer");
    }
}
