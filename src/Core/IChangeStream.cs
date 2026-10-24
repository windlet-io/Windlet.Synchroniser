using System.Text.Json.Nodes;

namespace Windlet.Synchroniser.Core;

/// <summary>
/// The accounts' events for their agents, their pages' server and their nodes (behavioralstate/spec#124): the market's facts,
/// each a CloudEvent of its own type (JobQueued … JobStopped, NodeStateChanged), appended to one RabbitMQ stream that
/// Windlet.Api serves as BEST's events stream. A stream is a log: a reader that reconnects reads on from its offset (its
/// Last-Event-ID) for as long as the stream keeps it. This host is its ONE writer, so the stream's order is the order the facts
/// were told in. Told live only, as the hub is: a replay tells nothing.
/// </summary>
public interface IChangeStream
{
    /// <summary>Appends one event of the account's stream (the envelope has no id: the stream's offset is its id). Never waits, never fails the caller.</summary>
    void Append(string tenantId, JsonObject envelope);
}

/// <summary>No stream (BUS_LINK unset, and the tests that do not read it): what is appended goes nowhere.</summary>
public sealed class NoChangeStream : IChangeStream
{
    public static readonly NoChangeStream Instance = new();
    public void Append(string tenantId, JsonObject envelope) { }
}
