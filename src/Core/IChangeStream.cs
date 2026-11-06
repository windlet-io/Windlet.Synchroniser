using System.Text.Json.Nodes;
using KurrentDB.Client;

namespace Windlet.Synchroniser.Core;

/// <summary>
/// The accounts' events for their agents, their pages' server and their nodes (behavioralstate/spec#124): the market's facts,
/// each a CloudEvent of its own type (JobQueued … JobStopped, NodeStateChanged), appended to one RabbitMQ stream that
/// Windlet.Api serves as BEST's events stream. A stream is a log: a reader that reconnects reads on from its offset (its
/// Last-Event-ID) for as long as the stream keeps it. This host is its ONE writer, so the stream's order is the order the facts
/// were told in. The projection offers every fact it folds, replay included; the stream keeps its own checkpoint (the store's
/// position of the last event it holds), so a fact is told once, and a restart tells on from where telling stopped.
/// </summary>
public interface IChangeStream
{
    /// <summary>
    /// The messages one event tells (one per account it is told to), the event recorded at <paramref name="at"/> in the store
    /// (null: not read off the store). An event at or before the checkpoint is not told again. Never waits on the broker; until
    /// the checkpoint has been read once it reads it (and waits on the store for that), and fails only with
    /// <see cref="StoreUnavailableException"/> while it cannot, so the fold is tried again.
    /// </summary>
    void Append(Position? at, IReadOnlyList<AccountEvent> messages);

    /// <summary>
    /// Whether an event recorded at <paramref name="at"/> would be told (it is after the checkpoint), so a fold looks up who to tell
    /// only when someone will hear it. Reads the checkpoint as <see cref="Append"/> does, and fails as it does.
    /// </summary>
    bool Tells(Position? at);

    /// <summary>The projection is live and what its catch-up wrote is searchable: what the replay appended goes now, and from here on each fact as it is appended.</summary>
    void Live();
}

/// <summary>One message of the stream: the account it is told to and the CloudEvent (no id in it: a reader names it by the stream's offset).</summary>
public sealed record AccountEvent(string TenantId, JsonObject Envelope);

/// <summary>No stream (BUS_LINK unset, and the tests that do not read it): what is appended goes nowhere.</summary>
public sealed class NoChangeStream : IChangeStream
{
    public static readonly NoChangeStream Instance = new();
    public void Append(Position? at, IReadOnlyList<AccountEvent> messages) { }
    public bool Tells(Position? at) => false;
    public void Live() { }
}
