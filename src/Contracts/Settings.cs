namespace Contracts;

/// <summary>
/// Bound from appsettings / environment. ONE projection service (Synchroniser.Platform) writes ONE tenant-partitioned index
/// ({tenantId}-{PlatformElasticSearchIndex}) holding every entity of the studio, told apart by DocType — the sibling
/// platform's `Alerts` pattern. Registrations (no tenant yet) live in the platform tenant's partition. The position stream
/// is prefixed `synion-` so it never collides with the sibling platform's on the shared event store.
/// </summary>
public class Settings
{
    public string PlatformElasticSearchIndex { get; set; } = "platform-dev";
    public string PlatformPositionStreamName { get; set; } = "synion-platform-position";

    /// <summary>Only streams whose name starts with this are read from $all: Synion's categories on the shared store, nothing of the sibling platform.</summary>
    public string StreamPrefix { get; set; } = "Synion";
    /// <summary>The platform's key (Synion.Docs#99): the Api presents it to read who is where and to report an agent's calls on the
    /// internal presence endpoints. Unset = those endpoints answer 503.</summary>
    public string PlatformApiKey { get; set; } = string.Empty;
    /// <summary>The broker the account's changes are appended to for agents (Synion.Docs#100, the stream synion-changes). Unset = no stream.</summary>
    public string BUS_LINK { get; set; } = string.Empty;

    public string EventStore_Link { get; set; } = string.Empty;
    public string EventStore_Certificate { get; set; } = string.Empty;
    public string EventStore_CertificatePrivateKey { get; set; } = string.Empty;
    public string ElasticSearch_Link { get; set; } = string.Empty;
    public string ElasticSearchUsername { get; set; } = string.Empty;
    public string ElasticSearchPassword { get; set; } = string.Empty;

    /// <summary>Catch-up batching interval (ms) for the document repo; live processing writes synchronously.</summary>
    public int IntervalForIndexingDocs { get; set; } = 2500;
    /// <summary>0 = replay from the start on EVERY start (rebuild the read model — the owner's rule: the store is the truth, the index is disposable), 1 = from the saved position, 2 = from the live end.</summary>
    public int CatchUpFrom { get; set; } = 0;

    /// <summary>Comma-separated browser origins allowed to open the SignalR hub.</summary>
    public string AllowedOrigins { get; set; } = "https://synion.io,https://sudio.io,https://www.sudio.io,http://localhost:5173";

    /// <summary>The Hanko project whose sessions open the hub (2026-09-25): a connection joins only the group of the account
    /// its session belongs to. Empty = no session is accepted, so nobody joins anything.</summary>
    public string HankoIssuer { get; set; } = string.Empty;
    /// <summary>Comma-separated audiences a session may carry, any one of them accepted (synion.io and sudio.io while the Hanko
    /// project's App URL moves, Synion.Docs#110); a single value is the one audience.</summary>
    public string HankoAudience { get; set; } = string.Empty;
    public string HankoJwksEndpoint { get; set; } = string.Empty;
}
