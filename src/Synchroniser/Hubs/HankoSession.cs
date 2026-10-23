using Contracts;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace Synchroniser.Hubs;

/// <summary>
/// The person's Hanko session on the hub (2026-09-25). The browser brings it with the hub's handshake as the <c>hanko</c>
/// cookie (the site and the hub share a host, synion.io or sudio.io, and locally the two ports share localhost); any other client sends it as
/// a Bearer header, or as <c>access_token</c> on the query where it cannot set headers (SignalR's accessTokenFactory).
/// Nothing REQUIRES it: a connection without one simply joins no group (<see cref="SynionHub.OwnGroup"/>). An agent sends its account's
/// key in the X-Api-Key header instead (Hubs/AgentKey.cs) and is the account, as a session is its person.
/// </summary>
public static class HankoSession
{
    public const string HubScheme = "Hub";

    public static IServiceCollection AddHankoSession(this IServiceCollection services, Settings settings)
    {
        // A person's session (the Hanko JWT) by default; an agent's key when it sends one in the X-Api-Key header (2026-10-14).
        services.AddSingleton<IAgentKeys, ElasticAgentKeys>();
        services.AddAuthentication(HubScheme)
            .AddPolicyScheme(HubScheme, "A person's session or an agent's key", o => o.ForwardDefaultSelector = context =>
                context.Request.Headers.ContainsKey(AgentKeyHandler.Header) ? AgentKeyHandler.SchemeName : JwtBearerDefaults.AuthenticationScheme)
            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, AgentKeyHandler>(AgentKeyHandler.SchemeName, null)
            .AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = ValidationParameters(settings);
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    if (string.IsNullOrWhiteSpace(settings.HankoIssuer))
                    {
                        context.NoResult();
                        return Task.CompletedTask;
                    }
                    // A client that can set a header sends Authorization (the handler's own default); a browser's WebSocket cannot, so
                    // SignalR puts the token on the query; and the site's own pages bring the session as the hanko cookie.
                    var token = context.Request.Query["access_token"].FirstOrDefault();
                    if (string.IsNullOrWhiteSpace(token) && string.IsNullOrWhiteSpace(context.Request.Headers.Authorization)) token = context.Request.Cookies["hanko"];
                    if (!string.IsNullOrWhiteSpace(token)) context.Token = token;
                    return Task.CompletedTask;
                }
            };
        });
        services.AddAuthorization();
        services.AddHttpClient(HankoKeys.ClientName, client => client.Timeout = TimeSpan.FromSeconds(5));
        services.AddSingleton<HankoKeys>();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme).Configure<HankoKeys>((options, keys) =>
            options.TokenValidationParameters.IssuerSigningKeyResolver = (_, _, kid, _) => keys.Get(kid));
        // Read at start, so the first page after a restart finds the keys already there.
        services.AddHostedService(sp => new HankoKeysAtStart(sp.GetRequiredService<HankoKeys>()));
        return services;
    }

    /// <summary>What a session must be to open the hub: from Hanko's issuer, for one of its audiences, unexpired, signed by its keys
    /// (resolved at the handshake from <see cref="HankoKeys"/>).</summary>
    public static TokenValidationParameters ValidationParameters(Settings settings) => new()
    {
        ValidateIssuer = true,
        ValidIssuer = settings.HankoIssuer,
        ValidateAudience = true,
        // The setting lists every audience Hanko's sessions may carry, comma-separated (synion.io and sudio.io, Synion.Docs#110).
        ValidAudiences = settings.HankoAudience.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true
    };
}

/// <summary>
/// Hanko's signing keys, read once and kept, the BaaS's way (Api.Baas/Auth/SessionAuthentication.cs): with keys in hand a
/// handshake is answered from them and a refresh (every six hours, or for a key id not seen yet, at most once a minute) runs
/// behind it; a handshake with no keys at all waits for the read in flight, for no longer than the client's timeout.
/// </summary>
public sealed class HankoKeys(Settings settings, IHttpClientFactory http, ILogger<HankoKeys> logger)
{
    public const string ClientName = "hanko";

    private readonly object _gate = new();
    private volatile IList<SecurityKey> _keys = [];
    private DateTime _readAt = DateTime.MinValue;
    private DateTime _triedAt = DateTime.MinValue;
    private Task? _refresh;

    public IEnumerable<SecurityKey> Get(string? keyId)
    {
        var keys = _keys;
        var known = keys.Count > 0 && (keyId is null || keys.Any(k => k.KeyId == keyId));
        if (known && DateTime.UtcNow - _readAt < TimeSpan.FromHours(6)) return keys;
        var (refresh, _) = Refresh();
        // With no keys at all, a handshake waits for the read that is running, the one started at start included: after a
        // deploy every open page reconnects at once, and refusing them during that read would leave them joined to nothing.
        if (keys.Count > 0 || refresh is null) return keys;
        try
        {
            refresh!.Wait(TimeSpan.FromSeconds(6));
        }
        catch (AggregateException)
        {
            // Logged by the refresh itself; this handshake joins nothing and the next one tries again.
        }
        return _keys;
    }

    /// <summary>Starts a read of the key set unless one is running or one was tried in the last minute.</summary>
    public (Task? Refresh, bool Started) Refresh()
    {
        if (string.IsNullOrWhiteSpace(settings.HankoJwksEndpoint)) return (null, false);
        lock (_gate)
        {
            if (_refresh is { IsCompleted: false }) return (_refresh, false);
            if (DateTime.UtcNow - _triedAt < TimeSpan.FromMinutes(1)) return (null, false);
            _triedAt = DateTime.UtcNow;
            return (_refresh = Task.Run(async () =>
            {
                try
                {
                    var body = await http.CreateClient(ClientName).GetStringAsync(settings.HankoJwksEndpoint);
                    _keys = new JsonWebKeySet(body).GetSigningKeys();
                    _readAt = DateTime.UtcNow;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Hanko's signing keys could not be read from {JwksEndpoint}", settings.HankoJwksEndpoint);
                }
            }), true);
        }
    }
}

/// <summary>Starts the first read of Hanko's keys as the host starts, without holding the start up.</summary>
public sealed class HankoKeysAtStart(HankoKeys keys) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        keys.Refresh();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
