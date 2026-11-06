using System.Text.Json.Nodes;
using KurrentDB.Client;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

/// <summary>
/// The change stream's checkpoint (ChangeQueue): a restart tells on from the last event the broker confirmed, the replay's facts
/// after it included, nothing at or before it twice; the checkpoint moves only once the broker holds every message of an event;
/// an event dropped from a full queue stops it, so the next start tells it again.
/// </summary>
public class ChangeQueueTests
{
    private static Position At(ulong position) => new(position, position);

    private static AccountEvent[] Told(params string[] accounts) =>
        accounts.Select(a => new AccountEvent(a, new JsonObject { ["type"] = "JobPlaced" })).ToArray();

    [Test]
    public void After_a_restart_the_replay_tells_on_from_the_checkpoint_and_nothing_at_or_before_it()
    {
        var queue = new ChangeQueue(new FakePositions { Stored = At(200) });

        Assert.That(new[] { queue.Offer(At(100), Told("a")), queue.Offer(At(200), Told("a")), queue.Offer(At(300), Told("a")) },
            Is.EqualTo(new[] { ChangeQueue.Offered.AlreadyTold, ChangeQueue.Offered.AlreadyTold, ChangeQueue.Offered.Queued }));
        Assert.That(queue.Reader.TryRead(out var item) ? item.At : null, Is.EqualTo(At(300)));
    }

    [Test]
    public void It_says_an_event_would_be_told_only_past_the_checkpoint_and_what_was_offered_since()
    {
        var queue = new ChangeQueue(new FakePositions { Stored = At(200) });

        Assert.That(new[] { queue.Tells(At(100)), queue.Tells(At(200)), queue.Tells(At(201)), queue.Tells(null) }, Is.EqualTo(new[] { false, false, true, true }));
        queue.Offer(At(300), Told("a"));
        Assert.That((queue.Tells(At(300)), queue.Tells(At(301))), Is.EqualTo((false, true)), "what it was offered is told already");
    }

    [Test]
    public void With_no_checkpoint_yet_the_stream_starts_at_the_store_s_end_and_saves_it_so_the_history_is_not_told_again()
    {
        var positions = new FakePositions();
        var queue = new ChangeQueue(positions, storeEnd: () => At(500));

        Assert.That(new[] { queue.Offer(At(400), Told("a")), queue.Offer(At(500), Told("a")), queue.Offer(At(501), Told("a")) },
            Is.EqualTo(new[] { ChangeQueue.Offered.AlreadyTold, ChangeQueue.Offered.AlreadyTold, ChangeQueue.Offered.Queued }));
        Assert.That((queue.Saved, positions.Saves.Count), Is.EqualTo(((Position?)At(500), 1)), "saved once, so the next start reads it");
    }

    [Test]
    public void With_no_checkpoint_and_an_empty_store_every_event_is_told()
    {
        var queue = new ChangeQueue(new FakePositions(), storeEnd: () => Position.Start);

        Assert.That(queue.Offer(At(1), Told("a")), Is.EqualTo(ChangeQueue.Offered.Queued));
        Assert.That(queue.Saved, Is.Null);
    }

    [Test]
    public void An_event_offered_again_by_a_resubscription_is_not_queued_twice()
    {
        var queue = new ChangeQueue(new FakePositions());

        queue.Offer(At(300), Told("a"));

        Assert.That(queue.Offer(At(300), Told("a")), Is.EqualTo(ChangeQueue.Offered.AlreadyTold));
        Assert.That(queue.Reader.Count, Is.EqualTo(1));
    }

    [Test]
    public void The_checkpoint_moves_only_once_the_broker_holds_the_event()
    {
        var positions = new FakePositions();
        var queue = new ChangeQueue(positions);

        queue.Offer(At(300), Told("orderer", "operator"));
        Assert.That(positions.Saves, Is.Empty, "queued is not told: a restart now must tell it again");

        queue.Reader.TryRead(out var item);
        Assert.That(queue.Confirmed(item!), Is.False);
        Assert.That(positions.Saves, Is.EqualTo(new[] { At(300) }));
    }

    [Test]
    public void A_message_id_is_made_from_where_the_event_was_recorded_so_a_message_told_again_keeps_it()
    {
        static IReadOnlyList<string> Ids()
        {
            var queue = new ChangeQueue(new FakePositions());
            queue.Offer(new Position(300, 299), Told("orderer", "operator"));
            queue.Reader.TryRead(out var item);
            return item!.Messages.Select(m => m.Id).ToList();
        }

        Assert.That(Ids(), Is.EqualTo(new[] { "300-299-0", "300-299-1" }));
        Assert.That(Ids(), Is.EqualTo(Ids()));
    }

