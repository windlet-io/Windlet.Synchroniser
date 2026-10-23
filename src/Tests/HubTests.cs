using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using Synchroniser.Hubs;

namespace Tests;

/// <summary>
/// The live channel opens only the account a session belongs to (2026-09-25). Until then any caller could join any tenant's
/// group, and every share link carries its owner's tenant id.
/// </summary>
public class HubTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Other = "6f2a1c4e-1111-4bbb-9ccc-000000000002";

    private static ClaimsPrincipal Session(string subject) => new(new ClaimsIdentity([new Claim("sub", subject)], "Bearer"));

    [Test]
    public void A_session_opens_its_own_accounts_group_and_no_other()
    {
        Assert.That(SynionHub.OwnGroup(Session(Tenant), Tenant), Is.EqualTo(Tenant));
        Assert.That(SynionHub.OwnGroup(Session(Tenant.ToUpperInvariant()), $" {Tenant} "), Is.EqualTo(Tenant), "the group is the lowercase id, whatever the case");
        Assert.That(SynionHub.OwnGroup(Session(Tenant), Other), Is.Null, "another account's group, even when signed in");
    }

    [Test]
    public void Without_a_session_no_group_opens_whatever_is_asked()
    {
        Assert.That(SynionHub.OwnGroup(null, Tenant), Is.Null);
        Assert.That(SynionHub.OwnGroup(new ClaimsPrincipal(new ClaimsIdentity()), Tenant), Is.Null, "a connection nobody authenticated");
        Assert.That(SynionHub.OwnGroup(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Tenant)])), Tenant), Is.Null,
            "a subject claim with no authenticated identity behind it is not a session");
        Assert.That(SynionHub.OwnGroup(Session(Tenant), " "), Is.Null);
    }

    /// <summary>The site is served on sudio.io beside synion.io (Synion.Docs#107): a page on either host opens the hub. The code's
    /// default and the shipped settings both name them, as Program splits them into the CORS policy.</summary>
    [Test]
    public void The_hub_admits_the_sites_pages_on_both_hosts()
    {
        static string[] Origins(Contracts.Settings s) => s.AllowedOrigins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var shipped = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json", optional: false).Build().Get<Contracts.Settings>()!;

        Assert.That(Origins(new Contracts.Settings()), Is.EquivalentTo(new[] { "https://synion.io", "https://sudio.io", "https://www.sudio.io", "http://localhost:5173" }));
        Assert.That(Origins(shipped), Is.EquivalentTo(new[] { "https://synion.io", "https://www.synion.io", "https://sudio.io", "https://www.sudio.io" }));
    }

    /// <summary>The Hanko project's App URL moves from synion.io to sudio.io (Synion.Docs#110), and the audience its sessions carry may
    /// move with it: HankoAudience lists every audience, comma-separated, so no page loses its live updates during the move.</summary>
    [Test]
    public async Task A_session_carrying_any_audience_the_setting_lists_opens_the_hub_and_no_other_audience_does()
    {
        var key = new RsaSecurityKey(RSA.Create(2048)) { KeyId = "hanko-test" };
        async Task<bool> Opens(string setting, string audience)
        {
            var parameters = HankoSession.ValidationParameters(new Contracts.Settings { HankoIssuer = "https://hanko.test", HankoAudience = setting });
            parameters.IssuerSigningKey = key;   // the handshake resolves it from HankoKeys
            var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = "https://hanko.test",
                Audience = audience,
                Subject = new ClaimsIdentity([new Claim("sub", Tenant)]),
                Expires = DateTime.UtcNow.AddMinutes(10),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
            });
            return (await new JsonWebTokenHandler().ValidateTokenAsync(token, parameters)).IsValid;
        }

        Assert.That(await Opens("synion.io,sudio.io", "sudio.io"), Is.True, "the second audience of the list");
        Assert.That(await Opens("synion.io,sudio.io", "synion.io"), Is.True, "and the first");
        Assert.That(await Opens("synion.io,sudio.io", "someone-else.io"), Is.False, "an audience the list does not hold");
        Assert.That(await Opens("synion.io,sudio.io", "synion.io,sudio.io"), Is.False, "the setting's text is no audience of its own");
        Assert.That(await Opens("localhost", "localhost"), Is.True, "one audience alone works as it always did");
        Assert.That(await Opens("localhost", "sudio.io"), Is.False);
    }

    [Test]
    public async Task Joining_adds_the_connection_to_its_own_group_only()
    {
        var groups = new RecordingGroups();
        var hub = new SynionHub(NullLogger<SynionHub>.Instance, new Members(), new HubConnections(), new PresenceLeases()) { Context = new Connection(Session(Tenant)), Groups = groups };

        await hub.JoinTenantGroup(Other);
        await hub.JoinTenantGroup(Tenant);

        Assert.That(groups.Added, Is.EqualTo(new[] { Tenant }));
    }

    [Test]
    public async Task A_member_of_a_shared_workspace_joins_its_group_and_a_stranger_or_a_removed_member_does_not()
    {
        const string workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
        var members = new Members { (Tenant, workspace) };
        var groups = new RecordingGroups();
        var hub = new SynionHub(NullLogger<SynionHub>.Instance, members, new HubConnections(), new PresenceLeases()) { Context = new Connection(Session(Tenant)), Groups = groups };
        await hub.JoinTenantGroup(workspace.ToUpperInvariant());

        var stranger = new SynionHub(NullLogger<SynionHub>.Instance, members, new HubConnections(), new PresenceLeases()) { Context = new Connection(Session(Other)), Groups = groups };
        await stranger.JoinTenantGroup(workspace);

        members.Clear();
        await hub.JoinTenantGroup(workspace);

        Assert.That(groups.Added, Is.EqualTo(new[] { workspace }), "the member once, lowercased; neither the stranger nor the member once removed");
        Assert.That(await SynionHub.WorkspaceGroupAsync(null, workspace, new Members { (Tenant, workspace) }), Is.Null, "no session, no group");
        Assert.That(await SynionHub.WorkspaceGroupAsync(Session(Tenant), "../" + workspace, new Members { (Tenant, "../" + workspace) }), Is.Null, "an id is letters, digits and dashes");
    }

    [Test]
    public async Task An_agent_is_its_account_on_the_hub_by_its_key_in_the_header_and_never_by_the_query_string()
    {
        var keys = new Keys();
        async Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> Authenticate(Action<Microsoft.AspNetCore.Http.HttpContext> request)
        {
            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            request(http);
            var handler = new AgentKeyHandler(new Options(), NullLoggerFactory.Instance, System.Text.Encodings.Web.UrlEncoder.Default, keys);
            await handler.InitializeAsync(new Microsoft.AspNetCore.Authentication.AuthenticationScheme(AgentKeyHandler.SchemeName, null, typeof(AgentKeyHandler)), http);
            return await handler.AuthenticateAsync();
        }

        keys[(Tenant, "2c26b46b68ffc68ff99b453c1d30413413422d706483bfa0f98a5e886266e7ae")] = true;   // the SHA-256 of "foo"
        var ok = await Authenticate(h => { h.Request.Headers["X-Api-Key"] = "foo"; h.Request.Headers["X-Tenant-Id"] = Tenant.ToUpperInvariant(); });
        Assert.That(ok.Succeeded && ok.Principal!.FindFirst("sub")?.Value == Tenant, Is.True, "the key's account, as a session's subject");
        Assert.That(SynionHub.OwnGroup(ok.Principal, Tenant), Is.EqualTo(Tenant), "and its own group opens to it");

        var unnamed = await Authenticate(h => h.Request.Headers["X-Api-Key"] = "foo");
        Assert.That(unnamed.Failure?.Message, Does.Contain("X-Tenant-Id"), "one read by id, never a search for whoever holds the key");
        var other = await Authenticate(h => { h.Request.Headers["X-Api-Key"] = "foo"; h.Request.Headers["X-Tenant-Id"] = Other; });
        Assert.That(other.Failure, Is.Not.Null, "the key opens its own account only");
        var unknown = await Authenticate(h => { h.Request.Headers["X-Api-Key"] = "bar"; h.Request.Headers["X-Tenant-Id"] = Tenant; });
        Assert.That(unknown.Failure, Is.Not.Null);
        var queried = await Authenticate(h => h.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString($"?X-Api-Key=foo&X-Tenant-Id={Tenant}"));
        Assert.That(queried.None, Is.True, "a key on the query string would sit in every access log: it is never read from there");
    }

    [Test]
    public void A_key_opens_a_person_s_open_account_and_never_a_closed_one_or_a_workspace()
    {
        var hash = new string('a', 64);
        Synchroniser.Platform.Model.PlatformDoc Profile(string? kind = null, DateTime? closed = null, string? key = null) =>
            new() { Id = Tenant, DocType = "UserProfile", TenantId = Tenant, Hash = key ?? hash, Kind = kind, ClosedAt = closed };
        Assert.That(ElasticAgentKeys.Opens(Profile(), hash), Is.True);
        Assert.That(ElasticAgentKeys.Opens(Profile(kind: "workspace"), hash), Is.False, "a workspace takes no key: its members' agents use their own");
        Assert.That(ElasticAgentKeys.Opens(Profile(closed: DateTime.UtcNow), hash), Is.False);
        Assert.That(ElasticAgentKeys.Opens(Profile(key: new string('b', 64)), hash), Is.False, "a key replaced opens nothing");
        Assert.That(ElasticAgentKeys.Opens(null, hash), Is.False);
    }

    [Test]
    public void A_revoked_key_ends_the_connections_it_opened_and_no_session_of_the_same_person()
    {
        var connections = new HubConnections();
        var agent = new Connection(Session(Tenant), "agent-1");
        var session = new Connection(Session(Tenant), "session-1");
        connections.Opened(agent, Tenant, agent: true);
        connections.Opened(session, Tenant, agent: false);

        Assert.That(connections.EndAgents(Tenant.ToUpperInvariant()), Is.EqualTo(1));
        Assert.That((agent.Aborted, session.Aborted), Is.EqualTo((true, false)));
        Assert.That(connections.Of(Tenant), Is.EqualTo(new[] { "session-1" }), "the person's own page stays open");
    }

    private sealed class Keys : Dictionary<(string Account, string Hash), bool>, IAgentKeys
    {
        public Task<bool> OpensAsync(string accountId, string apiKeyHash) => Task.FromResult(ContainsKey((accountId, apiKeyHash)));
    }

    private sealed class Options : Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>
    {
        public Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions CurrentValue { get; } = new();
        public Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, string?> listener) => null;
    }

    /// <summary>Who is in which workspace, as the projector's Member documents would say.</summary>
    private sealed class Members : HashSet<(string Person, string Workspace)>, IWorkspaceMembers
    {
        public Task<bool> IsMemberAsync(string personId, string workspaceId) => Task.FromResult(Contains((personId, workspaceId)));
    }

    private sealed class RecordingGroups : IGroupManager
    {
        public List<string> Added { get; } = [];

        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Added.Add(groupName);
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Connection(ClaimsPrincipal user, string id = "connection-1") : HubCallerContext
    {
        public bool Aborted { get; private set; }
        public override string ConnectionId => id;
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() => Aborted = true;
    }
}
