namespace Windlet.Synchroniser.Contracts;

/// <summary>
/// Bound from appsettings / environment. ONE projection service (Synchroniser.Platform) writes ONE index
/// (<see cref="PlatformElasticSearchIndex"/>) shared by every account, each document carrying its partition: the
/// Elasticsearch Windlet writes to is shared with DotQuant and Sudio and near its shard limit, so Windlet takes one index,
/// never one per account. The position stream is prefixed `windlet-` so it never collides with the siblings' on a shared
/// event store. The hub this host serves tells a page signed in with its Hanko session what changed on its account.
/// </summary>
public class Settings
{
    public string PlatformElasticSearchIndex { get; set; } = "windlet-platform";
    public string PlatformPositionStreamName { get; set; } = "windlet-platform-position";

    /// <summary>Only streams whose name starts with this are read from $all: Windlet's categories on a shared store, nothing of the siblings'.</summary>
    public string StreamPrefix { get; set; } = "Windlet";

    public string EventStore_Link { get; set; } = string.Empty;
    public string EventStore_Certificate { get; set; } = string.Empty;
    public string EventStore_CertificatePrivateKey { get; set; } = string.Empty;
    public string ElasticSearch_Link { get; set; } = string.Empty;
    public string ElasticSearchUsername { get; set; } = string.Empty;
    public string ElasticSearchPassword { get; set; } = string.Empty;

    /// <summary>Catch-up batching interval (ms) for the document repo; live processing writes synchronously.</summary>
    public int IntervalForIndexingDocs { get; set; } = 2500;
    /// <summary>0 = replay from the start on EVERY start (rebuild the read model: the store is the truth, the index is disposable), 1 = from the saved position, 2 = from the live end.</summary>
    public int CatchUpFrom { get; set; } = 0;

    /// <summary>The broker the change stream (`windlet-changes`, behavioralstate/spec#124) is appended to: amqp://... Empty = no stream.</summary>
    public string BUS_LINK { get; set; } = string.Empty;
    /// <summary>The account that owns the platform's own nodes: a node registered under it is the fleet's, any other is hosted. The admin feed tells it as <c>owner</c>; Windlet.Api's setting of the same name must say the same.</summary>
    public string FleetTenantId { get; set; } = "fleet-001";

    /// <summary>The change stream's checkpoint: the store's position of the last event the broker holds, so a restart tells on from there.</summary>
    public string ChangesPositionStreamName { get; set; } = "windlet-changes-position";

    /// <summary>Comma-separated browser origins allowed to open the SignalR hub (/synchub): the site's pages.</summary>
    public string AllowedOrigins { get; set; } = "https://windlet.io,https://www.windlet.io";

    /// <summary>The Hanko project whose sessions open the hub: a connection joins only the group of an account its person may see.
    /// Empty = no session is accepted, so nobody joins anything.</summary>
    public string HankoIssuer { get; set; } = string.Empty;
    /// <summary>Comma-separated audiences a session may carry, any one of them accepted.</summary>
    public string HankoAudience { get; set; } = string.Empty;
    public string HankoJwksEndpoint { get; set; } = string.Empty;
}