    [Test]
    public void An_event_dropped_from_a_full_queue_stops_the_checkpoint_and_the_drained_queue_asks_for_a_restart()
    {
        var positions = new FakePositions();
        var queue = new ChangeQueue(positions, held: 1);
        queue.Open();

        Assert.That(queue.Offer(At(100), Told("a")), Is.EqualTo(ChangeQueue.Offered.Queued));
        Assert.That(queue.Offer(At(200), Told("a")), Is.EqualTo(ChangeQueue.Offered.Dropped));

        queue.Reader.TryRead(out var item);
        Assert.That(queue.Confirmed(item!), Is.True, "drained after a drop: the next start tells 200 again");
        Assert.That(positions.Saves, Is.Empty, "a checkpoint past 100 would skip the dropped 200 for good");
    }

    [Test]
    public void After_a_drop_no_later_event_is_queued_so_the_stream_never_holds_one_out_of_order()
    {
        var queue = new ChangeQueue(new FakePositions(), held: 1);
        queue.Open();

        queue.Offer(At(100), Told("a"));
        queue.Offer(At(200), Told("a"));
        queue.Reader.TryRead(out _);

        Assert.That(queue.Offer(At(300), Told("a")), Is.EqualTo(ChangeQueue.Offered.Dropped), "300 told before the dropped 200 would put the stream out of order");
        Assert.That(queue.Reader.Count, Is.Zero);
    }

    [Test]
    public void What_the_replay_queues_waits_for_the_projection_to_go_live_and_is_never_dropped_for_it()
    {
        var queue = new ChangeQueue(new FakePositions(), held: 1);

        Assert.That(new[] { queue.Offer(At(100), Told("a")), queue.Offer(At(200), Told("a")) }, Is.EqualTo(new[] { ChangeQueue.Offered.Queued, ChangeQueue.Offered.Queued }),
            "the replay's facts are what was decided while this host was down: all of them wait");
        Assert.That(queue.Opened.IsCompleted, Is.False);

        queue.Open();
        Assert.That((queue.Opened.IsCompleted, queue.Reader.Count), Is.EqualTo((true, 2)));
    }

    [Test]
    public void A_checkpoint_the_store_cannot_serve_fails_the_fold_so_it_is_tried_again_and_is_read_then()
    {
        var positions = new FakePositions { Stored = At(200), Unreadable = true };
        var queue = new ChangeQueue(positions);

        Assert.Throws<StoreUnavailableException>(() => queue.Offer(At(100), Told("a")));

        positions.Unreadable = false;
        Assert.That(queue.Offer(At(100), Told("a")), Is.EqualTo(ChangeQueue.Offered.AlreadyTold));
    }

    [Test]
    public void A_checkpoint_that_could_not_be_read_is_never_taken_for_a_first_start_and_replaced_by_the_store_s_end()
    {
        var positions = new FakePositions { Stored = At(200), Unreadable = true };
        var queue = new ChangeQueue(positions, storeEnd: () => At(500));

        Assert.Throws<StoreUnavailableException>(() => queue.Offer(At(300), Told("a")));
        Assert.That(positions.Saves, Is.Empty, "a checkpoint moved to 500 would skip 300 for good");

        positions.Unreadable = false;
        Assert.That(queue.Offer(At(300), Told("a")), Is.EqualTo(ChangeQueue.Offered.Queued));
    }

    [Test]
    public void The_position_stream_is_made_on_the_first_read_never_with_the_queue()
    {
        var made = 0;
        var queue = new ChangeQueue(() => { made++; return new FakePositions(); });
        Assert.That(made, Is.Zero, "the host builds the queue while it starts; the store may not answer then");

        queue.Offer(At(1), Told("a"));
        queue.Offer(At(2), Told("a"));
        Assert.That(made, Is.EqualTo(1));
    }

    [Test]
    public void An_event_not_read_off_the_store_is_told_and_moves_no_checkpoint()
    {
        var positions = new FakePositions();
        var queue = new ChangeQueue(positions);

        Assert.That(queue.Offer(null, Told("a")), Is.EqualTo(ChangeQueue.Offered.Queued));
        queue.Reader.TryRead(out var item);
        queue.Confirmed(item!);
        Assert.That(positions.Saves, Is.Empty);
    }

    [Test]
    public void An_event_that_tells_nobody_queues_nothing()
    {
        var queue = new ChangeQueue(new FakePositions());

        Assert.That(queue.Offer(At(1), []), Is.EqualTo(ChangeQueue.Offered.Nothing));
        Assert.That(queue.Reader.Count, Is.Zero);
    }
}
