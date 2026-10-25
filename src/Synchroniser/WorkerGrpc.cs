using System.Security.Cryptography.X509Certificates;
using Windlet.Synchroniser.Contracts;
using Windlet.Synchroniser.Core;
using Elastic.Clients.Elasticsearch;
using EventStore.PositionRepository.Gprc;
using KurrentDB.Client;

namespace Windlet.Synchroniser;

/// <summary>Wires the platform projection: a KurrentDB client, the position stream, the document repo on the one index the API reads.</summary>
public class WorkerGrpc : WorkerBase
{
    private readonly X509Certificate2? _certificate;
    private readonly ElasticsearchClient _elasticClient;
    private readonly IPublishService _publishService;
    private readonly IChangeStream _changes;

    public WorkerGrpc(Settings settings, ICertManager certManager, IPublishService publishService, IChangeStream changes, ILogger<WorkerGrpc> logger) : base(settings, logger)
    {
        if (!certManager.TryGetCertificate(settings, out var certificate))
            Logger.LogInformation("No client certificate for the event store connection (plain link).");
        _certificate = certificate;
        _elasticClient = CreateElasticClient(settings);
        _publishService = publishService;
        _changes = changes;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        Console.Title = "Windlet.Synchroniser";
        Logger.LogInformation("Starting the Windlet platform projection: IntervalForIndexingDocs={Interval} CatchUpFrom={CatchUp} streams '{Prefix}*'", Settings.IntervalForIndexingDocs, Settings.CatchUpFrom, Settings.StreamPrefix);
        try { await base.StartAsync(cancellationToken); }
        catch (Exception ex) { Logger.LogError(ex, "Error starting the synchroniser: {Error}", ex.GetBaseException().Message); }
    }

    protected override ISyncService BuildPlatformSyncService(Settings s)
    {
        var documentRepo = new Platform.PlatformDocumentRepo(_elasticClient, s.PlatformElasticSearchIndex, s.IntervalForIndexingDocs, Logger);
        return new Platform.SynchroniserService(documentRepo, _publishService, Params(documentRepo, s.PlatformPositionStreamName, "Platform", typeof(Platform.SynchroniserService).Namespace!), Logger, _changes, s.FleetTenantId);
    }

    /// <summary>The subscription client (the position repository shares it), the repo registered as the indexer so the base flips it to synchronous writes once live.</summary>
    private SyncroniserParams<T> Params<T>(IMultiTenantIndexer<T> repo, string positionStream, string name, string callingNamespace) where T : class
    {
        var client = CreateEventStoreClient($"windlet-sync-{name}-{Guid.NewGuid():N}");
        var positionRepository = BuildPositionRepository(positionStream, client, out var startFrom);
        return new SyncroniserParams<T>(client, callingNamespace, Settings.CatchUpFrom, repo, positionRepository, startFrom, streamPrefix: Settings.StreamPrefix);
    }

    private KurrentDBClient CreateEventStoreClient(string connectionName) => CreateEventStoreClient(Settings, connectionName, _certificate);

    /// <summary>The connection settings, keepalive and client certificate every subscription of this host uses.</summary>
    public static KurrentDBClient CreateEventStoreClient(Settings settings, string connectionName, X509Certificate2? certificate)
    {
        var connSettings = KurrentDBClientSettings.Create(settings.EventStore_Link);
        connSettings.ConnectionName = connectionName;
        connSettings.DefaultDeadline = TimeSpan.FromSeconds(30); // unary operations only — never the streaming subscription
        connSettings.CreateHttpMessageHandler = () =>
        {
            // Long-lived $all subscriptions idle once caught up; without HTTP/2 keepalive pings the server reaps the
            // stream ("HTTP/2 server closed the connection, INTERNAL_ERROR") and live processing never latches.
            var handler = new SocketsHttpHandler
            {
                KeepAlivePingDelay = TimeSpan.FromSeconds(10),
                KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
                KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
                PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
                EnableMultipleHttp2Connections = true
            };
            if (certificate != null)
            {
                handler.SslOptions.ClientCertificates = new X509CertificateCollection { certificate };
                handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            }
            return handler;
        };
        return new KurrentDBClient(connSettings);
    }

    public static ElasticsearchClient CreateElasticClient(Settings settings)
    {
        var uriBuilder = new UriBuilder(settings.ElasticSearch_Link);
        if (!string.IsNullOrEmpty(settings.ElasticSearchUsername) && !string.IsNullOrEmpty(settings.ElasticSearchPassword))
        {
            uriBuilder.UserName = settings.ElasticSearchUsername;
            uriBuilder.Password = settings.ElasticSearchPassword;
        }
        // The cluster's Elasticsearch presents a private CA; the sibling platforms accept it the same way.
        var config = new ElasticsearchClientSettings(uriBuilder.Uri).ServerCertificateValidationCallback((_, _, _, _) => true);
        return new ElasticsearchClient(config);
    }

    private IPositionRepository BuildPositionRepository(string streamName, KurrentDBClient client, out Position startFrom)
    {
        Ensure.NotNullOrWhiteSpace(streamName, nameof(streamName));
        var positionRepository = new PositionRepository(streamName, "PositionSaved", client);
        startFrom = Settings.CatchUpFrom switch
        {
            1 => positionRepository.Get(),
            2 => Position.End,
            _ => Position.Start
        };
        if (Settings.CatchUpFrom == 0) positionRepository.Set(Position.Start);
        return positionRepository;
    }
}
