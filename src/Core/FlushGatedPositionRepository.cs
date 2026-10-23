using EventStore.PositionRepository.Gprc;
using KurrentDB.Client;

namespace Windlet.Synchroniser.Core;

/// <summary>
/// Makes the saved checkpoint a LOWER bound on durable writes. The wrapped repository saves whatever was last
/// <see cref="Set"/> — with a buffering indexer that lets the checkpoint cover events whose documents are still in
/// the write buffer, and a crash then loses those documents while the checkpoint says they were projected (a resumed
/// catch-up skips them for good). Gated, <see cref="Set"/> only stages the position: it reaches the wrapped
/// repository when the indexer completes a clean flush pass that BEGAN after the position was staged.
///
/// Once the indexer writes synchronously and holds nothing back (live, buffer drained) a document is durable before
/// its position is staged, so the position passes straight through.
/// </summary>
public sealed class FlushGatedPositionRepository : IPositionRepository
{
    private readonly IPositionRepository _inner;
    private readonly IFlushSignalling _indexer;
    private readonly object _lock = new();
    private Position? _staged;
    private Position? _inFlight;
    private Position? _saved;

    public FlushGatedPositionRepository(IPositionRepository inner, IFlushSignalling indexer)
    {
        _inner = inner;
        _indexer = indexer;
        indexer.FlushStarting += OnFlushStarting;
        indexer.FlushSucceeded += OnFlushSucceeded;
    }

    public string PositionEventType => _inner.PositionEventType;
    public Position Get() => _inner.Get();
    public bool TryGet(out Position position) => _inner.TryGet(out position);

    private bool EveryWriteIsDurable => _indexer.WritesSynchronously && _indexer.PendingWrites == 0;

    public void Set(Position position)
    {
        lock (_lock)
        {
            _staged = position;
            if (EveryWriteIsDurable) Save(position);
        }
    }

    /// <summary>A flush pass begins: everything staged so far is covered by it.</summary>
    private void OnFlushStarting()
    {
        lock (_lock) _inFlight = _staged;
    }

    /// <summary>
    /// The pass left nothing behind: the position it covered is safe to save. A position staged while the pass ran
    /// waits for the next one (its documents may have missed this pass) — unless the indexer is live and drained, in
    /// which case that position's documents went straight to Elasticsearch.
    /// </summary>
    private void OnFlushSucceeded()
    {
        lock (_lock)
        {
            var covered = EveryWriteIsDurable ? _staged : _inFlight;
            _inFlight = null;
            if (covered is { } position) Save(position);
        }
    }

    // Inside the lock, so a pass ending on the timer thread and a live position set on the subscription thread
    // cannot interleave; and only when it moved, so an idle pass does not write the same position again.
    private void Save(Position position)
    {
        if (_saved is { } saved && saved == position) return;
        _inner.Set(position);
        _saved = position;
    }
}
