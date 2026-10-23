namespace Windlet.Synchroniser.Core;

/// <summary>
/// An indexer whose write buffer a checkpoint gate can observe: whether a write is durable the moment it is made,
/// how much is still waiting, and when a flush pass begins and ends cleanly.
/// </summary>
public interface IFlushSignalling
{
    /// <summary>True when writes go straight to Elasticsearch — a document is durable before the caller regains control.</summary>
    bool WritesSynchronously { get; }

    /// <summary>Documents and deletes held in memory, waiting for a flush that has not succeeded.</summary>
    int PendingWrites { get; }

    /// <summary>Raised just before a flush pass over the write buffers begins.</summary>
    event Action? FlushStarting;

    /// <summary>Raised after a flush pass that left nothing held for retry: everything buffered before the pass began is durable.</summary>
    event Action? FlushSucceeded;
}
