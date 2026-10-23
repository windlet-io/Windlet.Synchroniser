using System.Text.Json;
using Contracts.Events.Accounting;
using Contracts.Events.Composing;
using Contracts.Events.Storyboarding;
using Core;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Synchroniser.Platform;
using Synchroniser.Platform.Model;
using Tests.Fakes;

namespace Tests;

/// <summary>Who did what (Synion.Docs#98): one Change per command a person sent, in the account's partition, told live.</summary>
public class HistoryProjectionTests
{
    private const string Tenant = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string Ana = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Ben = "6f2a1c4e-2222-4bbb-9ccc-000000000002";
    private const string Project = "a0000000-0000-4000-8000-000000000001";
    private const string Production = "b0000000-0000-4000-8000-000000000001";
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

    private void Send(object evt, DateTime at, string correlation, string request, string? sender = Ana, string kind = "page", string? command = null)
    {
        var data = JsonDocument.Parse(JsonSerializer.Serialize(evt)).RootElement;
        var meta = new Dictionary<string, string> { ["$correlationId"] = correlation, ["$applies"] = at.ToString("O"), ["source"] = "test", ["tenant-id"] = Tenant, ["cloudrequest-id"] = request };
        if (sender is not null) { meta["sender-id"] = sender; meta["sender-kind"] = kind; }
        if (command is not null) meta["command-type"] = command;
        _sut.ProcessEventAppeared(evt.GetType().Name, data, JsonDocument.Parse(JsonSerializer.Serialize(meta)).RootElement);
    }

    private List<PlatformDoc> Changes() => _store.GetByTenant(DocTypes.Change, Tenant).OrderBy(c => c.Applies).ToList();

    [Test]
    public void Each_command_a_person_sent_is_one_change_naming_who_how_what_and_where()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Launch", StartedAt = T0 }, T0, Project, "req-1", Ana, "page", "StartProject");
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Tour", StartedAt = T0.AddMinutes(1) }, T0.AddMinutes(1), Production, "req-2", Ben, "agent", "StartProduction");
        Send(new ProductionRenamedV1 { Name = "Tour, take 2", RenamedAt = T0.AddMinutes(2) }, T0.AddMinutes(2), Production, "req-3", Ana, "page", "RenameProduction");
        Send(new ProductionRenamedV1 { Name = "Tour, take 3", RenamedAt = T0.AddMinutes(3) }, T0.AddMinutes(3), Production, "req-3", Ana, "page", "RenameProduction");

        var changes = Changes();
        Assert.That(changes.Select(c => (c.SenderId, c.SenderKind, c.CommandType, c.ProjectId, c.ProductionId)), Is.EqualTo(new[]
        {
            (Ana, "page", "StartProject", Project, (string?)null),
            (Ben, "agent", "StartProduction", Project, Production),
            (Ana, "page", "RenameProduction", Project, Production)
        }), "one per command: a second event of the same request is a step of it; the production names its project");
        Assert.That(changes[2].Applies.ToUniversalTime(), Is.EqualTo(T0.AddMinutes(2)), "the change is the command's moment, not its last step's");
        Assert.That(JsonSerializer.Serialize(changes), Does.Not.Contain("@"), "never an email or a name");
    }

    [Test]
    public void A_command_no_person_sent_and_a_step_a_machine_takes_for_one_are_no_changes()
    {
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Launch", StartedAt = T0 }, T0, Project, "req-1", sender: null);
        Send(new ProductionRenamedV1 { Name = "By the webhook", RenamedAt = T0 }, T0, Production, "req-2", "render-webhook", "system", "RenameProduction");
        Send(new ProductionRenamedV1 { Name = "By a check", RenamedAt = T0 }, T0, Production, "req-3", Ana, "page", "CheckStoryboardDesign");
        Assert.That(Changes(), Is.Empty);
    }

    [Test]
    public void Live_a_change_is_searchable_before_the_account_is_told()
    {
        _sut.StartLiveProcessing();
        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Launch", StartedAt = T0 }, T0, Project, "req-1", Ana, "agent", "StartProject");

        Assert.That(_store.MadeSearchable, Does.Contain(Tenant));
        var told = _hub.TenantMessages.Where(m => m.Message is ChangeRecorded).Select(m => (m.TenantId, ((ChangeRecorded)m.Message).ProjectId)).ToList();
        Assert.That(told, Is.EqualTo(new[] { (Tenant, (string?)Project) }));
    }

    [Test]
    public void A_flow_s_documents_keep_who_started_it_for_the_process_manager_that_adopts_it_after_a_restart()
    {
        Send(new MemberInvitedV1 { InvitationId = "a1b2c3d4-0000-4000-8000-000000000009", Email = "maria@example.com", WorkspaceName = "W", InvitedBy = Ana, InvitedAt = T0, ExpiresAt = T0.AddDays(14) },
            T0, Tenant, "req-9", Ana, "agent", "InviteMember");
        var invitation = _store.GetByTenant(DocTypes.Invitation, "platform-001").Single();
        Assert.That((invitation.SenderId, invitation.SenderKind), Is.EqualTo((Ana, "agent")));

        Send(new StoryboardDesignToBeSupervisedStartedV1 { ProjectId = Project, ProductionId = Production, Title = "Board", Provider = "openai", StartedAt = T0 },
            T0, "c0000000-0000-4000-8000-000000000001", "req-10", Ben, "page", "DesignStoryboard");
        var board = _store.GetByTenant(DocTypes.Asset, Tenant).Single(a => a.Kind == "storyboard");
        Assert.That((board.SenderId, board.SenderKind), Is.EqualTo((Ben, "page")));
    }

    [Test]
    public void An_abandon_the_studio_sends_for_a_person_is_not_their_change_and_a_reused_request_id_hides_no_command()
    {
        Send(new ProductionRenamedV1 { Name = "Given up", RenamedAt = T0 }, T0, Production, "req-1", Ana, "page", "AbandonStoryboardDesign");
        Assert.That(Changes(), Is.Empty, "the deadline gave it up, not the person");

        Send(new ProjectStartedV1 { TenantId = Tenant, Name = "One", StartedAt = T0 }, T0, Project, "1", Ana, "agent", "StartProject");
        Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Two", StartedAt = T0.AddMinutes(1) }, T0.AddMinutes(1), Production, "1", Ana, "agent", "StartProduction");
        Assert.That(Changes().Select(c => c.CommandType), Is.EqualTo(new[] { "StartProject", "StartProduction" }), "a client that reuses its ids still has both");
    }
}
