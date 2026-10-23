using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Synchroniser.Hubs;

namespace Tests;

/// <summary>Who is on which view (Synion.Docs#99): leases held by the hub, renewed by a heartbeat or an agent's call, told when they move.</summary>
public class PresenceTests
{
    private const string Ana = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Ben = "6f2a1c4e-2222-4bbb-9ccc-000000000002";
    private const string Workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string Production = "b0000000-0000-4000-8000-000000000001";
    private static readonly DateTime T0 = new(2026, 10, 14, 9, 0, 0, DateTimeKind.Utc);

    [Test]
    public void A_lease_starts_is_renewed_by_its_heartbeat_moves_when_its_holder_does_and_lapses_unrenewed()
    {
        var now = T0;
        var leases = new PresenceLeases(() => now);

        Assert.That(leases.Show("c1", Ana, PresenceLeases.Page, Workspace, null, Production, "renders").Changed, Is.True, "arrived");
        now = now.AddSeconds(20);
        Assert.That(leases.Show("c1", Ana, PresenceLeases.Page, Workspace, null, Production, "renders").Changed, Is.False, "a heartbeat on the same view only renews");
        Assert.That(leases.Of(Workspace).Single().Since, Is.EqualTo(T0), "here since the arrival");
        var (moved, before) = leases.Show("c1", Ana, PresenceLeases.Page, Workspace, null, Production, "history");
        Assert.That((moved, before?.Tab), Is.EqualTo((true, (string?)"renders")), "moved: the view it left re-reads too");

        leases.Show($"agent:{Ben}:{Workspace}", Ben, PresenceLeases.Agent, Workspace, null, Production, null);
        now = now.AddSeconds(70);
        Assert.That(leases.Of(Workspace), Has.Count.EqualTo(2), "a beat a minute late (a hidden tab) keeps the page here");
        now = now.AddSeconds(51);
        Assert.That(leases.Of(Workspace).Select(l => l.Person), Is.EqualTo(new[] { Ana }), "an agent is gone two minutes after its last call");
        Assert.That(leases.Expire().Select(l => l.Person), Is.EqualTo(new[] { Ben }));
        now = now.AddSeconds(60);
        Assert.That(leases.Expire().Select(l => l.Person), Is.EqualTo(new[] { Ana }), "a page three minutes after its last beat");
        Assert.That(leases.Of(Workspace), Is.Empty);
    }

    [Test]
    public void Ids_and_tabs_are_taken_only_in_the_shape_the_read_models_key_them()
    {
        Assert.That(PresenceLeases.Id(" B0000000-0000-4000-8000-000000000001 "), Is.EqualTo(Production));
        Assert.That(new[] { null, "", "a b", "x/y", new string('a', 65) }.Select(PresenceLeases.Id), Is.All.Null);
        Assert.That((PresenceLeases.Tab("Renders"), PresenceLeases.Tab("<script>")), Is.EqualTo(("renders", (string?)null)));
    }

    [Test]
    public async Task A_page_shows_a_view_only_on_an_account_it_may_join_and_its_people_are_told()
    {
        var leases = new PresenceLeases();
        var told = new Told();
        var ana = new SynionHub(NullLogger<SynionHub>.Instance, new NoMembers(), new HubConnections(), leases) { Context = new Connection(Session(Ana), "c-ana"), Clients = told };

        await ana.ShowView(Workspace, null, Production, "renders");
        Assert.That(leases.Of(Workspace), Is.Empty, "not hers: she is not a member of it");
        Assert.That(told.Seen, Is.Empty);

        await ana.ShowView(Ana, null, Production, "renders");
        Assert.That(leases.Of(Ana).Single().Person, Is.EqualTo(Ana));
        Assert.That(told.Seen, Is.EqualTo(new[] { Ana }), "her own account's people are told");

        await ana.HideView();
        Assert.That(leases.Of(Ana), Is.Empty);
        Assert.That(told.Seen, Is.EqualTo(new[] { Ana, Ana }), "and told she left");
    }

    [Test]
    public async Task A_move_within_the_account_tells_the_view_it_left_and_a_tab_alone_does_not()
    {
        var leases = new PresenceLeases();
        var told = new Told();
        var ana = new SynionHub(NullLogger<SynionHub>.Instance, new NoMembers(), new HubConnections(), leases) { Context = new Connection(Session(Ana), "c-ana"), Clients = told };
        const string other = "b0000000-0000-4000-8000-000000000002";

        await ana.ShowView(Ana, null, Production, "renders");
        await ana.ShowView(Ana, null, Production, "history");
        Assert.That(told.Views, Is.EqualTo(new[] { Production, Production }), "a new tab is told once, on the same view");

        await ana.ShowView(Ana, null, other, null);
        Assert.That(told.Views.Skip(2), Is.EqualTo(new[] { Production, other }), "the production she left re-reads, then the one she is on");
    }

