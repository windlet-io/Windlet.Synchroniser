using System.Text;
using System.Text.Json;
using Windlet.Synchroniser.Contracts;
using EventStore.PositionRepository.Gprc;
using KurrentDB.Client;
using Microsoft.Extensions.Logging;
using GRPCPosition = KurrentDB.Client.Position;
using ResolvedEvent = KurrentDB.Client.ResolvedEvent;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Tests")]

namespace Windlet.Synchroniser.Core;

public abstract class SyncroniserServiceBase<T> : ISyncService where T : class
{
    protected readonly Microsoft.Extensions.Logging.ILogger Logger;
    private readonly SyncroniserParams<T> _params;
    protected bool LiveProcessingStarted;
    /// <summary>Where the event being folded was recorded in the store (null: not read off the store); the change stream's checkpoint is made of it.</summary>
    protected GRPCPosition? Recorded { get; private set; }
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

    /// <summary>One event through its handler, as the live subscription hands it over: the tests come in here.</summary>
    public void ProcessEventAppeared(string eventType, JsonElement data, JsonElement metaData) => HandlingFunctions[eventType](data, metaData);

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

    /// <summary>Caught up: from here a write goes straight to Elasticsearch. Internal so a test can fold an event as the live projection does.</summary>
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
                if (!HandlingFunctions.ContainsKey(evt.Event.EventType))
                    return;
                var metaDataAsJson = Encoding.UTF8.GetString(evt.Event.Metadata.ToArray());
                if (string.IsNullOrWhiteSpace(metaDataAsJson))
                    return;
                GRPCPosition? at = evt.OriginalPosition is { } original ? new GRPCPosition(original.CommitPosition, original.PreparePosition) : null;
                await FoldAsync(evt.Event.EventType, evt.Event.Created, Encoding.UTF8.GetString(evt.Event.Data.ToArray()), metaDataAsJson, _cts.Token, at);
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
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Stopping while a fold waited on the store: not a failure of the event, and the subscription ends here, before
            // any later event can move the checkpoint past this one; the next start replays it.
            throw;
        }
        catch (Exception e)
        {
            Logger.LogError(e, $"{CallingNamespace}.{evt.Event.EventType}|{e.GetBaseException().Message}");
            Errors += 1;
        }
    }

    /// <summary>How long to wait before each new attempt at a fold the store could not serve; the last is repeated for as long as it takes.</summary>
    internal TimeSpan[] RetryDelays { get; set; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(30)];

    /// <summary>
    /// One recorded event through its handler, as the subscription hands it over (data and metadata as stored): the event types
    /// nobody folds and the ignored sources are skipped, a lane's throwaway account is skipped while catching up (TestAccounts).
    /// A fold the store could not serve (<see cref="StoreUnavailableException"/>) is tried again after each of
    /// <see cref="RetryDelays"/>, then every last delay, until it lands or the service stops: the subscription waits on it, so no
    /// later event moves the checkpoint past it. A fold reads what it folds onto and writes the whole document, so trying it
    /// again is the same fold. Any other failure can never succeed as it is (a document refused, an event missing what the fold
    /// needs) and is let through at once, to be logged. True when the handler ran. <paramref name="at"/> is where the event was
    /// recorded, <see cref="Recorded"/> while its handler runs.
    /// </summary>
    internal async Task<bool> FoldAsync(string eventType, DateTime recorded, string dataJson, string metaDataJson, CancellationToken cancellationToken = default, GRPCPosition? at = null)
    {
        if (!HandlingFunctions.TryGetValue(eventType, out var handler) || string.IsNullOrWhiteSpace(metaDataJson))
            return false;
        using var dataDoc = JsonDocument.Parse(dataJson);
        using var metaDataDoc = JsonDocument.Parse(metaDataJson);
        var data = dataDoc.RootElement;
        var metaData = metaDataDoc.RootElement;

        if (_ignoreSources.Count != 0 && metaData.TryGetProperty("source", out var src) && _ignoreSources.Contains(src.GetString() ?? string.Empty))
            return false;

        // A lane's throwaway account is not rebuilt by a catch-up: its history is skipped until its streams are deleted (TestAccounts).
        // Skipped, not returned: its position still counts, so a resubscription never brings it back as live.
        TestAccounts.Learn(eventType, data, metaData);
        if (TestAccounts.Skips(LiveProcessingStarted, recorded, eventType, metaData))
            return false;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Recorded = at;
                handler(data, metaData);
                return true;
            }
            catch (StoreUnavailableException e)
            {
                // Stopping: the fold did not land, and nothing after it may be handled (HandleEvent lets this through).
                cancellationToken.ThrowIfCancellationRequested();
                var delay = RetryDelays.Length == 0 ? TimeSpan.Zero : RetryDelays[Math.Min(attempt, RetryDelays.Length - 1)];
                Logger.LogError("{Namespace}.{Event} failed ({Reason}); trying again in {Delay} s (attempt {Attempt})", CallingNamespace, eventType, e.Message, delay.TotalSeconds, attempt + 1);
                await Task.Delay(delay, cancellationToken);
            }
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

    protected virtual void HandleTenantForgottenV1(JsonElement data, JsonElement metadata)
    {
        var tenantId = data.GetProperty("TenantId").GetString();
        if (string.IsNullOrEmpty(tenantId) || _indexer is null) return;
        _indexer.DeleteIndex(tenantId);
        Logger.LogInformation($"Index with {tenantId} Deleted");
    }
}