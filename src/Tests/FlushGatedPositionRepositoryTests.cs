using Windlet.Synchroniser.Core;
using EventStore.PositionRepository.Gprc;
using KurrentDB.Client;

namespace Windlet.Synchroniser.Tests;

/// <summary>
/// The saved checkpoint is a LOWER bound on durable writes: a position is saved only once a clean flush pass that
/// began after it was staged has ended — so a crash resumes from before the documents it lost, never after them.
/// Once the indexer is live and holds nothing back, a position is durable the moment it is set.
/// </summary>
public class FlushGatedPositionRepositoryTests
{
    private sealed class Saved : IPositionRepository
    {
        public List<Position> Sets { get; } = [];
        public string PositionEventType => "PositionSaved";
        public Position Get() => Sets.Count > 0 ? Sets[^1] : Position.Start;
        public bool TryGet(out Position position) { position = Get(); return Sets.Count > 0; }
        public void Set(Position position) => Sets.Add(position);
    }

    private sealed class Indexer : IFlushSignalling
    {
        public bool WritesSynchronously { get; set; }
        public int PendingWrites { get; set; }
        public event Action? FlushStarting;
        public event Action? FlushSucceeded;
        public void Begin() => FlushStarting?.Invoke();
        public void EndClean() => FlushSucceeded?.Invoke();
        public void CleanPass() { Begin(); EndClean(); }
    }

    private static Position P(ulong at) => new(at, at);

    private static (FlushGatedPositionRepository Gate, Saved Saved, Indexer Indexer) Build()
    {
        var saved = new Saved();
        var indexer = new Indexer();
        return (new FlushGatedPositionRepository(saved, indexer), saved, indexer);
    }

    [Test]
    public void A_position_is_not_saved_until_a_clean_flush_covers_it()
    {
        var (gate, saved, indexer) = Build();

        gate.Set(P(10));
        gate.Set(P(20));
        Assert.That(saved.Sets, Is.Empty, "its documents are still in the write buffer");

        indexer.CleanPass();

        Assert.That(saved.Sets, Is.EqualTo(new[] { P(20) }));
    }

    [Test]
    public void A_position_staged_while_a_pass_runs_waits_for_the_next_pass()
    {
        var (gate, saved, indexer) = Build();
        gate.Set(P(10));

        indexer.Begin();
        gate.Set(P(30));          // its document may have missed the pass that is already sending
        indexer.EndClean();
        Assert.That(saved.Sets, Is.EqualTo(new[] { P(10) }));

        indexer.CleanPass();
        Assert.That(saved.Sets, Is.EqualTo(new[] { P(10), P(30) }));
    }

    [Test]
    public void A_pass_that_did_not_end_clean_saves_nothing()
    {
        var (gate, saved, indexer) = Build();
        gate.Set(P(10));

        indexer.Begin();          // …and no clean end: Elasticsearch did not acknowledge the pass
        Assert.That(saved.Sets, Is.Empty);

        gate.Set(P(20));
        indexer.CleanPass();      // the retry lands everything, the held documents included
        Assert.That(saved.Sets, Is.EqualTo(new[] { P(20) }));
    }

    [Test]
    public void An_idle_pass_does_not_save_the_same_position_again()
    {
        var (gate, saved, indexer) = Build();
        gate.Set(P(10));

        indexer.CleanPass();
        indexer.CleanPass();
        indexer.CleanPass();

        Assert.That(saved.Sets, Is.EqualTo(new[] { P(10) }));
    }

    [Test]
    public void Live_and_drained_a_position_is_saved_as_it_is_set()
    {
        var (gate, saved, indexer) = Build();
        indexer.WritesSynchronously = true;

        gate.Set(P(10));
        gate.Set(P(11));

        Assert.That(saved.Sets, Is.EqualTo(new[] { P(10), P(11) }), "the document was durable before its position was set");
    }

    [Test]
    public void Live_but_still_holding_documents_a_position_waits_for_the_drain()
    {
        var (gate, saved, indexer) = Build();
        gate.Set(P(10));                  // catching up
        indexer.WritesSynchronously = true;
        indexer.PendingWrites = 3;        // the hand-over flush failed: three documents are still held

        gate.Set(P(11));                  // a live event, written straight through
        Assert.That(saved.Sets, Is.Empty, "the held documents belong to earlier positions: nothing may pass them");

        indexer.Begin();
        gate.Set(P(12));                  // another live event while the drain is sending
        indexer.PendingWrites = 0;
        indexer.EndClean();

        Assert.That(saved.Sets, Is.EqualTo(new[] { P(12) }), "drained: everything staged was written straight through");
        gate.Set(P(13));
        Assert.That(saved.Sets, Is.EqualTo(new[] { P(12), P(13) }));
    }

    [Test]
    public void A_drain_ending_never_puts_an_older_position_back()
    {
        var (gate, saved, indexer) = Build();
        gate.Set(P(10));
        indexer.WritesSynchronously = true;

        indexer.Begin();                  // a pass covering 10 is sending…
        gate.Set(P(20));                  // …and a live position is saved meanwhile
        indexer.EndClean();

        Assert.That(saved.Sets, Is.EqualTo(new[] { P(20) }));
    }

    [Test]
    public void Reads_go_to_the_repository_it_guards()
    {
        var (gate, saved, _) = Build();
        saved.Set(P(7));

        Assert.Multiple(() =>
        {
            Assert.That(gate.Get(), Is.EqualTo(P(7)));
            Assert.That(gate.TryGet(out var position) && position == P(7), Is.True);
            Assert.That(gate.PositionEventType, Is.EqualTo("PositionSaved"));
        });
    }
}