    [Test]
    public async Task A_view_a_caller_names_badly_is_refused_by_its_field_never_taken_as_the_whole_account()
    {
        var leases = new PresenceLeases();
        var ana = new SynionHub(NullLogger<SynionHub>.Instance, new NoMembers(), new HubConnections(), leases) { Context = new Connection(Session(Ana), "c-ana"), Clients = new Told() };

        Assert.That(async () => await ana.ShowView(Ana, "a/b", null, null), Throws.TypeOf<HubException>().With.Message.Contains("projectId").And.Message.Contains("letters, digits and '-'"));
        Assert.That(async () => await ana.ShowView(Ana, null, "not an id", null), Throws.TypeOf<HubException>().With.Message.Contains("productionId"));
        Assert.That(async () => await ana.ShowView(Ana, null, Production, "<script>"), Throws.TypeOf<HubException>().With.Message.Contains("tab"));
        Assert.That(leases.Of(Ana), Is.Empty, "nothing shown for any of them");
        Assert.That(PresenceLeases.View(" ", null, ""), Is.EqualTo(((string?)null, (string?)null, (string?)null, (string?)null)), "nothing sent is the account's own pages");
    }

    [Test]
    public void A_call_that_names_no_place_keeps_an_agent_where_it_was_and_only_renews()
    {
        var now = T0;
        var leases = new PresenceLeases(() => now);
        var key = $"agent:{Ben}:{Workspace}";

        Assert.That(leases.Renew(key, Ben, PresenceLeases.Agent, Workspace).Changed, Is.True, "a first call puts the agent on the account");
        leases.Show(key, Ben, PresenceLeases.Agent, Workspace, null, Production, null);
        now = now.AddSeconds(90);
        Assert.That(leases.Renew(key, Ben, PresenceLeases.Agent, Workspace).Changed, Is.False, "listing projects tells nobody");
        now = now.AddSeconds(90);
        Assert.That(leases.Of(Workspace).Single().ProductionId, Is.EqualTo(Production), "still on the production, renewed by the placeless call");
        now = now.AddMinutes(3);
        Assert.That(leases.Renew(key, Ben, PresenceLeases.Agent, Workspace).Changed, Is.True, "after its lease ended it arrives again");
        Assert.That(leases.Of(Workspace).Single().ProductionId, Is.Null);
    }

    [Test]
    public void A_person_out_of_an_account_leaves_its_views_at_once_and_an_ended_key_ends_its_agents_places()
    {
        var leases = new PresenceLeases();
        leases.Show("c-ben", Ben, PresenceLeases.Page, Workspace, null, Production, null);
        leases.Show($"agent:{Ben}:{Workspace}", Ben, PresenceLeases.Agent, Workspace, null, Production, null);
        leases.Show($"agent:{Ben}:{Ben}", Ben, PresenceLeases.Agent, Ben, null, null, null);
        leases.Show("c-ana", Ana, PresenceLeases.Page, Workspace, null, Production, null);

        Assert.That(leases.HideAll(Ben.ToUpperInvariant(), Workspace).Select(l => l.Key), Is.EquivalentTo(new[] { "c-ben", $"agent:{Ben}:{Workspace}" }));
        Assert.That(leases.Of(Workspace).Select(l => l.Person), Is.EqualTo(new[] { Ana }), "Ana stays");
        Assert.That(leases.Of(Ben), Has.Count.EqualTo(1), "his own account is not the one he left");

        leases.Show("c-ben-own", Ben, PresenceLeases.Page, Ben, null, null, null);
        Assert.That(leases.HideAgents(Ben).Select(l => l.Key), Is.EqualTo(new[] { $"agent:{Ben}:{Ben}" }));
        Assert.That(leases.Of(Ben).Select(l => l.Key), Is.EqualTo(new[] { "c-ben-own" }), "his page is his session's, not the key's");
    }

    [Test]
    public void Leases_that_end_together_are_told_once_per_view()
    {
        var leases = new[]
        {
            new PresenceLease("c1", Ana, PresenceLeases.Page, Workspace, null, Production, "renders", T0, T0),
            new PresenceLease("c2", Ana, PresenceLeases.Page, Workspace, null, Production, "history", T0, T0),
            new PresenceLease($"agent:{Ana}:{Workspace}", Ana, PresenceLeases.Agent, Workspace, null, Production, null, T0, T0),
            new PresenceLease("c3", Ben, PresenceLeases.Page, Workspace, null, null, null, T0, T0)
        };
        Assert.That(PresenceLeases.Views(leases).Select(l => l.ProductionId), Is.EqualTo(new[] { Production, null }));
    }

    private static ClaimsPrincipal Session(string subject) => new(new ClaimsIdentity([new Claim("sub", subject)], "Bearer"));

    private sealed class NoMembers : IWorkspaceMembers
    {
        public Task<bool> IsMemberAsync(string personId, string workspaceId) => Task.FromResult(false);
    }

    private sealed class Told : IHubCallerClients
    {
        public List<string> Seen { get; } = [];
        /// <summary>The production (or project) each PresenceChanged named.</summary>
        public List<string?> Views { get; } = [];
        public IClientProxy Group(string groupName) { Seen.Add(groupName); return new Proxy(this); }
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy Caller => throw new NotSupportedException();
        public IClientProxy Others => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Client(string connectionId) => throw new NotSupportedException();
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy OthersInGroup(string groupName) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
    }

    private sealed class Proxy(Told told) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            var json = System.Text.Json.JsonSerializer.SerializeToElement(args[0]);
            told.Views.Add(json.GetProperty("productionId").GetString() ?? json.GetProperty("projectId").GetString());
            return Task.CompletedTask;
        }
    }

    private sealed class Connection(ClaimsPrincipal user, string id) : HubCallerContext
    {
        public override string ConnectionId => id;
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }
}
