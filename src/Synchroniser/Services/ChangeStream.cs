using System.Text.Json;
using System.Text.Json.Nodes;
using EventStore.PositionRepository.Gprc;
using KurrentDB.Client;
using RabbitMQ.Client;
using Windlet.Synchroniser.Contracts;
using Windlet.Synchroniser.Core;

namespace Windlet.Synchroniser.Services;

/// <summary>The stream's name and shape: Windlet.Api declares it the same way (its StreamEventFeed), or one of them is refused.</summary>
public static class ChangeStreams
{
    public const string Name = "windlet-changes";

    /// <summary>Kept a day (what a reconnecting reader can still read back), at most 512 MiB, in 16 MiB segments.</summary>
    public static Dictionary<string, object?> Arguments() => new()
    {
        ["x-queue-type"] = "stream",
        ["x-max-age"] = "24h",
        ["x-max-length-bytes"] = 512L * 1024 * 1024,
        ["x-stream-max-segment-size-bytes"] = 16 * 1024 * 1024
    };

    /// <summary>The account an event is of, as the broker's stream filter reads it: a reader asks for its account's chunks only.</summary>
    public const string FilterHeader = "x-stream-filter-value";

    /// <summary>The message for one event: the account it is of and the CloudEvent, the account in the filter too.</summary>
    public static (BasicProperties Properties, byte[] Body) Message(string tenantId, JsonObject envelope, string messageId)
    {
        var account = tenantId.Trim().ToLowerInvariant();
        var body = JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["tenantId"] = account, ["event"] = envelope.DeepClone() });
        var properties = new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json",
            MessageId = messageId,
            Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            Headers = new Dictionary<string, object?> { [FilterHeader] = account }
        };
        return (properties, body);
    }
}

/// <summary>
/// Appends to the stream from its <see cref="ChangeQueue"/>, with the broker's confirmation of every message, and moves the
/// checkpoint (the position stream <see cref="Settings.ChangesPositionStreamName"/>) once the broker holds an event's messages:
/// a restart tells on from there, the replay's facts after it included. A broker that restarts or is down holds the events in
/// the queue and they go once it is back, in order, each under its id (a retry after a lost confirmation appends it again under
/// the same id). An event dropped from a full queue stops the checkpoint, and once the queue has drained this host stops, so its
/// next start tells again from there. The hub's pages never wait on it. BUS_LINK unset: off.
/// </summary>
public sealed class RabbitChangeStream : BackgroundService, IChangeStream
{
    private readonly Settings _settings;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<RabbitChangeStream> _logger;
    private readonly ChangeQueue? _queue;

    public RabbitChangeStream(Settings settings, ICertManager certManager, IHostApplicationLifetime lifetime, ILogger<RabbitChangeStream> logger)
    {
        _settings = settings;
        _lifetime = lifetime;
        _logger = logger;
        if (string.IsNullOrWhiteSpace(settings.BUS_LINK)) return;
        if (string.IsNullOrWhiteSpace(settings.ChangesPositionStreamName))
            throw new InvalidOperationException("ChangesPositionStreamName is not set: the change stream has nowhere to keep its checkpoint");
        certManager.TryGetCertificate(settings, out var certificate);
        var client = WorkerGrpc.CreateEventStoreClient(settings, $"windlet-sync-changes-{Guid.NewGuid():N}", certificate);
        // The position repository reaches the store when it is made: on the first read, never while the host starts.
        _queue = new ChangeQueue(() => Checkpoints(settings.ChangesPositionStreamName, client), storeEnd: () => StoreEnd(client));
    }

    /// <summary>
    /// The position stream, kept to its last position ($maxCount 1) before the repository is made: the repository sets that too
    /// but carries on when the store does not answer, and the stream would then keep every position this host saves. A store
    /// that does not answer fails this, so the read is tried again.
    /// </summary>
    private static IPositionRepository Checkpoints(string stream, KurrentDBClient client)
    {
        client.SetStreamMetadataAsync(stream, StreamState.Any, new StreamMetadata(maxCount: 1)).GetAwaiter().GetResult();
        return new PositionRepository(stream, "PositionSaved", client);
    }

