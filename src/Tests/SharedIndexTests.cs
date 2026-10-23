using Elastic.Clients.Elasticsearch;
using Windlet.Synchroniser.Contracts;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

/// <summary>
/// The store laid out as Windlet lays it (<see cref="Partitioning.SharedIndex"/>): ONE index for every partition, each document
/// carrying its partition and stored under `{partition}:{id}`, every search and every forgetting held to one partition. The
/// buffer's contract (DocumentRepoTests) is the same either way; these say what sharing the index adds.
/// </summary>
public class SharedIndexTests
{
    private const string NotesIndex = "shared-notes";
    private const string Alice = "alice";
    private const string Bob = "bob";
    private const int Buffered = 3_600_000;

    public class Note : IPartitionedDocument
    {
        public string Id { get; set; } = "";
        public string? Partition { get; set; }
        public string? Text { get; set; }
    }

    private sealed class NoteRepo(ElasticsearchClient client, int interval, RecordingLogger log)
        : DocumentRepo<Note>(client, NotesIndex, interval, log, Partitioning.SharedIndex)
    {
        public IReadOnlyList<Note> WithText(string partition, string text) =>
            Find(partition, q => q.Term(t => t.Field("text.keyword").Value(text)), n => n.Text == text, 100);
    }

    private sealed class Unpartitioned : IDocument { public string Id { get; set; } = ""; }

    private sealed class UnpartitionedRepo(ElasticsearchClient client)
        : DocumentRepo<Unpartitioned>(client, NotesIndex, 0, new RecordingLogger(), Partitioning.SharedIndex);

    private FakeElasticsearch _es = null!;
    private RecordingLogger _log = null!;

    [SetUp]
    public void Start()
    {
        _es = new FakeElasticsearch();
        _log = new RecordingLogger();
    }

    [TearDown]
    public void Stop()
    {
        _es.Dispose();
        Assert.That(_es.Faults, Is.Empty, "the fake Elasticsearch could not make sense of a request: the test proved nothing");
    }

    private static Note N(string id, string text) => new() { Id = id, Text = text };

    [TestCase(0, TestName = "Two_partitions_holding_the_same_id_never_meet_live")]
    [TestCase(Buffered, TestName = "Two_partitions_holding_the_same_id_never_meet_through_a_flush")]
    public void Two_partitions_holding_the_same_id_never_meet(int interval)
    {
        using var repo = new NoteRepo(_es.Client, interval, _log);
        repo.Index(N("x", "alice's"), Alice);
        repo.Index(N("x", "bob's"), Bob);
        repo.WithNoDelay();

        Assert.Multiple(() =>
        {
            Assert.That(_es.IndicesHolding("alice:x").Concat(_es.IndicesHolding("bob:x")), Is.EqualTo(new[] { NotesIndex, NotesIndex }), "one index, each under its partition's id");
            Assert.That(_es.Count(NotesIndex), Is.EqualTo(2));
            Assert.That(_es.Source(NotesIndex, "alice:x")!["partition"]!.GetValue<string>(), Is.EqualTo(Alice), "the document says whose it is: a reader filters on it");
            Assert.That(repo.TryGet("x", Alice, out var a) ? a.Text : null, Is.EqualTo("alice's"));
            Assert.That(repo.TryGet("x", Bob, out var b) ? b.Text : null, Is.EqualTo("bob's"));
            Assert.That(repo.TryGet("x", "carol", out _), Is.False, "another partition's document is never read for this one");
        });
    }

    [Test]
    public void A_search_is_held_to_its_partition_in_the_buffer_and_in_Elasticsearch()
    {
        using var repo = new NoteRepo(_es.Client, Buffered, _log);
        repo.Index(N("a1", "hello"), Alice);
        repo.Index(N("b1", "hello"), Bob);
        repo.FlushAllTenants();
        repo.Index(N("a2", "hello"), Alice);   // buffered only

        Assert.That(repo.WithText(Alice, "hello").Select(n => n.Id).OrderBy(i => i), Is.EqualTo(new[] { "a1", "a2" }), "Bob's hit in the same index is not Alice's");
    }

    [Test]
    public void A_removal_takes_the_partitions_document_and_leaves_the_other_partitions_with_the_same_id()
    {
        using var repo = new NoteRepo(_es.Client, 0, _log);
        repo.Index(N("x", "alice's"), Alice);
        repo.Index(N("x", "bob's"), Bob);
        repo.Remove("x", Alice);

        Assert.That((_es.Has(NotesIndex, "alice:x"), _es.Has(NotesIndex, "bob:x")), Is.EqualTo((false, true)));
    }

    [Test]
    public void Forgetting_a_tenant_deletes_its_partition_and_keeps_the_index_for_the_others()
    {
        using var repo = new NoteRepo(_es.Client, Buffered, _log);
        repo.Index(N("a1", "x"), Alice);
        repo.Index(N("b1", "x"), Bob);
        repo.FlushAllTenants();
        repo.Index(N("a2", "x"), Alice);   // buffered: forgotten with the rest

        repo.DeleteIndex(Alice);
        repo.WithNoDelay();

        Assert.Multiple(() =>
        {
            Assert.That((_es.Has(NotesIndex, "alice:a1"), _es.Has(NotesIndex, "alice:a2"), _es.Has(NotesIndex, "bob:b1")), Is.EqualTo((false, false, true)));
            Assert.That(_es.RequestsTo("DELETE", "/" + NotesIndex), Is.Zero, "the shared index is never deleted for one tenant");
        });
    }

    [Test]
    public void A_document_that_cannot_carry_its_partition_cannot_share_an_index()
    {
        Assert.That(() => new UnpartitionedRepo(_es.Client), Throws.ArgumentException);
    }
}
