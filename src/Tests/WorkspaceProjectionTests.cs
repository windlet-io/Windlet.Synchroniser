using Windlet.Synchroniser.Contracts.Events.Accounting;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform;
using Windlet.Synchroniser.Platform.Model;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

/// <summary>
/// Workspaces (Windlet.Ui#93): the workspace's account is an Account in its own partition; its people are a Member in
/// the workspace's partition (what the gates read), a Membership in the person's (their list), and an Invitation in the platform's.
/// </summary>
public class WorkspaceProjectionTests
{
    private const string Workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string Owner = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Maria = "6f2a1c4e-2222-4bbb-9ccc-000000000002";
    private const string Invitation = "a1b2c3d4-0000-4000-8000-000000000001";
    private const string Platform = SynchroniserService.PlatformTenantId;
    private static readonly DateTime T0 = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);

    private FakePlatformStore _store = null!;
    private FakeChangeStream _stream = null!;
    private RecordingLogger _log = null!;
    private SynchroniserService _sut = null!;

    [SetUp]
    public void Setup()
    {
        _store = new FakePlatformStore();
        _stream = new FakeChangeStream();
        _log = new RecordingLogger();
        _sut = new SynchroniserService(_store, Events.Params(_store, "Windlet.Synchroniser.Platform"), _log, _stream);
    }

    private void Send(object evt, DateTime at, string tenant = Workspace, IReadOnlyDictionary<string, string>? more = null)
    {
        var (data, metadata) = Events.Of(evt, tenant, tenant, at, more);
        _sut.ProcessEventAppeared(evt.GetType().Name, data, metadata);
    }

    private PlatformDoc? Find(string id, string tenant) => _store.TryGet(id, tenant, out var doc) ? doc : null;
    /// <summary>Each WorkspaceChanged the stream was told: to which account, and the event's name.</summary>
    private List<(string Account, string? Event)> Told() =>
        _stream.Told.Where(t => t.Type == "WorkspaceChanged").Select(t => (t.TenantId, t.Event)).ToList();

    private void Open()
    {
        Send(new WorkspaceCreatedV1 { Name = "Acme Robotics", OwnerId = Owner, OwnerEmail = "owner@example.com", CreatedAt = T0 }, T0);
        Send(new WorkspaceOnboardedV1 { Name = "Acme Robotics", OwnerId = Owner, CreatedAt = T0 }, T0);
    }

    private void Invite(string id = Invitation, string email = "maria@example.com", DateTime? at = null) =>
        Send(new MemberInvitedV1 { InvitationId = id, Email = email, WorkspaceName = "Acme Robotics", InvitedBy = Owner, InvitedByEmail = "owner@example.com", Role = "member", InvitedAt = at ?? T0.AddMinutes(5), ExpiresAt = T0.AddDays(14) }, at ?? T0.AddMinutes(5));

    private void InviteAndJoin()
    {
        Invite();
        Send(new MemberJoinedV1 { InvitationId = Invitation, MemberId = Maria, Email = "maria@example.com", Role = "member", JoinedAt = T0.AddHours(1) }, T0.AddHours(1));
    }

    // ── The company's directory (Windlet.Ui#41) ──

    private const string Entra = "11111111-2222-4333-8444-555555555555";
    private void Connect(DateTime at, string workspace = Workspace) =>
        Send(new DirectoryConnectedV1 { Provider = "microsoft", Directory = Entra, ConnectedBy = Owner, ConnectedAt = at }, at, workspace);
    private void Disconnect(DateTime at) =>
        Send(new DirectoryDisconnectedV1 { Provider = "microsoft", Directory = Entra, DisconnectedBy = Owner, DisconnectedAt = at }, at);
    private string? OpenedBy() => Find(SynchroniserService.DirectoryDocId("microsoft", Entra), Platform)?.WorkspaceId;

    [Test]
    public void A_directory_names_its_workspace_and_the_workspace_its_directory_until_it_is_disconnected()
    {
        Open();
        Connect(T0.AddHours(1));
        var account = Find(Workspace, Workspace)!;
        Assert.That((account.DirectoryProvider, account.DirectoryId, account.DirectoryConnectedAt, account.Name, OpenedBy()),
            Is.EqualTo(((string?)"microsoft", (string?)Entra, (DateTime?)T0.AddHours(1), (string?)"Acme Robotics", (string?)Workspace)));
        Assert.That(Told().Last(), Is.EqualTo((Workspace, (string?)"DirectoryConnected")));

        Disconnect(T0.AddHours(2));
        Assert.That((Find(Workspace, Workspace)!.DirectoryId, OpenedBy()), Is.EqualTo(((string?)null, (string?)null)));
        Assert.That(Told().Last(), Is.EqualTo((Workspace, (string?)"DirectoryDisconnected")));
    }

    [Test]
    public void A_directory_that_opens_a_workspace_stays_its_own_and_a_close_frees_it()
    {
        const string second = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e60";
        Open();
        Send(new WorkspaceOnboardedV1 { Name = "Second", OwnerId = Maria, CreatedAt = T0 }, T0, second);
        Connect(T0.AddHours(1));
        Connect(T0.AddHours(1), second);
        Assert.That(OpenedBy(), Is.EqualTo(Workspace));

        Send(new WorkspaceClosedV1 { ClosedBy = Owner, ClosedAt = T0.AddHours(3) }, T0.AddHours(3));
        Assert.That(OpenedBy(), Is.Null);
    }

    [Test]
    public void Someone_the_directory_admits_is_a_member_as_one_who_was_invited_is()
    {
        Open();
        Connect(T0.AddHours(1));
        Send(new MemberAdmittedV1 { MemberId = Maria, Email = "maria@example.com", Role = "member", AdmittedAt = T0.AddHours(2) }, T0.AddHours(2));
        var member = Find($"member:{Maria}", Workspace)!;
        Assert.That((member.DocType, member.Role, member.Email, Find($"membership:{Workspace}", Maria)!.Name), Is.EqualTo((DocTypes.Member, (string?)"member", (string?)"maria@example.com", (string?)"Acme Robotics")));
        Assert.That(Told().TakeLast(2), Is.EquivalentTo(new[] { (Workspace, (string?)"MemberAdmitted"), (Maria, (string?)"MemberAdmitted") }));
    }

    [Test]
    public void An_identity_signs_in_to_the_first_account_it_was_linked_to_and_its_document_names_neither_it_nor_its_email()
    {
        Open();
        var id = SynchroniserService.IdentityDocId("microsoft", Entra, "maria-oid");
        Send(new MemberIdentityLinkedV1 { MemberId = Maria, Provider = "microsoft", Directory = Entra, Subject = "maria-oid", LinkedAt = T0 }, T0);
        Send(new MemberIdentityLinkedV1 { MemberId = Owner, Provider = "microsoft", Directory = Entra, Subject = "maria-oid", LinkedAt = T0.AddHours(1) }, T0.AddHours(1));
        Assert.That(Find(id, Platform)!.MemberId, Is.EqualTo(Maria));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(Find(id, Platform)), Does.Not.Contain("maria-oid").And.Not.Contain(Entra));
    }

    [Test]
    public void Someone_removed_is_marked_so_until_they_join_by_an_invitation()
    {
        Open();
        InviteAndJoin();
        Send(new MemberRemovedV1 { MemberId = Maria, RemovedBy = Owner, RemovedAt = T0.AddHours(2) }, T0.AddHours(2));
        var removed = Find($"removed-member:{Maria}", Workspace);
        Assert.That((removed?.DocType, removed?.Email), Is.EqualTo(((string?)DocTypes.RemovedMember, (string?)"maria@example.com")));
        Send(new MemberRemovedV1 { MemberId = Maria, RemovedBy = Owner, RemovedAt = T0.AddHours(2) }, T0.AddHours(2));
        Assert.That(Find($"removed-member:{Maria}", Workspace)?.Email, Is.EqualTo("maria@example.com"), "told twice, their address is kept");
        InviteAndJoin();
        Assert.That(Find($"removed-member:{Maria}", Workspace), Is.Null);
    }

    [Test]
    public void The_workspace_is_an_account_of_its_own_and_its_owner_is_a_member_who_holds_it_in_their_list()
    {
        Open();

        var account = Find(Workspace, Workspace)!;
        Assert.That((account.DocType, account.Kind, account.TenantId, account.Name, account.OwnerId, account.Email, account.CreatedAt, account.LegalName, account.BillingSetAt, account.KeyHash),
            Is.EqualTo((DocTypes.Account, (string?)"workspace", (string?)Workspace, (string?)"Acme Robotics", (string?)Owner, (string?)null, (DateTime?)T0, (string?)null, (DateTime?)null, (string?)null)), "a name alone: no billing identity, no key");
        var member = Find($"member:{Owner}", Workspace)!;
        Assert.That((member.DocType, member.MemberId, member.Role, member.Email, member.WorkspaceId, member.TenantId), Is.EqualTo((DocTypes.Member, (string?)Owner, (string?)"owner", (string?)"owner@example.com", (string?)Workspace, (string?)Workspace)));
        var membership = Find($"membership:{Workspace}", Owner)!;
        Assert.That((membership.DocType, membership.TenantId, membership.Role, membership.Name, membership.WorkspaceId), Is.EqualTo((DocTypes.Membership, (string?)Owner, (string?)"owner", (string?)"Acme Robotics", (string?)Workspace)));
        Assert.That(Find(Owner, Owner), Is.Null, "nothing of the owner's own account is written");
        Assert.That(Told().Select(t => t.Account), Is.EquivalentTo(new[] { Workspace, Owner }), "the workspace's page and the owner's list both re-read");
    }

    [Test]
    public void An_owner_named_in_upper_case_is_keyed_as_the_read_model_keys_a_person()
    {
        Send(new WorkspaceCreatedV1 { Name = "Acme Robotics", OwnerId = Owner.ToUpperInvariant(), CreatedAt = T0 }, T0);
        Send(new WorkspaceOnboardedV1 { Name = "Acme Robotics", OwnerId = Owner.ToUpperInvariant(), CreatedAt = T0 }, T0);

        Assert.That((Find($"member:{Owner}", Workspace)?.MemberId, Find(Workspace, Workspace)?.OwnerId), Is.EqualTo(((string?)Owner, (string?)Owner)));
    }

    [Test]
    public void The_workspaces_account_folds_per_account_facts_as_a_persons_does()
    {
        Open();
        Send(new BillingIdentitySetV1 { LegalName = "Acme Ltd", AddressLines = ["1 High St"], Country = "GB", BillingEmail = "b@acme.com", SetAt = T0.AddMinutes(2) }, T0.AddMinutes(2));
        Send(new AccountClosedV1 { Reason = "workspace closed", ClosedAt = T0.AddDays(1) }, T0.AddDays(1));

        var account = Find(Workspace, Workspace)!;
        Assert.That((account.LegalName, account.BillingSetAt, account.ClosedAt, account.ClosedReason), Is.EqualTo(((string?)"Acme Ltd", (DateTime?)T0.AddMinutes(2), (DateTime?)T0.AddDays(1), (string?)"workspace closed")));
    }

    [Test]
    public void An_invitation_waits_in_the_platform_partition_and_joining_makes_a_member_in_both_partitions()
    {
        Open();
        _stream.Appended.Clear();
        Invite();

        var waiting = Find(Invitation, Platform)!;
        Assert.That((waiting.DocType, waiting.Status, waiting.Email, waiting.WorkspaceId, waiting.Name, waiting.InvitedBy, waiting.InvitedByEmail, waiting.Role, waiting.ExpiresAt),
            Is.EqualTo((DocTypes.Invitation, (string?)"pending", (string?)"maria@example.com", (string?)Workspace, (string?)"Acme Robotics", (string?)Owner, (string?)"owner@example.com", (string?)"member", (DateTime?)T0.AddDays(14))));

        Send(new MemberJoinedV1 { InvitationId = Invitation, MemberId = Maria, Email = "maria@example.com", Role = "member", JoinedAt = T0.AddHours(1) }, T0.AddHours(1));

        Assert.That(Find(Invitation, Platform)!.Status, Is.EqualTo("accepted"));
        var member = Find($"member:{Maria}", Workspace)!;
        Assert.That((member.Role, member.Email, member.Name), Is.EqualTo(((string?)"member", (string?)"maria@example.com", (string?)"Acme Robotics")));
        Assert.That(Find($"membership:{Workspace}", Maria)!.Name, Is.EqualTo("Acme Robotics"));
        Assert.That(Told().Select(t => t.Account), Is.EqualTo(new[] { Workspace, Workspace, Maria }), "the invitation told the workspace; the join told it and Maria");
        Assert.That(_stream.Appended.Select(t => t.Envelope.ToJsonString()), Has.None.Contain("maria@"), "never the invited email on the wire");
    }

    [Test]
    public void An_invitation_names_who_sent_it()
    {
        Open();
        Send(new MemberInvitedV1 { InvitationId = Invitation, Email = "maria@example.com", WorkspaceName = "Acme Robotics", InvitedBy = Owner, InvitedAt = T0, ExpiresAt = T0.AddDays(14) }, T0,
            more: new Dictionary<string, string> { ["sender-id"] = Owner, ["sender-kind"] = "agent" });

        Assert.That((Find(Invitation, Platform)!.SenderId, Find(Invitation, Platform)!.SenderKind), Is.EqualTo(((string?)Owner, (string?)"agent")));
    }

    [Test]
    public void An_invitations_email_reads_as_sent_or_refused_with_the_status_only_and_tells_the_workspace()
    {
        const string second = "a1b2c3d4-0000-4000-8000-000000000002";
        Open();
        Invite();
        Invite(second, "luca@example.com");
        Assert.That((Find(Invitation, Platform)!.EmailedAt, Find(Invitation, Platform)!.EmailError), Is.EqualTo(((DateTime?)null, (string?)null)), "not yet sent");
        _stream.Appended.Clear();

        Send(new InvitationEmailedV1 { InvitationId = Invitation, EmailedAt = T0.AddMinutes(6) }, T0.AddMinutes(6));
        Send(new InvitationEmailRejectedV1 { InvitationId = second, Reason = "HTTP 400", RejectedAt = T0.AddMinutes(7) }, T0.AddMinutes(7));

        Assert.That(Find(Invitation, Platform)!.EmailedAt, Is.EqualTo(T0.AddMinutes(6)));
        Assert.That(Find(second, Platform)!.EmailError, Is.EqualTo("HTTP 400"));
        Assert.That(Find(second, Platform)!.Status, Is.EqualTo("pending"), "the invitation still waits: only its email failed");
        Assert.That(Told().Select(t => t.Account), Is.EqualTo(new[] { Workspace, Workspace }));
    }

    [Test]
    public void An_invitations_email_with_no_time_of_its_own_reads_at_the_events_time()
    {
        const string second = "a1b2c3d4-0000-4000-8000-000000000002";
        Open();
        Invite();
        Invite(second, "luca@example.com");

        Send(new InvitationEmailedV1 { InvitationId = Invitation }, T0.AddMinutes(6));
        Send(new InvitationEmailRejectedV1 { InvitationId = second, Reason = "HTTP 400" }, T0.AddMinutes(7));

        Assert.That((Find(Invitation, Platform)!.EmailedAt, Find(Invitation, Platform)!.Applies), Is.EqualTo(((DateTime?)T0.AddMinutes(6), T0.AddMinutes(6))));
        Assert.That(Find(second, Platform)!.Applies, Is.EqualTo(T0.AddMinutes(7)));
    }

    [Test]
    public void A_declined_or_withdrawn_invitation_reads_so_and_makes_nobody_a_member()
    {
        Open();
        Invite();
        Send(new InvitationDeclinedV1 { InvitationId = Invitation, DeclinedAt = T0.AddMinutes(30) }, T0.AddMinutes(30));
        Assert.That(Find(Invitation, Platform)!.Status, Is.EqualTo("declined"));

        const string second = "a1b2c3d4-0000-4000-8000-000000000002";
        Invite(second, "luca@example.com");
        Send(new InvitationCancelledV1 { InvitationId = second, CancelledBy = Owner, CancelledAt = T0.AddMinutes(40) }, T0.AddMinutes(40));
        Assert.That(Find(second, Platform)!.Status, Is.EqualTo("cancelled"));
        Assert.That(_store.MembersOf(Workspace), Has.Count.EqualTo(1), "the owner alone");
    }

    [Test]
    public void A_removed_or_departed_member_is_gone_from_both_partitions_at_once()
    {
        Open();
        InviteAndJoin();
        _stream.Appended.Clear();

        Send(new MemberRemovedV1 { MemberId = Maria, RemovedBy = Owner, RemovedAt = T0.AddHours(2) }, T0.AddHours(2));

        Assert.That(Find($"member:{Maria}", Workspace), Is.Null, "the gates say no at their next call");
        Assert.That(Find($"membership:{Workspace}", Maria), Is.Null, "and their list no longer holds it");
        Assert.That(Told(), Is.EqualTo(new (string, string?)[] { (Workspace, "MemberRemoved"), (Maria, "MemberRemoved") }));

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
        _stream.Appended.Clear();

        Send(new WorkspaceHandedOverV1 { FromOwnerId = Owner, ToOwnerId = Maria, HandedOverAt = T0.AddHours(2) }, T0.AddHours(2));

        Assert.That((Find($"member:{Maria}", Workspace)!.Role, Find($"member:{Owner}", Workspace)!.Role), Is.EqualTo(((string?)"owner", (string?)"member")), "what the gates read");
        Assert.That((Find($"membership:{Workspace}", Maria)!.Role, Find($"membership:{Workspace}", Owner)!.Role), Is.EqualTo(((string?)"owner", (string?)"member")), "what their lists show");
        Assert.That(Find(Workspace, Workspace)!.OwnerId, Is.EqualTo(Maria));
        Assert.That(Told(), Is.EqualTo(new (string, string?)[] {
            (Workspace, "WorkspaceHandedOver"), (Owner, "WorkspaceHandedOver"), (Maria, "WorkspaceHandedOver") }), "both people hear it");
    }

    [Test]
    public void A_role_set_by_the_owner_is_in_both_partitions_and_both_hear_it()
    {
        Open();
        InviteAndJoin();
        _stream.Appended.Clear();

        Send(new MemberRoleSetV1 { MemberId = Maria, RoleId = "admin", PreviousRoleId = "member", SetBy = Owner, SetAt = T0.AddHours(2) }, T0.AddHours(2));

        Assert.That(Find($"member:{Maria}", Workspace)!.Role, Is.EqualTo("admin"), "what the gates read");
        Assert.That(Find($"membership:{Workspace}", Maria)!.Role, Is.EqualTo("admin"), "what their list shows");
        Assert.That(Find($"member:{Owner}", Workspace)!.Role, Is.EqualTo("owner"));
        Assert.That(Told(), Is.EqualTo(new (string, string?)[] { (Workspace, "MemberRoleSet"), (Maria, "MemberRoleSet") }));
    }

    [Test]
    public void Closing_takes_every_member_out_and_closes_the_invitations_still_waiting()
    {
        Open();
        InviteAndJoin();
        const string waiting = "a1b2c3d4-0000-4000-8000-000000000003";
        Invite(waiting, "luca@example.com", T0.AddHours(2));

        Send(new WorkspaceClosedV1 { ClosedBy = Owner, ClosedAt = T0.AddDays(1) }, T0.AddDays(1));

        Assert.That(_store.MembersOf(Workspace), Is.Empty);
        Assert.That(Find($"membership:{Workspace}", Owner), Is.Null);
        Assert.That(Find($"membership:{Workspace}", Maria), Is.Null);
        Assert.That(Find(waiting, Platform)!.Status, Is.EqualTo("closed"));
        Assert.That(Find(Invitation, Platform)!.Status, Is.EqualTo("accepted"), "an answered invitation keeps its answer");
    }

    [Test]
    public void Another_workspaces_people_and_invitations_are_untouched_by_a_close()
    {
        const string other = "7c1e2d3f-4a5b-4c6d-8e9f-000000000099";
        const string theirs = "a1b2c3d4-0000-4000-8000-000000000099";
        Open();
        Send(new WorkspaceCreatedV1 { Name = "Other", OwnerId = Maria, CreatedAt = T0 }, T0, other);
        Send(new MemberInvitedV1 { InvitationId = theirs, Email = "luca@example.com", WorkspaceName = "Other", InvitedBy = Maria, InvitedAt = T0, ExpiresAt = T0.AddDays(14) }, T0, other);

        Send(new WorkspaceClosedV1 { ClosedBy = Owner, ClosedAt = T0.AddDays(1) }, T0.AddDays(1));

        Assert.That(Find($"member:{Maria}", other), Is.Not.Null);
        Assert.That(Find(theirs, Platform)!.Status, Is.EqualTo("pending"));
    }

    [Test]
    public void Live_what_is_told_is_searchable_first_and_the_invited_person_hears_it_on_their_own_stream_without_the_email()
    {
        _sut.StartLiveProcessing();
        // Maria has an account already; Luca does not.
        _store.Index(new PlatformDoc { Id = Maria, DocType = DocTypes.Account, TenantId = Maria, Email = "maria@example.com" }, Maria);
        Open();
        _stream.Appended.Clear();
        _store.MadeSearchable.Clear();

        Invite();
        Assert.That(Told().Select(t => t.Account), Is.EquivalentTo(new[] { Workspace, Maria }), "the workspace's members page and Maria's own page re-read");
        Assert.That(_store.MadeSearchable, Has.Count.EqualTo(1), "the one index, searchable once before they are told");
        Assert.That(_stream.Appended.Select(t => t.Envelope.ToJsonString()), Has.None.Contain("maria@"));

        _stream.Appended.Clear();
        Invite("a1b2c3d4-0000-4000-8000-000000000009", "luca@example.com");
        Assert.That(Told().Select(t => t.Account), Is.EqualTo(new[] { Workspace }), "nobody else to tell until Luca has an account");

        _stream.Appended.Clear();
        Send(new InvitationCancelledV1 { InvitationId = Invitation, CancelledBy = Owner, CancelledAt = T0.AddMinutes(6) }, T0.AddMinutes(6));
        Assert.That(Told().Select(t => t.Account), Is.EquivalentTo(new[] { Workspace, Maria }), "the withdrawal reaches them too");
    }

    [Test]
    public void Live_a_close_tells_everyone_once_and_makes_the_index_searchable_once()
    {
        _sut.StartLiveProcessing();
        _store.Index(new PlatformDoc { Id = "luca", DocType = DocTypes.Account, TenantId = "luca", Email = "luca@example.com" }, "luca");
        Open();
        InviteAndJoin();
        Invite("a1b2c3d4-0000-4000-8000-000000000003", "luca@example.com", T0.AddHours(2));
        _stream.Appended.Clear();
        _store.MadeSearchable.Clear();

        Send(new WorkspaceClosedV1 { ClosedBy = Owner, ClosedAt = T0.AddDays(1) }, T0.AddDays(1));

        Assert.That(Told().Select(t => t.Account), Is.EquivalentTo(new[] { Workspace, Owner, Maria, "luca" }), "the owner, the member, and Luca whose invitation closed: once each");
        Assert.That(_store.MadeSearchable, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_close_tried_again_after_an_unanswered_search_still_tells_everyone_it_took_out()
    {
        var (stream, sut) = WithStream();
        sut.StartLiveProcessing();
        _store.Index(new PlatformDoc { Id = "luca", DocType = DocTypes.Account, TenantId = "luca", Email = "luca@example.com" }, "luca");
        var (data, metadata) = Events.Of(new WorkspaceCreatedV1 { Name = "Acme Robotics", OwnerId = Owner, OwnerEmail = "owner@example.com", CreatedAt = T0 }, Workspace, Workspace, T0);
        sut.ProcessEventAppeared(nameof(WorkspaceCreatedV1), data, metadata);
        (data, metadata) = Events.Of(new MemberInvitedV1 { InvitationId = Invitation, Email = "luca@example.com", WorkspaceName = "Acme Robotics", InvitedBy = Owner, Role = "member", InvitedAt = T0, ExpiresAt = T0.AddDays(14) }, Workspace, Workspace, T0);
        sut.ProcessEventAppeared(nameof(MemberInvitedV1), data, metadata);
        stream.Appended.Clear();

        _store.EmailSearchesUnanswered = 1;
        (data, metadata) = Events.Of(new WorkspaceClosedV1 { ClosedBy = Owner, ClosedAt = T0.AddDays(1) }, Workspace, Workspace, T0.AddDays(1));
        Assert.Throws<StoreUnavailableException>(() => sut.ProcessEventAppeared(nameof(WorkspaceClosedV1), data, metadata));
        sut.ProcessEventAppeared(nameof(WorkspaceClosedV1), data, metadata);

        Assert.That(stream.Appended.Select(a => a.TenantId), Is.EquivalentTo(new[] { Workspace, Owner, "luca" }),
            "the fold is tried again as it was first: the owner it took out and Luca whose invitation it closed still hear it");
    }

    [Test]
    public void A_close_tried_again_after_one_of_its_writes_failed_takes_out_and_tells_everyone_its_first_try_found()
    {
        var (stream, sut) = WithStream();
        sut.StartLiveProcessing();
        _store.Index(new PlatformDoc { Id = "luca", DocType = DocTypes.Account, TenantId = "luca", Email = "luca@example.com" }, "luca");
        foreach (var (evt, at) in new (object, DateTime)[]
        {
            (new WorkspaceCreatedV1 { Name = "Acme Robotics", OwnerId = Owner, OwnerEmail = "owner@example.com", CreatedAt = T0 }, T0),
            (new WorkspaceOnboardedV1 { Name = "Acme Robotics", OwnerId = Owner, CreatedAt = T0 }, T0),
            (new MemberInvitedV1 { InvitationId = Invitation, Email = "maria@example.com", WorkspaceName = "Acme Robotics", InvitedBy = Owner, Role = "member", InvitedAt = T0, ExpiresAt = T0.AddDays(14) }, T0),
            (new MemberJoinedV1 { InvitationId = Invitation, MemberId = Maria, Email = "maria@example.com", Role = "member", JoinedAt = T0.AddHours(1) }, T0.AddHours(1)),
            (new MemberInvitedV1 { InvitationId = "a1b2c3d4-0000-4000-8000-000000000003", Email = "luca@example.com", WorkspaceName = "Acme Robotics", InvitedBy = Owner, Role = "member", InvitedAt = T0.AddHours(2), ExpiresAt = T0.AddDays(14) }, T0.AddHours(2)),
        })
        {
            var (d, m) = Events.Of(evt, Workspace, Workspace, at);
            sut.ProcessEventAppeared(evt.GetType().Name, d, m);
        }
        stream.Appended.Clear();

        // The first try takes the owner out (both documents), then Maria's Member, and fails on Maria's Membership.
        var removals = 0;
        _store.OnRemove = (id, _) => { if (++removals == 4) throw new StoreUnavailableException("Delete failed: 503"); };
        var (data, metadata) = Events.Of(new WorkspaceClosedV1 { ClosedBy = Owner, ClosedAt = T0.AddDays(1) }, Workspace, Workspace, T0.AddDays(1));
        Assert.Throws<StoreUnavailableException>(() => sut.ProcessEventAppeared(nameof(WorkspaceClosedV1), data, metadata));
        sut.ProcessEventAppeared(nameof(WorkspaceClosedV1), data, metadata);

        Assert.That((Find($"member:{Owner}", Workspace), Find($"membership:{Workspace}", Owner), Find($"member:{Maria}", Workspace), Find($"membership:{Workspace}", Maria)),
            Is.EqualTo(((PlatformDoc?)null, (PlatformDoc?)null, (PlatformDoc?)null, (PlatformDoc?)null)), "nobody is left in a closed workspace, nor holds it in their list");
        Assert.That(Find("a1b2c3d4-0000-4000-8000-000000000003", Platform)!.Status, Is.EqualTo("closed"));
        Assert.That(stream.Appended.Select(a => a.TenantId), Is.EquivalentTo(new[] { Workspace, Owner, Maria, "luca" }), "everyone it took out, and Luca whose invitation it closed: once each");
        Assert.That(Find(Workspace, Workspace)!.ClosingJson, Does.Not.Contain("@"), "ids only");
    }

    [Test]
    public void A_close_whose_search_is_refused_is_still_projected_and_told_to_all_but_the_invited()
    {
        var (stream, sut) = WithStream();
        sut.StartLiveProcessing();
        _store.Index(new PlatformDoc { Id = "luca", DocType = DocTypes.Account, TenantId = "luca", Email = "luca@example.com" }, "luca");
        var (data, metadata) = Events.Of(new WorkspaceCreatedV1 { Name = "Acme Robotics", OwnerId = Owner, OwnerEmail = "owner@example.com", CreatedAt = T0 }, Workspace, Workspace, T0);
        sut.ProcessEventAppeared(nameof(WorkspaceCreatedV1), data, metadata);
        (data, metadata) = Events.Of(new MemberInvitedV1 { InvitationId = Invitation, Email = "luca@example.com", WorkspaceName = "Acme Robotics", InvitedBy = Owner, Role = "member", InvitedAt = T0, ExpiresAt = T0.AddDays(14) }, Workspace, Workspace, T0);
        sut.ProcessEventAppeared(nameof(MemberInvitedV1), data, metadata);
        stream.Appended.Clear();

        _store.EmailSearchesRefused = true;
        (data, metadata) = Events.Of(new WorkspaceClosedV1 { ClosedBy = Owner, ClosedAt = T0.AddDays(1) }, Workspace, Workspace, T0.AddDays(1));
        sut.ProcessEventAppeared(nameof(WorkspaceClosedV1), data, metadata);

        Assert.That((Find($"member:{Owner}", Workspace), Find(Invitation, Platform)?.Status), Is.EqualTo(((PlatformDoc?)null, (string?)"closed")), "the close is projected whatever the search");
        Assert.That(stream.Appended.Select(a => a.TenantId), Is.EquivalentTo(new[] { Workspace, Owner }), "only who the refused search would have found is not told");
        Assert.That(_log.ToString(), Does.Contain("refused"));
    }

    [Test]
    public void A_live_projection_with_no_change_stream_looks_up_nobody_an_invitation_is_for()
    {
        var sut = new SynchroniserService(_store, Events.Params(_store, "Windlet.Synchroniser.Platform"), _log);
        sut.StartLiveProcessing();
        _store.Index(new PlatformDoc { Id = Maria, DocType = DocTypes.Account, TenantId = Maria, Email = "maria@example.com" }, Maria);
        foreach (var evt in new object[]
        {
            new WorkspaceCreatedV1 { Name = "Acme Robotics", OwnerId = Owner, OwnerEmail = "owner@example.com", CreatedAt = T0 },
            new MemberInvitedV1 { InvitationId = Invitation, Email = "maria@example.com", WorkspaceName = "Acme Robotics", InvitedBy = Owner, Role = "member", InvitedAt = T0, ExpiresAt = T0.AddDays(14) },
        })
        {
            var (d, m) = Events.Of(evt, Workspace, Workspace, T0);
            sut.ProcessEventAppeared(evt.GetType().Name, d, m);
        }

        Assert.That(Find(Invitation, Platform), Is.Not.Null, "the invitation is projected");
        Assert.That(_store.EmailSearches, Is.Zero, "nobody would hear who it is for");
    }

    [Test]
    public async Task A_catch_up_makes_nothing_searchable_and_finds_no_account_by_email_for_what_the_stream_told()
    {
        _stream.Checkpoint = new KurrentDB.Client.Position(13, 13);
        _store.Index(new PlatformDoc { Id = Maria, DocType = DocTypes.Account, TenantId = Maria, Email = "maria@example.com" }, Maria);

        await At(_sut, new WorkspaceCreatedV1 { Name = "Acme Robotics", OwnerId = Owner, OwnerEmail = "owner@example.com", CreatedAt = T0 }, T0, 10);
        await At(_sut, new WorkspaceOnboardedV1 { Name = "Acme Robotics", OwnerId = Owner, CreatedAt = T0 }, T0, 11);
        await At(_sut, new MemberInvitedV1 { InvitationId = Invitation, Email = "maria@example.com", WorkspaceName = "Acme Robotics", InvitedBy = Owner, Role = "member", InvitedAt = T0.AddMinutes(5), ExpiresAt = T0.AddDays(14) }, T0.AddMinutes(5), 12);
        await At(_sut, new MemberJoinedV1 { InvitationId = Invitation, MemberId = Maria, Email = "maria@example.com", Role = "member", JoinedAt = T0.AddHours(1) }, T0.AddHours(1), 13);

        Assert.That(_store.MadeSearchable, Is.Empty);
        Assert.That(_store.EmailSearches, Is.Zero);
    }

    private (FakeChangeStream Stream, SynchroniserService Sut) WithStream()
    {
        var stream = new FakeChangeStream();
        return (stream, new SynchroniserService(_store, Events.Params(_store, "Windlet.Synchroniser.Platform"), _log, stream));
    }

    private static Task At(SynchroniserService sut, object evt, DateTime at, ulong position, string tenant = Workspace)
    {
        var (data, metadata) = Events.Of(evt, tenant, tenant, at);
        return sut.FoldAsync(evt.GetType().Name, at, data.GetRawText(), metadata.GetRawText(), default, new KurrentDB.Client.Position(position, position));
    }

    private static List<(string Account, string Type, string? Workspace, string? Event)> Streamed(FakeChangeStream stream) =>
        stream.Appended.Select(a => (a.TenantId, a.Envelope["type"]!.GetValue<string>(), a.Envelope["data"]!["workspace"]?.GetValue<string>(), a.Envelope["data"]!["event"]?.GetValue<string>())).ToList();

    [Test]
    public async Task Every_change_to_a_workspace_is_told_on_the_streams_of_whom_it_concerns_as_WorkspaceChanged_in_one_append()
    {
        var (stream, sut) = WithStream();
        sut.StartLiveProcessing();
        _store.Index(new PlatformDoc { Id = Maria, DocType = DocTypes.Account, TenantId = Maria, Email = "maria@example.com" }, Maria);

        await At(sut, new WorkspaceCreatedV1 { Name = "Acme Robotics", OwnerId = Owner, OwnerEmail = "owner@example.com", CreatedAt = T0 }, T0, 10);
        await At(sut, new WorkspaceOnboardedV1 { Name = "Acme Robotics", OwnerId = Owner, CreatedAt = T0 }, T0, 11);
        await At(sut, new MemberInvitedV1 { InvitationId = Invitation, Email = "maria@example.com", WorkspaceName = "Acme Robotics", InvitedBy = Owner, InvitedByEmail = "owner@example.com", Role = "member", InvitedAt = T0.AddMinutes(5), ExpiresAt = T0.AddDays(14) }, T0.AddMinutes(5), 12);
        await At(sut, new MemberJoinedV1 { InvitationId = Invitation, MemberId = Maria, Email = "maria@example.com", Role = "member", JoinedAt = T0.AddHours(1) }, T0.AddHours(1), 13);
        await At(sut, new WorkspaceHandedOverV1 { FromOwnerId = Owner, ToOwnerId = Maria, HandedOverAt = T0.AddHours(2) }, T0.AddHours(2), 14);
        await At(sut, new MemberLeftV1 { MemberId = Owner, LeftAt = T0.AddHours(3) }, T0.AddHours(3), 15);

        Assert.That(Streamed(stream), Is.EqualTo(new (string, string, string?, string?)[]
        {
            (Workspace, "AccountChanged", null, "WorkspaceOnboarded"), (Workspace, "WorkspaceChanged", Workspace, "WorkspaceOnboarded"), (Owner, "WorkspaceChanged", Workspace, "WorkspaceOnboarded"),
            (Workspace, "WorkspaceChanged", Workspace, "MemberInvited"), (Maria, "WorkspaceChanged", Workspace, "MemberInvited"),
            (Workspace, "WorkspaceChanged", Workspace, "MemberJoined"), (Maria, "WorkspaceChanged", Workspace, "MemberJoined"),
            (Workspace, "AccountChanged", null, "WorkspaceHandedOver"), (Workspace, "WorkspaceChanged", Workspace, "WorkspaceHandedOver"), (Owner, "WorkspaceChanged", Workspace, "WorkspaceHandedOver"), (Maria, "WorkspaceChanged", Workspace, "WorkspaceHandedOver"),
            (Workspace, "WorkspaceChanged", Workspace, "MemberLeft"), (Owner, "WorkspaceChanged", Workspace, "MemberLeft"),
        }), "the workspace, each person it concerns, and the account an invitation is for: each once, the account's own change first (Windlet.Ui#136)");
        Assert.That(stream.Positions, Has.Count.EqualTo(5), "one append per event the workspace was told of; its creation tells nothing until it opens");
        var told = stream.Appended.Where(a => a.Envelope["type"]!.GetValue<string>() == "WorkspaceChanged").ToList();
        Assert.That(told.All(a => a.Envelope["correlationid"]!.GetValue<string>() == Workspace && a.Envelope["data"]!.AsObject().Count == 2 && a.Envelope["windletnode"] is null), Is.True);
        Assert.That(string.Join("", told.Select(a => a.Envelope.ToJsonString())), Does.Not.Contain("@example.com").And.Not.Contain("Acme"), "never an email or a name");
    }

    [Test]
    public async Task A_replay_tells_the_invited_account_of_what_the_stream_has_not_told_and_looks_up_nobody_for_what_it_has()
    {
        var (stream, sut) = WithStream();
        stream.Checkpoint = new KurrentDB.Client.Position(12, 12);
        _store.Index(new PlatformDoc { Id = Maria, DocType = DocTypes.Account, TenantId = Maria, Email = "maria@example.com" }, Maria);

        await At(sut, new WorkspaceCreatedV1 { Name = "Acme Robotics", OwnerId = Owner, OwnerEmail = "owner@example.com", CreatedAt = T0 }, T0, 10);
        await At(sut, new WorkspaceOnboardedV1 { Name = "Acme Robotics", OwnerId = Owner, CreatedAt = T0 }, T0, 11);
        await At(sut, new MemberInvitedV1 { InvitationId = Invitation, Email = "maria@example.com", WorkspaceName = "Acme Robotics", InvitedBy = Owner, InvitedByEmail = "owner@example.com", Role = "member", InvitedAt = T0.AddMinutes(5), ExpiresAt = T0.AddDays(14) }, T0.AddMinutes(5), 12);
        Assert.That(_store.EmailSearches, Is.Zero, "told already: nobody to look up");

        await At(sut, new InvitationCancelledV1 { InvitationId = Invitation, CancelledBy = Owner, CancelledAt = T0.AddMinutes(6) }, T0.AddMinutes(6), 13);
        Assert.That(_store.EmailSearches, Is.EqualTo(1));
        Assert.That(Streamed(stream).Where(s => s.Event == "InvitationCancelled").Select(s => s.Account), Is.EqualTo(new[] { Workspace, Maria }),
            "a fact recorded while the projector was down reaches the invited account's stream, as it would have live");
    }

    [Test]
    public void A_fact_about_an_invitation_never_made_is_a_gap_logged_and_no_document()
    {
        Open();
        Send(new InvitationDeclinedV1 { InvitationId = Invitation, DeclinedAt = T0.AddMinutes(30) }, T0.AddMinutes(30));

        Assert.That(Find(Invitation, Platform), Is.Null);
        Assert.That(_log.Errors.Count(e => e.Contains("never declared")), Is.EqualTo(1));
    }

    [Test]
    public void A_fact_with_no_tenant_is_logged_and_folds_nothing()
    {
        var (data, metadata) = Events.Of(new MemberLeftV1 { MemberId = Maria, LeftAt = T0 }, Workspace, null, T0);
        _sut.ProcessEventAppeared(nameof(MemberLeftV1), data, metadata);

        Assert.That(_log.Errors.Count(e => e.Contains("no tenant-id")), Is.EqualTo(1));
        Assert.That(_stream.Appended, Is.Empty);
    }
}
