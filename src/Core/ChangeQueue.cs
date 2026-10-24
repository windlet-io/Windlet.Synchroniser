using System.Threading.Channels;
using EventStore.PositionRepository.Gprc;
using KurrentDB.Client;

namespace Windlet.Synchroniser.Core;

/// <summary>
/// What the change stream holds and what waits for the broker, and its checkpoint: the store's position of the last event whose
/// messages the broker confirmed, saved to its own position stream. An event at or before the checkpoint (a replay, a
/// resubscription) is not told again; one after it is queued, replay or live, so a restart tells on from where telling stopped.
/// A message's id is made from the event's position, so one told again after a crash (between the broker's confirmation and
/// the saved checkpoint) carries the same id.
/// The queue holds <see cref="Held"/> events at most: one more is dropped, and so is every event after it, and the checkpoint
/// stops there, so the next start tells them again in order; <see cref="Confirmed"/> says when the queue has drained after a
/// drop, the moment for the host to restart.
/// </summary>
public sealed class ChangeQueue(IPositionRepository checkpoint, int held = ChangeQueue.DefaultHeld)
{
    public const int DefaultHeld = 10_000;

    /// <summary>One event's messages, in the order they go, each under its id.</summary>
    public sealed record Item(Position? At, IReadOnlyList<(AccountEvent Message, string Id)> Messages);

    public enum Offered { Queued, AlreadyTold, Dropped, Nothing }

    private readonly object _lock = new();
    private readonly Channel<Item> _pending = Channel.CreateBounded<Item>(new BoundedChannelOptions(held) { SingleReader = true });
    private bool _read;
    // The last event queued or confirmed: what is at or before it is not queued again.
    private Position? _told;
    private bool _dropped;

    public int Held => held;
    public ChannelReader<Item> Reader => _pending.Reader;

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

    /// <summary>Whether an event recorded at <paramref name="at"/> would be queued now (it is after what was told, and nothing was dropped).</summary>
    public bool Tells(Position? at)
    {
        lock (_lock)
        {
            Read();
            return !_dropped && !(at is { } position && _told is { } told && position <= told);
        }
    }

    public Offered Offer(Position? at, IReadOnlyList<AccountEvent> messages)
    {
        if (messages.Count == 0) return Offered.Nothing;
        lock (_lock)
        {
            Read();
            if (at is { } position && _told is { } told && position <= told) return Offered.AlreadyTold;
            // After a drop nothing more is queued: an event told after the dropped one would put the stream out of order, and the
            // next start tells them all again from the checkpoint.
            if (_dropped) return Offered.Dropped;
            var ids = messages.Select((m, i) => (m, at is { } p ? $"{p.CommitPosition}-{p.PreparePosition}-{i}" : Guid.NewGuid().ToString())).ToList();
            if (!_pending.Writer.TryWrite(new Item(at, ids)))
            {
                _dropped = true;
                return Offered.Dropped;
            }
            if (at is not null) _told = at;
            return Offered.Queued;
        }
    }

    /// <summary>The broker holds every message of <paramref name="item"/>: the checkpoint moves to it, unless an event was dropped. True when the queue has drained after a drop.</summary>
    public bool Confirmed(Item item)
    {
        lock (_lock)
        {
            if (item.At is { } at && !_dropped) checkpoint.Set(at);
            return _dropped && _pending.Reader.Count == 0;
        }
    }

    private void Read()
    {
        if (_read) return;
        try
        {
            if (checkpoint.TryGet(out var saved) && saved != Position.Start) _saved = _told = saved;
        }
        catch (Exception e)
        {
            throw new StoreUnavailableException($"the change stream's checkpoint could not be read ({e.GetBaseException().Message})");
        }
        _read = true;
    }
}
