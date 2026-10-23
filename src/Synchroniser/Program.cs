using Contracts;
using Core;
using Microsoft.AspNetCore.SignalR;
using Synchroniser.Hubs;
using Synchroniser.Services;

namespace Synchroniser;

/// <summary>
/// Synion.Synchroniser: the projector. Every read model the Synion API serves is written HERE, from the components'
/// events on the event store (one projection service per read model, each with its own position), never by the
/// components themselves. Right after a projection lands the tenant's SignalR group (/synchub) is told what changed,
/// so a page that is open re-reads.
/// </summary>
public class Program
{
    public static void Main(string[] args)
    {
        Console.Title = "Synion.Synchroniser";
        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? "http://localhost:5065");
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options => { options.SingleLine = true; options.TimestampFormat = "yyyy-MM-dd HH:mm:ss "; });
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        var settings = BuildConfig().Get<Settings>() ?? new Settings();
        var origins = settings.AllowedOrigins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton<ICertManager, CertManager>();
        // The person's session opens their own group (2026-09-25), and the groups of the workspaces they belong to (2026-10-14).
        builder.Services.AddHankoSession(settings);
        builder.Services.AddSignalR();
        // A member of a shared workspace also opens that workspace's group (Synion.Docs#94).
        builder.Services.AddSingleton<IWorkspaceMembers, ElasticWorkspaceMembers>();
        builder.Services.AddSingleton<HubConnections>();
        // Who is on which view now (Synion.Docs#99): leases held here, never events.
        builder.Services.AddSingleton(new PresenceLeases());
        // Every told change, appended to a RabbitMQ stream as well, for agents (Synion.Docs#100).
        builder.Services.AddSingleton<RabbitChangeStream>();
        builder.Services.AddSingleton<IChangeStream>(sp => sp.GetRequiredService<RabbitChangeStream>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<RabbitChangeStream>());
        builder.Services.AddHostedService<PresenceSweeper>();
        builder.Services.AddSingleton<IPublishService, SignalRPublishService>();
        builder.Services.AddSingleton<WorkerGrpc>();
        builder.Services.AddHostedService(p => p.GetRequiredService<WorkerGrpc>());

        var app = builder.Build();
        app.UseCors();
        app.UseAuthentication();
        app.MapGet("/health", () => "OK");
        // A WebSocket keeps the principal it opened with: close it when the session expires, and the UI's reconnect is judged
        // on the session it has then.
        app.MapHub<SynionHub>("/synchub", options => options.CloseOnAuthenticationExpiration = true);
        // Presence for the Api (Synion.Docs#99): never routed by the public ingress (it routes /synchub only), and guarded by the
        // platform's key all the same.
        app.MapGet("/internal/presence/{tenantId}", (string tenantId, HttpRequest request, PresenceLeases presence, Settings s) =>
        {
            if (Internal(request, s) is { } refused) return refused;
            if (PresenceLeases.Id(tenantId) is not { } tenant) return Results.BadRequest(new { field = "tenantId", accepts = PresenceLeases.Accepts("tenantId") });
            return Results.Ok(new
            {
                leases = presence.Of(tenant).Select(l => new { personId = l.Person, kind = l.Kind, projectId = l.ProjectId, productionId = l.ProductionId, tab = l.Tab, since = l.Since, lastSeen = l.LastSeen })
            });
        });
        app.MapPost("/internal/presence/agent", async (AgentPresence body, HttpRequest request, PresenceLeases presence, IHubContext<SynionHub> hub, IChangeStream changes, Settings s) =>
        {
            if (Internal(request, s) is { } refused) return refused;
            if (PresenceLeases.Id(body.TenantId) is not { } tenant) return Results.BadRequest(new { field = "tenantId", accepts = PresenceLeases.Accepts("tenantId") });
            if (PresenceLeases.Id(body.PersonId) is not { } person) return Results.BadRequest(new { field = "personId", accepts = PresenceLeases.Accepts("personId") });
            var (project, production, _, wrong) = PresenceLeases.View(body.ProjectId, body.ProductionId, null);
            if (wrong is not null) return Results.BadRequest(new { field = wrong, accepts = PresenceLeases.Accepts(wrong) });
            var key = $"agent:{person}:{tenant}";
            // A call that names no project or production (a list, the account's profile) keeps the agent where it was.
            var (changed, before) = project is null && production is null
                ? presence.Renew(key, person, PresenceLeases.Agent, tenant)
                : presence.Show(key, person, PresenceLeases.Agent, tenant, project, production, null);
            if (changed)
            {
                if (before is not null && PresenceLeases.Elsewhere(before, tenant, project, production)) await PresenceLeases.TellAsync(hub.Clients, before, changes);
                await PresenceLeases.TellAsync(hub.Clients, new PresenceLease(key, person, PresenceLeases.Agent, tenant, project, production, null, default, default), changes);
            }
            return Results.NoContent();
        });
        app.Services.GetRequiredService<ILogger<Program>>().LogInformation("Hub at /synchub; origins: {Origins}", string.Join(' ', origins));
        app.Run();
    }

    /// <summary>The platform's key in X-Api-Key, or the answer that refuses: 503 when this host holds no key, 401 for another one.</summary>
    internal static IResult? Internal(HttpRequest request, Settings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.PlatformApiKey)) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        return PlatformKey.Matches(settings, request.Headers["X-Api-Key"].ToString()) ? null : Results.Unauthorized();
    }

    private static IConfigurationRoot BuildConfig()
    {
        var env = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "dev";
        return new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddJsonFile($"appsettings.{env}.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();
    }
}

/// <summary>An agent's call on an account (Synion.Docs#99), as the Api reports it: whose agent, on which account, about what.</summary>
public sealed record AgentPresence(string TenantId, string PersonId, string? ProjectId, string? ProductionId);
