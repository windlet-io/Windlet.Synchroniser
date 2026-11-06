using System.Threading.Channels;
using EventStore.PositionRepository.Gprc;
using KurrentDB.Client;

namespace Windlet.Synchroniser.Core;

/// <summary>
/// What the change stream holds and what waits for the broker, and its checkpoint: the store's position of the last event whose
/// messages the broker confirmed, saved to its own position stream. An event at or before the checkpoint (a replay, a
/// resubscription) is not told again; one after it is queued, replay or live, so a restart tells on from where telling stopped.
/// What the replay queues waits for <see cref="Open"/>, the projection live (its catch-up writes flushed and searchable), so a
/// node that hears a fact and reads its order at once finds it. A message's id is made from the event's position, so one told
/// again after a crash (between the broker's confirmation and the saved checkpoint) carries the same id.
/// With no checkpoint yet, <c>storeEnd</c> (the position of the store's last event) is the first one, saved: a stream starts at
/// the end of the history it was not there for (a build that told live only told it then), so its first start does not tell
/// the whole history again.
/// Once open, the queue holds <see cref="Held"/> events at most (the replay's are what the market decided while this host was
/// down, and wait unbounded): one more is dropped, and so is every event after it, and the checkpoint stops there, so the next
/// start tells them again in order; <see cref="Confirmed"/> says when the queue has drained after a drop, the moment for the
/// host to restart.
/// </summary>
public sealed class ChangeQueue(Func<IPositionRepository> checkpoints, int held = ChangeQueue.DefaultHeld, Func<Position>? storeEnd = null)
{
    public const int DefaultHeld = 10_000;

    /// <summary>The position stream made at once (a test's); the host's is made on the first read, never while the host starts.</summary>
    public ChangeQueue(IPositionRepository checkpoint, int held = DefaultHeld, Func<Position>? storeEnd = null) : this(() => checkpoint, held, storeEnd) { }

    private IPositionRepository? _checkpoint;

    /// <summary>One event's messages, in the order they go, each under its id.</summary>
    public sealed record Item(Position? At, IReadOnlyList<(AccountEvent Message, string Id)> Messages);

    public enum Offered { Queued, AlreadyTold, Dropped, Nothing }

    private readonly object _lock = new();
    private readonly Channel<Item> _pending = Channel.CreateUnbounded<Item>();
    private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _read;
    // The last event queued or confirmed: what is at or before it is not queued again.
    private Position? _told;
    private bool _dropped;

    public int Held => held;
    public ChannelReader<Item> Reader => _pending.Reader;

    /// <summary>Completes once the projection is live: the writer sends nothing before.</summary>
    public Task Opened => _open.Task;

    /// <summary>The projection is live and what it wrote is searchable: what the replay queued may go.</summary>
    public void Open() => _open.TrySetResult();

    /// <summary>The checkpoint as saved when this host started (null: nothing told yet), read once.</summary>
    public Position? Saved
    {
        get
        {
            lock (_lock)
            {
                Read();
                return _saved;
            }
        }
    }
    private Position? _saved;

    public Offered Offer(Position? at, IReadOnlyList<AccountEvent> messages)
    {
        if (messages.Count == 0) return Offered.Nothing;
        lock (_lock)
        {
            Read();
            if (at is { } position && _told is { } told && position <= told) return Offered.AlreadyTold;
            // After a drop nothing more is queued: an event told after the dropped one would put the stream out of order, and the
            // next start tells them all again from the checkpoint.
            if (_dropped || (_open.Task.IsCompleted && _pending.Reader.Count >= held))
            {
                _dropped = true;
                return Offered.Dropped;
            }
            var ids = messages.Select((m, i) => (m, at is { } p ? $"{p.CommitPosition}-{p.PreparePosition}-{i}" : Guid.NewGuid().ToString())).ToList();
            _pending.Writer.TryWrite(new Item(at, ids));
            if (at is not null) _told = at;
            return Offered.Queued;
        }
    }

    /// <summary>Whether an event at <paramref name="at"/> is after the checkpoint and what was offered since, so it would be told.</summary>
    public bool Tells(Position? at)
    {
        lock (_lock)
        {
            Read();
            return at is not { } position || _told is not { } told || position > told;
        }
    }

    /// <summary>The broker holds every message of <paramref name="item"/>: the checkpoint moves to it, unless an event was dropped. True when the queue has drained after a drop.</summary>
    public bool Confirmed(Item item)
    {
        lock (_lock)
        {
            if (item.At is { } at && !_dropped) _checkpoint?.Set(at);
            return _dropped && _pending.Reader.Count == 0;
        }
    }

    private void Read()
    {
        if (_read) return;
        bool readable;
        Position saved;
        try
        {
            _checkpoint ??= checkpoints();
            // The position repository answers a missing stream with its start, and a read it could not make with false.
            readable = _checkpoint.TryGet(out saved);
            if (readable && saved == Position.Start && storeEnd?.Invoke() is { } end && end != Position.Start)
            {
                _checkpoint.Set(end);
                saved = end;
            }
        }
        catch (Exception e)
        {
            throw new StoreUnavailableException($"the change stream's checkpoint could not be read ({e.GetBaseException().Message})");
        }
        // Never taken for a first start: a checkpoint replaced by the store's end would skip what lies between for good.
        if (!readable) throw new StoreUnavailableException("the change stream's checkpoint could not be read");
        if (saved != Position.Start) _saved = _told = saved;
        _read = true;
    }
}
