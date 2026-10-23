using System.Text;
using System.Text.Json;
using Contracts;
using EventStore.PositionRepository.Gprc;
using KurrentDB.Client;
using Microsoft.Extensions.Logging;
using GRPCPosition = KurrentDB.Client.Position;
using ResolvedEvent = KurrentDB.Client.ResolvedEvent;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Tests")]

namespace Core;

public abstract class SyncroniserServiceBase<T> : ISyncService where T : class
{
    protected readonly Microsoft.Extensions.Logging.ILogger Logger;
    private readonly SyncroniserParams<T> _params;
    protected bool LiveProcessingStarted;
    /// <summary>The lanes' throwaway accounts a catch-up skips (TestAccounts).</summary>
    protected TestAccounts TestAccounts { get; } = new(DateTime.UtcNow);
    private readonly HashSet<string> _ignoreSources = new();

    private Dictionary<string, Action<JsonElement, JsonElement>>? _handlingFunctions;
    protected Dictionary<string, Action<JsonElement, JsonElement>> HandlingFunctions
    {
        get
        {
            var dict = _handlingFunctions ??= CreateHandlers();
            dict.TryAdd("TenantForgottenV1", HandleTenantForgottenV1);
            return dict;
        }
    }

    private readonly IMultiTenantIndexer<T> _indexer;
    protected IMultiTenantIndexer<T> Indexer => _indexer;

    private KurrentDBClient? _grpcConn;
    private DateTime _started;
    private DateTime _ended;
    private GRPCPosition _catchUpGrpcFrom;
    private IPositionRepository? _grpcPositionRepository;
    // The repository itself, ungated: a deliberate reset is written to it directly.
    private IPositionRepository? _savedPositions;
    private SubscriptionFilterOptions _subscriptionFilterOptions;
    private string? _rawNamespace;
    private readonly TaskCompletionSource<bool> _liveProcessingStartedTcs = new();

