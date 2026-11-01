using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Hubs;
using Windlet.Synchroniser.Platform.Model;
using Windlet.Synchroniser.Services;

namespace Windlet.Synchroniser.Tests;

/// <summary>
/// The UI's live channel (/synchub) opens only the groups of the accounts a session's person may see: their own, and a
/// workspace they are a member of. Anyone else joins nothing, whatever id they send.
/// </summary>
public class HubTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Other = "6f2a1c4e-1111-4bbb-9ccc-000000000002";
    private const string Workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";

    private static ClaimsPrincipal Session(string subject) => new(new ClaimsIdentity([new Claim("sub", subject)], "Bearer"));

    [Test]
    public void A_session_opens_its_own_accounts_group_and_no_other()
    {
        Assert.That(WindletHub.OwnGroup(Session(Tenant), Tenant), Is.EqualTo(Tenant));
        Assert.That(WindletHub.OwnGroup(Session(Tenant.ToUpperInvariant()), $" {Tenant} "), Is.EqualTo(Tenant), "the group is the lowercase id, whatever the case");
        Assert.That(WindletHub.OwnGroup(Session(Tenant), Other), Is.Null, "another account's group, even when signed in");
    }

    [Test]
    public void Without_a_session_no_group_opens_whatever_is_asked()
    {
        Assert.That(WindletHub.OwnGroup(null, Tenant), Is.Null);
        Assert.That(WindletHub.OwnGroup(new ClaimsPrincipal(new ClaimsIdentity()), Tenant), Is.Null, "a connection nobody authenticated");
        Assert.That(WindletHub.OwnGroup(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Tenant)])), Tenant), Is.Null,
            "a subject claim with no authenticated identity behind it is not a session");
        Assert.That(WindletHub.OwnGroup(Session(Tenant), " "), Is.Null);
        Assert.That(WindletHub.OwnGroup(Session("../" + Tenant), "../" + Tenant), Is.Null, "an id is letters, digits and dashes");
    }

    [Test]
    public async Task Joining_adds_the_connection_to_its_own_group_only()
    {
        var groups = new RecordingGroups();
        var hub = new WindletHub(NullLogger<WindletHub>.Instance, new Members(), new HubConnections()) { Context = new Connection(Session(Tenant)), Groups = groups };

        await hub.JoinTenantGroup(Other);
        await hub.JoinTenantGroup(Tenant);

        Assert.That(groups.Added, Is.EqualTo(new[] { Tenant }));
    }

    [Test]
    public async Task A_workspaces_member_joins_its_group_and_a_stranger_does_not()
    {
        var members = new Members { (Tenant, Workspace) };
        var groups = new RecordingGroups();
        var member = new WindletHub(NullLogger<WindletHub>.Instance, members, new HubConnections()) { Context = new Connection(Session(Tenant)), Groups = groups };
        var stranger = new WindletHub(NullLogger<WindletHub>.Instance, members, new HubConnections()) { Context = new Connection(Session(Other)), Groups = groups };

        await member.JoinTenantGroup(Workspace.ToUpperInvariant());
        await stranger.JoinTenantGroup(Workspace);

        Assert.That(groups.Added, Is.EqualTo(new[] { Workspace }), "the member once, lowercased; never the stranger");
        Assert.That(await WindletHub.WorkspaceGroupAsync(null, Workspace, members), Is.Null, "no session, no group");
    }

    [Test]
    public void A_member_is_read_from_that_persons_member_document_of_that_workspace_and_no_other()
    {
        PlatformDoc Member(string docType = DocTypes.Member, string person = Tenant, string workspace = Workspace) =>
            new() { Id = $"member:{person}", DocType = docType, MemberId = person, WorkspaceId = workspace };
        Assert.That(ElasticWorkspaceMembers.Holds(Member(), Tenant, Workspace), Is.True);
        Assert.That(ElasticWorkspaceMembers.Holds(Member(person: Other), Tenant, Workspace), Is.False);
        Assert.That(ElasticWorkspaceMembers.Holds(Member(workspace: Other), Tenant, Workspace), Is.False, "the document read must be that workspace's");
        Assert.That(ElasticWorkspaceMembers.Holds(Member(docType: DocTypes.Membership), Tenant, Workspace), Is.False);
        Assert.That(ElasticWorkspaceMembers.Holds(null, Tenant, Workspace), Is.False, "a removal deletes it: nobody is in");
    }

    [Test]
    public async Task A_removed_members_open_connections_leave_the_workspaces_group_and_only_theirs()
    {
        var connections = new HubConnections();
        var groups = new RecordingGroups();
        var mine = new WindletHub(NullLogger<WindletHub>.Instance, new Members(), connections) { Context = new Connection(Session(Tenant), "mine"), Groups = groups };
        var theirs = new WindletHub(NullLogger<WindletHub>.Instance, new Members(), connections) { Context = new Connection(Session(Other), "theirs"), Groups = groups };
        await mine.OnConnectedAsync();
        await theirs.OnConnectedAsync();
        var publisher = new SignalRPublishService(new HubContext(new RecordingClients()) { Groups = groups }, connections, NullLogger<SignalRPublishService>.Instance);

        publisher.RemoveFromGroup(Tenant, Workspace, liveProcessingStarted: false);
        Assert.That(groups.Removed, Is.Empty, "nothing while catching up");

        publisher.RemoveFromGroup(Tenant.ToUpperInvariant(), Workspace.ToUpperInvariant(), liveProcessingStarted: true);
        Assert.That(groups.Removed, Is.EqualTo(new[] { ("mine", Workspace) }));

        await mine.OnDisconnectedAsync(null);
        groups.Removed.Clear();
        publisher.RemoveFromGroup(Tenant, Workspace, liveProcessingStarted: true);
        Assert.That(groups.Removed, Is.Empty, "a closed connection is forgotten");
    }

    /// <summary>The site's pages, as Program splits them into the CORS policy: windlet.io in the shipped settings, the dev server on the testbed.</summary>
    [Test]
    public void The_hub_admits_the_sites_pages()
    {
        static string[] Origins(Contracts.Settings s) => s.AllowedOrigins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Contracts.Settings Read(string file) => new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile(file, optional: true).Build().Get<Contracts.Settings>()!;

        Assert.That(Origins(new Contracts.Settings()), Is.EquivalentTo(new[] { "https://windlet.io", "https://www.windlet.io" }));
        Assert.That(Origins(Read("appsettings.json")), Is.EquivalentTo(new[] { "https://windlet.io", "https://www.windlet.io" }));
        Assert.That(Origins(Read("appsettings.dev.json")), Is.EquivalentTo(new[] { "http://localhost:5182" }));
    }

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

        Assert.That(await Opens("windlet.io,localhost", "localhost"), Is.True, "the second audience of the list");
        Assert.That(await Opens("windlet.io,localhost", "windlet.io"), Is.True, "and the first");
        Assert.That(await Opens("windlet.io,localhost", "someone-else.io"), Is.False, "an audience the list does not hold");
        Assert.That(await Opens("windlet.io", "windlet.io,localhost"), Is.False, "the setting's text is no audience of its own");
    }

    [Test]
    public void A_handshake_during_the_read_at_start_waits_for_it_rather_than_joining_nothing()
    {
        var key = new RsaSecurityKey(RSA.Create(2048)) { KeyId = "hanko-test" };
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(key);
        var jwks = JsonSerializer.Serialize(new { keys = new[] { new { kty = jwk.Kty, n = jwk.N, e = jwk.E, kid = jwk.Kid, use = "sig", alg = "RS256" } } });
        var keys = new HankoKeys(new Contracts.Settings { HankoJwksEndpoint = "http://hanko.test/.well-known/jwks.json" }, new OneClient(new Slow(jwks, TimeSpan.FromMilliseconds(300))),
            NullLogger<HankoKeys>.Instance);

        keys.Refresh();   // what the host does as it starts
        var found = keys.Get("hanko-test").ToList();

        Assert.That(found.Select(k => k.KeyId), Is.EqualTo(new[] { "hanko-test" }), "the pages reconnecting after a deploy are not refused during the read");
    }

    [Test]
    public async Task A_change_is_pushed_to_the_accounts_group_by_its_type_once_live_and_never_while_catching_up()
    {
        var clients = new RecordingClients();
        var publisher = new SignalRPublishService(new HubContext(clients), new HubConnections(), NullLogger<SignalRPublishService>.Instance);

        publisher.PublishToTenant(Tenant, new AccountChanged { TenantId = Tenant, Event = "ApiKeyGeneratedV1" }, liveProcessingStarted: false);
        publisher.PublishToTenant(Tenant.ToUpperInvariant(), new AccountChanged { TenantId = Tenant, Event = "ApiKeyGeneratedV1" }, liveProcessingStarted: true);
        for (var i = 0; i < 50 && clients.Sent.Count == 0; i++) await Task.Delay(20);

        Assert.That(clients.Sent, Is.EqualTo(new[] { (Tenant, nameof(AccountChanged)) }), "one push, to the lowercase group, named by the message's type");
    }

    [Test]
    public async Task A_push_that_fails_after_the_call_is_logged_as_failed_and_never_as_pushed()
    {
        var log = new Fakes.RecordingLogger();
        var clients = new RecordingClients { Fails = true };
        var publisher = new SignalRPublishService(new HubContext(clients), new HubConnections(), new Logger(log));

        publisher.PublishToTenant(Tenant, new AccountChanged { TenantId = Tenant }, liveProcessingStarted: true);
        for (var i = 0; i < 50 && log.Errors.Count == 0; i++) await Task.Delay(20);

        Assert.That(log.Errors, Has.Count.EqualTo(1).And.All.Contains("Failed to push"));
        Assert.That(log.ToString(), Does.Not.Contain("Pushed"));
    }

    // ── fakes ──

    private sealed class Logger(Fakes.RecordingLogger inner) : ILogger<SignalRPublishService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            inner.Log(logLevel, eventId, state, exception, formatter);
    }

    /// <summary>Who is in which workspace, as its Member documents would say.</summary>
    private sealed class Members : HashSet<(string Person, string Workspace)>, IWorkspaceMembers
    {
        public Task<bool> IsMemberAsync(string personId, string workspaceId) => Task.FromResult(Contains((personId, workspaceId)));
    }

    private sealed class RecordingGroups : IGroupManager
    {
        public List<string> Added { get; } = [];
        public List<(string Connection, string Group)> Removed { get; } = [];

        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Added.Add(groupName);
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Removed.Add((connectionId, groupName));
            return Task.CompletedTask;
        }
    }

    private sealed class Connection(ClaimsPrincipal user, string id = "connection-1") : HubCallerContext
    {
        public override string ConnectionId => id;
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }

    private sealed class HubContext(IHubClients clients) : IHubContext<WindletHub>
    {
        public IHubClients Clients { get; } = clients;
        public IGroupManager Groups { get; init; } = new RecordingGroups();
    }

    private sealed class RecordingClients : IHubClients
    {
        public List<(string Group, string Method)> Sent { get; } = [];
        public bool Fails { get; init; }
        public IClientProxy Group(string groupName) => new Proxy(this, groupName);
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Client(string connectionId) => throw new NotSupportedException();
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();

        private sealed class Proxy(RecordingClients owner, string group) : IClientProxy
        {
            public async Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                if (owner.Fails) throw new IOException("the connection went away");
                owner.Sent.Add((group, method));
            }
        }
    }

    private sealed class Slow(string body, TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }

    private sealed class OneClient(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
