using System.Text.Json;
using System.Threading.Channels;
using Contracts;
using RabbitMQ.Client;

namespace Synchroniser.Services;

/// <summary>
/// The account's changes for AGENTS (Synion.Docs#100): every change the hub tells an account's people is also appended to one
/// RabbitMQ stream, which the BaaS serves as BEST's events stream. A stream is a log: an agent that reconnects reads on from where
/// it was (its Last-Event-ID is an offset), for as long as the stream keeps it. This host is its ONE writer, so the stream's order
/// is the order the changes were told in. Ids only, as on the hub: never content.
/// </summary>
public interface IChangeStream
{
    /// <summary>Appends a told change (its message name and the message the hub sends). Never waits, never fails the caller.</summary>
    void Append(string tenantId, string type, object change);
}

/// <summary>The stream's name and shape: the BaaS declares it the same way (Synion.Api's StreamEventFeed), or one of them is refused.</summary>
public static class ChangeStreams
{
    public const string Name = "synion-changes";

    /// <summary>Kept a day (what a reconnecting agent can still read back), at most 512 MiB, in 16 MiB segments.</summary>
    public static Dictionary<string, object?> Arguments() => new()
    {
        ["x-queue-type"] = "stream",
        ["x-max-age"] = "24h",
        ["x-max-length-bytes"] = 512L * 1024 * 1024,
        ["x-stream-max-segment-size-bytes"] = 16 * 1024 * 1024
    };

    /// <summary>The account a change is of, as the broker's stream filter reads it: a reader asks for its account's chunks only.</summary>
    public const string FilterHeader = "x-stream-filter-value";

    /// <summary>The message for one told change: its name and its data as the hub writes it (camelCase), the account in the filter.</summary>
    public static (BasicProperties Properties, byte[] Body) Message(string tenantId, string type, object change, string messageId)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new { type, data = change }, JsonSerializerOptions.Web);
        var properties = new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json",
            MessageId = messageId,
            Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            Headers = new Dictionary<string, object?> { [FilterHeader] = tenantId.Trim().ToLowerInvariant() }
        };
        return (properties, body);
    }
}

/// <summary>
/// Appends to the stream from a queue of its own, with the broker's confirmation of every message: a broker that restarts or is
/// down holds the changes here (up to <see cref="Held"/>, then each one dropped is logged) and they go once it is back, in order,
/// each under the id it was given when appended (a retry after a lost confirmation may append it twice; a reader can tell). The
/// queue is in memory: this host stopping while the broker is down loses what waited (an agent reads the account again after a
/// gap the stream cannot fill). The hub's pages never wait on it. BUS_LINK unset: off.
/// </summary>
public sealed class RabbitChangeStream(Settings settings, ILogger<RabbitChangeStream> logger) : BackgroundService, IChangeStream
{
    public const int Held = 10_000;

    private readonly Channel<(string Tenant, string Type, object Change, string Id)> _pending =
        Channel.CreateBounded<(string, string, object, string)>(new BoundedChannelOptions(Held) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    public void Append(string tenantId, string type, object change)
    {
        if (string.IsNullOrWhiteSpace(settings.BUS_LINK) || string.IsNullOrWhiteSpace(tenantId)) return;
        // The id is the change's own from here on: a publish retried after a lost confirmation sends the same one.
        if (!_pending.Writer.TryWrite((tenantId, type, change, Guid.NewGuid().ToString())))
            logger.LogWarning("Change stream: {Held} changes are waiting for the broker; a {Type} was dropped", Held, type);
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (string.IsNullOrWhiteSpace(settings.BUS_LINK))
        {
            logger.LogInformation("Change stream: off (no BUS_LINK)");
            return;
        }
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var factory = new ConnectionFactory { Uri = new Uri(settings.BUS_LINK), ClientProvidedName = "synion-synchroniser-changes" };
                await using var connection = await factory.CreateConnectionAsync(stop);
                await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), stop);
                await channel.QueueDeclareAsync(ChangeStreams.Name, durable: true, exclusive: false, autoDelete: false, arguments: ChangeStreams.Arguments(), cancellationToken: stop);
                logger.LogInformation("Change stream: appending to {Stream}", ChangeStreams.Name);
                while (await _pending.Reader.WaitToReadAsync(stop))
                    while (_pending.Reader.TryPeek(out var next))
                    {
                        var (properties, body) = ChangeStreams.Message(next.Tenant, next.Type, next.Change, next.Id);
                        // Awaits the broker's confirmation: a change leaves the queue here only once the stream holds it. Mandatory: a
                        // stream deleted under us is a returned message (an exception), so the next connection declares it again.
                        await channel.BasicPublishAsync(string.Empty, ChangeStreams.Name, mandatory: true, basicProperties: properties, body: body, cancellationToken: stop);
                        _pending.Reader.TryRead(out _);
                    }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // Logged by host only, never the link (it carries the broker's password).
                logger.LogWarning("Change stream: the broker could not be reached or refused a change ({Reason}); trying again in 5 s", e.GetBaseException().Message);
                try { await Task.Delay(TimeSpan.FromSeconds(5), stop); } catch (OperationCanceledException) { return; }
            }
        }
    }
}