    /// <summary>The position of the store's last event, the start for a checkpoint not saved yet (an empty store: its start).</summary>
    private static Position StoreEnd(KurrentDBClient client)
    {
        async Task<Position> Last()
        {
            await foreach (var e in client.ReadAllAsync(Direction.Backwards, Position.End, maxCount: 1))
                if (e.OriginalPosition is { } position) return position;
            return Position.Start;
        }
        return Last().GetAwaiter().GetResult();
    }

    public void Append(Position? at, IReadOnlyList<AccountEvent> messages)
    {
        if (_queue is null) return;
        if (_queue.Offer(at, messages.Where(m => !string.IsNullOrWhiteSpace(m.TenantId)).ToList()) == ChangeQueue.Offered.Dropped && !_dropping)
        {
            _dropping = true;
            _logger.LogError("Change stream: {Held} events are waiting for the broker; a {Type} and every event after it are dropped, and told again once this host restarts",
                _queue.Held, messages[0].Envelope["type"]?.ToString());
        }
    }

    private bool _dropping;

    public bool Tells(Position? at) => _queue?.Tells(at) ?? false;

    public void Live() => _queue?.Open();

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (_queue is null)
        {
            _logger.LogInformation("Change stream: off (no BUS_LINK)");
            return;
        }
        // The host starts without waiting on the store or the broker.
        await Task.Yield();
        while (!stop.IsCancellationRequested)
        {
            try
            {
                _ = _queue.Saved;
                var factory = new ConnectionFactory { Uri = new Uri(_settings.BUS_LINK), ClientProvidedName = "windlet-synchroniser-changes" };
                await using var connection = await factory.CreateConnectionAsync(stop);
                await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), stop);
                await channel.QueueDeclareAsync(ChangeStreams.Name, durable: true, exclusive: false, autoDelete: false, arguments: ChangeStreams.Arguments(), cancellationToken: stop);
                _logger.LogInformation("Change stream: appending to {Stream}, from the checkpoint {Checkpoint}", ChangeStreams.Name, _queue.Saved?.ToString() ?? "(nothing told yet)");
                // Nothing goes before the projection is live: what the replay told waits until its documents are searchable.
                await _queue.Opened.WaitAsync(stop);
                while (await _queue.Reader.WaitToReadAsync(stop))
                    while (_queue.Reader.TryPeek(out var next))
                    {
                        foreach (var (message, id) in next.Messages)
                        {
                            var (properties, body) = ChangeStreams.Message(message.TenantId, message.Envelope, id);
                            // Awaits the broker's confirmation: an event leaves the queue here only once the stream holds all it tells.
                            // Mandatory: a stream deleted under us is a returned message (an exception), so the next connection declares it again.
                            await channel.BasicPublishAsync(string.Empty, ChangeStreams.Name, mandatory: true, basicProperties: properties, body: body, cancellationToken: stop);
                        }
                        _queue.Reader.TryRead(out _);
                        if (_queue.Confirmed(next))
                        {
                            _logger.LogError("Change stream: the broker holds what waited, but events were dropped; stopping, so the next start tells them again");
                            _lifetime.StopApplication();
                            return;
                        }
                    }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (StoreUnavailableException e)
            {
                _logger.LogWarning("Change stream: {Reason}; trying again in 5 s", e.Message);
                try { await Task.Delay(TimeSpan.FromSeconds(5), stop); } catch (OperationCanceledException) { return; }
            }
            catch (Exception e)
            {
                // Logged by host only, never the link (it carries the broker's password).
                _logger.LogWarning("Change stream: the broker could not be reached or refused an event ({Reason}); trying again in 5 s", e.GetBaseException().Message);
                try { await Task.Delay(TimeSpan.FromSeconds(5), stop); } catch (OperationCanceledException) { return; }
            }
        }
    }
}