    private string CallingNamespace
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_rawNamespace))
                return "Unknown";

            return _rawNamespace.Split("Synchroniser.").LastOrDefault() ?? "Unknown";
        }
    }

    private readonly CancellationTokenSource _cts = new();
    private Task? _backgroundSubscriptionTask;

    public event EventHandler<int> LiveProcessingHandler;
    private int Errors { get; set; } = 0;

    protected CancellationTokenSource CancellationToken = new();

    //protected Dictionary<string, WebPubSubServiceClient> PubSubClients = [];
    private readonly Random _rnd = new();

    // Catch-up liveness signal. While the subscription is still catching up, the read model is stale — queries
    // (e.g. get-fundamentals) can return empty/404 for streams the projector hasn't reached yet. A heartbeat
    // keeps that visible and escalates to LogError once catch-up runs abnormally long (a stopped/stuck
    // projector), so the failure is loud instead of silent. Overridable; these are operational, not business,
    // values (the project forbids LogWarning, so the escalation is LogError).
    private System.Threading.Timer? _catchupHeartbeatTimer;
    private long _eventsProcessed;
    protected virtual TimeSpan CatchupHeartbeatInterval => TimeSpan.FromSeconds(30);
    protected virtual TimeSpan CatchupStaleAfter => TimeSpan.FromMinutes(2);

    protected SyncroniserServiceBase(SyncroniserParams<T> p, Microsoft.Extensions.Logging.ILogger logger)
    {
        Logger = logger;
        Ensure.NotNull(p, nameof(p));

        _params = p;
        _indexer = p.Indexer;
        AssignEventStoreConnection(p);
        AssignPositionRepository(p);
        AssignPosition(p);
        AssignSubscriptionSettings(p);
        AssignCallingNamespace(p);
        _ignoreSources = p.IgnoresSources ?? [];
    }

    private void AssignCallingNamespace(SyncroniserParams<T> p)
    {
        if (p.CallingNamespace == null) return;
        _rawNamespace = p.CallingNamespace;
        //Logger.BeginScope(new Dictionary<string, object> { ["Namespace"] = CallingNamespace });
    }

    private void AssignSubscriptionSettings(SyncroniserParams<T> p)
    {
        Logger.LogDebug("I don't assign these settings anymore");
    }

    private void AssignPosition(SyncroniserParams<T> p)
    {
        if (p.Position is null) return;
        if (p.Position is Position grpcPosition)
            _catchUpGrpcFrom = grpcPosition;
        else
            Logger.LogError("I don't recognise the EventStore position param");
    }

    // The checkpoint never runs ahead of the read model: with an indexer that buffers its writes, a position is
    // saved only once a clean flush covers it (FlushGatedPositionRepository). A crash before the flush then resumes
    // from before the lost documents instead of skipping them for good.
    private void AssignPositionRepository(SyncroniserParams<T> p)
    {
        if (p.PositionRepository is null) return;
        if (p.PositionRepository is IPositionRepository positionRepository)
        {
            _savedPositions = positionRepository;
            _grpcPositionRepository = p.Indexer is IFlushSignalling indexer
                ? new FlushGatedPositionRepository(positionRepository, indexer)
                : positionRepository;
        }
        else
            Logger.LogError("I don't recognise the EventStore position repository param");
    }

    /// <summary>Where this service records how far it got — gated behind the indexer's flush when the indexer buffers.</summary>
    internal IPositionRepository? Checkpoints => _grpcPositionRepository;

    private void AssignEventStoreConnection(SyncroniserParams<T> p)
    {
        if (p.EventStoreConnection is KurrentDBClient grpcConnection)
            _grpcConn = grpcConnection;
        else
            Logger.LogError("EventStore connection not recognised");
    }

    /// <summary>One event through its handler and <see cref="Handled"/>, with what it changes told under the correlation its
    /// stream may name (<see cref="TellContext.For"/>). The live subscription and the tests come in here alike.</summary>
    public void ProcessEventAppeared(string eventType, JsonElement data, JsonElement metaData, string? streamId = null)
    {
        using (TellContext.Of(TellContext.For(streamId, metaData)))
        {
            HandlingFunctions[eventType](data, metaData);
            Handled(eventType, data, metaData);
        }
    }

    /// <summary>After an event's own handler: what every handled event adds besides its own fold (the account's history, Synion.Docs#98).</summary>
    protected virtual void Handled(string eventType, JsonElement data, JsonElement metaData) { }

    protected abstract Dictionary<string, Action<JsonElement, JsonElement>> CreateHandlers();

    public Task<string> StartAsync()
    {
        _backgroundSubscriptionTask = Task.Run(async () =>
        {
            try
            {
                _started = DateTime.UtcNow;
                StartCatchupHeartbeat();
                await SubscribeMeGrpc(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                Logger.LogInformation("gRPC startup cancelled");
            }
        }, _cts.Token);
        return Task.FromResult($"{CallingNamespace} gRPC background subscription started");
    }

    public void SubscribeFromStart()
    {
        _catchUpGrpcFrom = GRPCPosition.Start;
        _savedPositions?.Set(GRPCPosition.Start);
    }

    private async Task SubscribeMeGrpc(CancellationToken cancellationToken)
    {
        try
        {
            Logger.LogInformation($"{CallingNamespace} Connected to EventStore with GRPC");

            var pos = _params.CatchupFrom == 2
            ? FromAll.End
            : FromAll.After(_catchUpGrpcFrom);

            await using var subscription = _grpcConn.SubscribeToAll(
            pos,
            resolveLinkTos: true,
            _params.StreamPrefix is { Length: > 0 } prefix ? new SubscriptionFilterOptions(StreamFilter.Prefix(prefix)) : new SubscriptionFilterOptions(EventTypeFilter.ExcludeSystemEvents()),
            cancellationToken: cancellationToken
            );

            await foreach (var message in subscription.Messages.WithCancellation(cancellationToken))
            {
                if (message is StreamMessage.CaughtUp)
                {
                    StartLiveProcessing();
                }
                if (message is StreamMessage.Event(var evt))
                    await HandleEvent(evt);
            }
        }
        catch (OperationCanceledException)
        {
            Logger.LogInformation("EventStore gRPC subscription cancelled gracefully.");
        }
        catch (Exception e)
        {
            await SubscriptionDroppedAsync(e.GetBaseException().Message, cancellationToken);
            Errors += 1;
        }
    }

    private void StartCatchupHeartbeat()
    {
        _catchupHeartbeatTimer?.Dispose();
        _catchupHeartbeatTimer = new System.Threading.Timer(_ => CatchupHeartbeat(), null,
            CatchupHeartbeatInterval, CatchupHeartbeatInterval);
    }

    private void StopCatchupHeartbeat()
    {
        var timer = _catchupHeartbeatTimer;
        _catchupHeartbeatTimer = null;
        timer?.Dispose();
    }

    // Fired on the heartbeat timer while the subscription is still catching up. A timer callback must never
    // throw, so it's fully guarded.
    private void CatchupHeartbeat()
    {
        try
        {
            if (LiveProcessingStarted) { StopCatchupHeartbeat(); return; }

            var elapsed = DateTime.UtcNow - _started;
            var processed = Interlocked.Read(ref _eventsProcessed);

            if (IsCatchupStale(elapsed))
                Logger.LogError(
                    "{Namespace} read-model catch-up still running after {Elapsed:hh\\:mm\\:ss} ({Processed} events projected) — queries against this read model may return stale/empty results until it completes (stopped or lagging projector?).",
                    CallingNamespace, elapsed, processed);
            else
                Logger.LogInformation(
                    "{Namespace} catching up — {Processed} events projected, {Elapsed:hh\\:mm\\:ss} elapsed.",
                    CallingNamespace, processed, elapsed);
        }
        catch (Exception e)
        {
            Logger.LogError(e, $"{CallingNamespace} catch-up heartbeat failed: {e.GetBaseException().Message}");
        }
    }

    /// <summary>Pure decision for the heartbeat log level: catch-up is "stale" (LogError) once it has run longer
    /// than <see cref="CatchupStaleAfter"/>. Extracted so the threshold behaviour is unit-testable.</summary>
    internal bool IsCatchupStale(TimeSpan elapsed) => elapsed >= CatchupStaleAfter;

    /// <summary>Caught up: from here a fold tells the hub. Internal so a test can fold an event as the live projection does.</summary>
    internal void StartLiveProcessing()
    {
        LiveProcessingStarted = true;
        StopCatchupHeartbeat(); // caught up — the read model is now fresh; the "Took …" line below is the summary
        _indexer?.WithNoDelay();
        _ended = DateTime.UtcNow;
        var took = _ended - _started;
        Logger.LogInformation($"{CallingNamespace} LiveProcessingStarted. Took {took.Hours} h {took.Minutes} m {took.Seconds} s");
        LiveProcessingHandler?.Invoke(null, Errors);
        _liveProcessingStartedTcs.TrySetResult(true);
    }

    private async Task SubscriptionDroppedAsync(string reason, CancellationToken cancellationToken)
    {
        Logger.LogError($"{CallingNamespace} Subscription dropped. Reason: {reason}");
        if (reason.Equals("Trying to read from an invalid position"))
        {
            try
            {
                var pos = _grpcPositionRepository?.Get();
                var posText = pos != null ? pos.ToString() : "got a null position";
                Logger.LogError($"{CallingNamespace} Subscription dropped. Position: {posText}");
            }
            catch (Exception e)
            {
                Logger.LogError($"{CallingNamespace} Subscription dropped. Error while retrieveing position: {e.GetBaseException().Message}");
            }
        }
        await Task.Delay(_rnd.Next(100, 500), cancellationToken);
        await SubscribeMeGrpc(cancellationToken);
    }

    protected virtual async Task HandleEvent(ResolvedEvent evt, bool useHandlingFunctions = true)
    {
        try
        {
            if (evt.Event != null && evt.Event.EventStreamId.StartsWith("$")
            || evt.Event.EventType.StartsWith("$") ||
            evt.Event.EventType.StartsWith("Position") ||
            evt.Event.EventType.StartsWith("CloudEvent"))
                return;

            if (useHandlingFunctions)
            {
                if (!HandlingFunctions.TryGetValue(evt.Event.EventType, out var handler))
                    return;

                var metaDataAsJson = Encoding.UTF8.GetString(evt.Event.Metadata.ToArray());
                if (string.IsNullOrWhiteSpace(metaDataAsJson))
                    return;

                var dataJson = Encoding.UTF8.GetString(evt.Event.Data.ToArray());
                using var dataDoc = JsonDocument.Parse(dataJson);
                using var metaDataDoc = JsonDocument.Parse(metaDataAsJson);
                var data = dataDoc.RootElement;
                var metaData = metaDataDoc.RootElement;

                if (_ignoreSources.Count != 0
                && metaData.TryGetProperty("source", out var src)
                && _ignoreSources.Contains(src.GetString()))
                    return;

                // A lane's throwaway account is not rebuilt by a catch-up: its history is skipped until its streams are deleted (TestAccounts).
                // Skipped, not returned: its position still counts, so a resubscription never brings it back as live.
                TestAccounts.Learn(evt.Event.EventType, data, metaData);
                // ScopeContext.PushProperties(metaData.ConvertMetadata());
                // ScopeContext.PushProperty("Namespace", CallingNamespace);

                // What this event changes is told with the correlation its stream may name (Synion.Docs#100).
                if (!TestAccounts.Skips(LiveProcessingStarted, evt.Event.Created, evt.Event.EventType, metaData))
                using (TellContext.Of(TellContext.For(evt.Event.EventStreamId, metaData)))
                {
                    handler(data, metaData);
                    Handled(evt.Event.EventType, data, metaData);
                }
            }

            Interlocked.Increment(ref _eventsProcessed); // progress counter for the catch-up heartbeat

            if (_grpcPositionRepository != null && evt.OriginalPosition.HasValue)
            {
                var pos = new GRPCPosition(evt.OriginalPosition.Value.CommitPosition,
                evt.OriginalPosition.Value.PreparePosition);
                _grpcPositionRepository.Set(pos);
                _catchUpGrpcFrom = pos;
            }

            if (LiveProcessingStarted)
                Logger.LogInformation($"{CallingNamespace}: Handled {evt.Event.EventType} EventId: '{evt.Event.EventId}' (index: '{_indexer?.IndexName}')");
        }
        catch (Exception e)
        {
            Logger.LogError(e, $"{CallingNamespace}.{evt.Event.EventType}|{e.GetBaseException().Message}");
            Errors += 1;
        }
        finally
        {
            // ScopeContext.Clear();
        }
    }

    public void Stop()
    {
        StopAsync().Wait();
    }

    private async Task StopAsync()
    {
        Logger.LogInformation("Shutting down synchroniser...");

        StopCatchupHeartbeat();
        _cts.Cancel();

        if (_backgroundSubscriptionTask != null)
        {
            try
            {
                await _backgroundSubscriptionTask;
            }
            catch (OperationCanceledException)
            {
                // expected
            }
            catch (Exception ex)
            {
                Logger.LogError($"Error while stopping background task: {ex.GetBaseException().Message}");
            }

            Logger.LogInformation("Synchroniser stopped.");
        }
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return value;
        return value.Length <= maxLength ? value : value.Substring(0, maxLength);
    }

    protected virtual void HandleTenantForgottenV1(JsonElement data, JsonElement metadata)
    {
        var tenantId = data.GetProperty("TenantId").GetString();
        if (string.IsNullOrEmpty(tenantId) || _indexer is null) return;
        _indexer.DeleteIndex(tenantId);
        Logger.LogInformation($"Index with {tenantId} Deleted");
    }
}