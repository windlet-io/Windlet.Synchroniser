using Windlet.Synchroniser.Contracts;
using Windlet.Synchroniser.Core;
using Elastic.Clients.Elasticsearch;
using Microsoft.Extensions.Logging.Abstractions;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

/// <summary>
/// The store's contract, on the real <see cref="DocumentRepo{T}"/> over a fake Elasticsearch: while the subscription
/// catches up a projection must fold exactly as it does live. So a read sees the projection's own buffered writes,
/// nobody shares an instance with the buffer, a flush Elasticsearch did not acknowledge keeps its documents, and a
/// clean pass is announced (it is what the checkpoint waits for).
/// </summary>
public class DocumentRepoTests
{
    private const string Tenant = "TENANT-001";
    private const string TenantIndex = "tenant-001-notes";
    // Long enough that the flush timer never fires in a test: every flush here is explicit.
    private const int Buffered = 3_600_000;

    public class Note : IDocument
    {
        public string Id { get; set; } = "";
        public string? Text { get; set; }
        public string? Shelf { get; set; }
        public Dictionary<string, string>? Tags { get; set; }
    }

    // A repo that routes a shelved note to the shelf's own index, like the Analysing repo routes by region.
    private sealed class NoteRepo(ElasticsearchClient client, int interval, RecordingLogger log)
        : DocumentRepo<Note>(client, "notes", interval, log)
    {
        public string IndexOf(string? shelf) => shelf is null ? GetIndexName(Tenant) : $"{GetIndexName(Tenant)}-{shelf}";
        protected override string ResolveWriteIndex(Note doc, string? tenantId) =>
            doc.Shelf is null ? base.ResolveWriteIndex(doc, tenantId) : $"{GetIndexName(tenantId)}-{doc.Shelf}";

        public bool TryGetOnShelf(string id, string shelf, out Note? doc) => TryGetFrom(id, Tenant, IndexOf(shelf), out doc);
        public bool Buffered(string id, out Note? doc) => TryGetBuffered(id, Tenant, out doc);
        public void RemoveFromShelf(string id, string shelf) => RemoveFrom(id, Tenant, IndexOf(shelf));
        public IReadOnlyList<Note> WithText(string text, int size = 100) =>
            Find(Tenant, q => q.Term(t => t.Field("text.keyword").Value(text)), n => n.Text == text, size);
    }

    private FakeElasticsearch _es = null!;
    private NoteRepo _repo = null!;
    private RecordingLogger _log = null!;
    private int _cleanPasses;

    [SetUp]
    public void Start()
    {
        _es = new FakeElasticsearch();
        _log = new RecordingLogger();
        _repo = new NoteRepo(_es.Client, Buffered, _log);
        _cleanPasses = 0;
        _repo.FlushSucceeded += () => _cleanPasses++;
    }

    [TearDown]
    public void Stop()
    {
        if (TestContext.CurrentContext.Result.Outcome.Status == NUnit.Framework.Interfaces.TestStatus.Failed)
            TestContext.Out.WriteLine($"--- logged{Environment.NewLine}{_log}{Environment.NewLine}--- requests{Environment.NewLine}{string.Join(Environment.NewLine, _es.Requests)}{Environment.NewLine}--- faults{Environment.NewLine}{string.Join(Environment.NewLine, _es.Faults)}");
        _repo.Dispose();
        _es.Dispose();
        Assert.That(_es.Faults, Is.Empty, "the fake Elasticsearch could not make sense of a request: the test proved nothing");
    }

    private static Note N(string id, string text, string? shelf = null) => new() { Id = id, Text = text, Shelf = shelf };

    // ── a read sees the projection's own writes ──────────────────────────────

    [Test]
    public void A_buffered_write_is_read_back_before_it_reaches_Elasticsearch()
    {
        _repo.Index(N("a", "first"), Tenant);

        Assert.Multiple(() =>
        {
            Assert.That(_repo.TryGet("a", Tenant, out var read), Is.True);
            Assert.That(read!.Text, Is.EqualTo("first"));
            Assert.That(_es.Has(TenantIndex, "a"), Is.False, "catching up: the write is buffered, not sent");
            Assert.That(_repo.PendingWrites, Is.EqualTo(1));
        });
    }

    [Test]
    public void The_buffer_answers_before_Elasticsearch_for_a_document_both_hold()
    {
        _es.Seed(TenantIndex, "a", new { id = "a", text = "as of the last flush" });
        _repo.Index(N("a", "what the previous event wrote"), Tenant);

        _repo.TryGet("a", Tenant, out var read);

        Assert.That(read!.Text, Is.EqualTo("what the previous event wrote"),
            "a fold built on the state of the last flush loses what the previous event wrote");
    }

    [Test]
    public void A_buffered_delete_hides_the_document_Elasticsearch_still_holds()
    {
        _es.Seed(TenantIndex, "a", new { id = "a", text = "old" });

        _repo.Remove("a", Tenant);

        Assert.Multiple(() =>
        {
            Assert.That(_repo.TryGet("a", Tenant, out _), Is.False);
            Assert.That(_es.Has(TenantIndex, "a"), Is.True, "not deleted yet");
            Assert.That(_repo.FlushAllTenants(), Is.True);
            Assert.That(_es.Has(TenantIndex, "a"), Is.False);
        });
    }

    [Test]
    public void A_read_with_no_id_is_a_miss_not_a_crash()
    {
        Assert.Multiple(() =>
        {
            Assert.That(_repo.TryGet(null!, Tenant, out _), Is.False);
            Assert.That(_repo.TryGet(" ", Tenant, out _), Is.False);
        });
    }

    // ── nobody shares an instance with the buffer ────────────────────────────

    [Test]
    public void A_read_is_the_readers_own_copy()
    {
        _repo.Index(new Note { Id = "a", Text = "kept", Tags = new() { ["k"] = "v" } }, Tenant);

        _repo.TryGet("a", Tenant, out var first);
        first!.Text = "changed and never indexed";
        first.Tags!["k"] = "changed";
        _repo.TryGet("a", Tenant, out var second);

        Assert.Multiple(() =>
        {
            Assert.That(second!.Text, Is.EqualTo("kept"), "a handler that changes a document and abandons it has changed nothing");
            Assert.That(second.Tags!["k"], Is.EqualTo("v"));
            Assert.That(second, Is.Not.SameAs(first));
        });
    }

    [Test]
    public void What_is_flushed_is_the_document_as_it_was_when_it_was_indexed()
    {
        var note = N("a", "indexed like this");
        _repo.Index(note, Tenant);
        note.Text = "changed afterwards";

        _repo.FlushAllTenants();

        Assert.That(_es.Source(TenantIndex, "a")!["text"]!.GetValue<string>(), Is.EqualTo("indexed like this"),
            "live, the write had already gone out: catching up must be no different");
    }

    // ── flushing ─────────────────────────────────────────────────────────────

    [Test]
    public void A_flush_lands_the_buffer_and_announces_a_clean_pass()
    {
        _repo.Index(N("a", "one"), Tenant);
        _repo.Index(N("b", "two"), Tenant);

        var clean = _repo.FlushAllTenants();

        Assert.Multiple(() =>
        {
            Assert.That(clean, Is.True);
            Assert.That(_cleanPasses, Is.EqualTo(1));
            Assert.That(_repo.PendingWrites, Is.Zero);
            Assert.That(_es.Count(TenantIndex), Is.EqualTo(2));
            Assert.That(_repo.TryGet("a", Tenant, out var read) && read!.Text == "one", Is.True, "read back from Elasticsearch now");
        });
    }

    [TestCase(503, TestName = "A_flush_Elasticsearch_answered_503_keeps_every_document_and_announces_nothing")]
    [TestCase(429, TestName = "A_flush_Elasticsearch_throttled_keeps_every_document_and_announces_nothing")]
    [TestCase(403, TestName = "A_flush_whose_credential_Elasticsearch_did_not_take_keeps_every_document_and_announces_nothing")]
    [TestCase(404, TestName = "A_flush_a_gateway_answered_404_keeps_every_document_and_announces_nothing")]
    [TestCase(405, TestName = "A_flush_a_gateway_answered_405_keeps_every_document_and_announces_nothing")]
    public void A_flush_that_failed_as_a_whole(int status)
    {
        _repo.Index(N("a", "one"), Tenant);
        _repo.Remove("gone", Tenant);
        _es.BulkStatus = status;

        var clean = _repo.FlushAllTenants();

        Assert.Multiple(() =>
        {
            Assert.That(clean, Is.False);
            Assert.That(_cleanPasses, Is.Zero, "a checkpoint must never pass documents Elasticsearch did not acknowledge");
            Assert.That(_repo.PendingWrites, Is.EqualTo(2), "a failed request is not 'no errors': nothing in it is known to have landed");
            Assert.That(_repo.TryGet("a", Tenant, out _), Is.True, "still read first");
        });

        _es.BulkStatus = null;
        Assert.Multiple(() =>
        {
            Assert.That(_repo.FlushAllTenants(), Is.True, "sent again on the next pass");
            Assert.That(_es.Has(TenantIndex, "a"), Is.True);
            Assert.That(_repo.PendingWrites, Is.Zero);
            Assert.That(_cleanPasses, Is.EqualTo(1));
        });
    }

    [Test]
    public void A_flush_with_Elasticsearch_unreachable_keeps_every_document()
    {
        _repo.Index(N("a", "one"), Tenant);
        _es.Down = true;

        Assert.Multiple(() =>
        {
            Assert.That(_repo.FlushAllTenants(), Is.False);
            Assert.That(_repo.PendingWrites, Is.EqualTo(1));
            Assert.That(_cleanPasses, Is.Zero);
        });
    }

    [Test]
    public void A_document_Elasticsearch_could_not_take_yet_is_held_while_the_rest_lands()
    {
        _repo.Index(N("a", "one"), Tenant);
        _repo.Index(N("busy", "two"), Tenant);
        _es.BulkItemStatus["busy"] = 429;

        var clean = _repo.FlushAllTenants();

        Assert.Multiple(() =>
        {
            Assert.That(clean, Is.False);
            Assert.That(_cleanPasses, Is.Zero);
            Assert.That(_es.Has(TenantIndex, "a"), Is.True);
            Assert.That(_es.Has(TenantIndex, "busy"), Is.False);
            Assert.That(_repo.PendingWrites, Is.EqualTo(1), "held for the next pass");
            Assert.That(_repo.TryGet("busy", Tenant, out _), Is.True);
        });
    }

    [Test]
    public void A_document_Elasticsearch_refuses_is_dropped_and_does_not_hold_the_pass()
    {
        _repo.Index(N("a", "one"), Tenant);
        _repo.Index(N("refused", "a field the mapping cannot take"), Tenant);
        _es.BulkItemStatus["refused"] = 400;

        var clean = _repo.FlushAllTenants();

        Assert.Multiple(() =>
        {
            Assert.That(clean, Is.True, "sending it again can never succeed: it must not hold the checkpoint for good");
            Assert.That(_cleanPasses, Is.EqualTo(1));
            Assert.That(_es.Has(TenantIndex, "a"), Is.True);
            Assert.That(_repo.PendingWrites, Is.Zero);
            Assert.That(_repo.TryGet("refused", Tenant, out _), Is.False);
        });
    }

    [Test]
    public void A_large_buffer_is_flushed_in_batches()
    {
        for (var i = 0; i < 1_200; i++)
            _repo.Index(N($"n{i}", "x"), Tenant);

        _repo.FlushAllTenants();

        Assert.Multiple(() =>
        {
            Assert.That(_es.Count(TenantIndex), Is.EqualTo(1_200));
            Assert.That(_es.RequestsTo("POST", "/_bulk"), Is.EqualTo(3), "500 documents a request");
        });
    }

    // ── going live ───────────────────────────────────────────────────────────

    [Test]
    public void Going_live_flushes_the_buffer_and_then_writes_straight_through()
    {
        _repo.Index(N("a", "buffered"), Tenant);

        _repo.WithNoDelay();
        _repo.Index(N("b", "live"), Tenant);
        _repo.Remove("a", Tenant);
        _repo.Remove("a", Tenant);   // a replayed delete of a document already gone

        Assert.Multiple(() =>
        {
            Assert.That(_repo.WritesSynchronously, Is.True);
            Assert.That(_cleanPasses, Is.EqualTo(1), "the hand-over flush");
            Assert.That(_es.Has(TenantIndex, "b"), Is.True, "durable before the handler regains control");
            Assert.That(_es.Has(TenantIndex, "a"), Is.False);
            Assert.That(_repo.PendingWrites, Is.Zero);
        });
    }

    [Test]
    public void Going_live_while_the_flush_fails_keeps_the_buffer_until_Elasticsearch_takes_it()
    {
        _repo.Index(N("a", "buffered, older"), Tenant);
        _repo.Index(N("b", "buffered"), Tenant);
        _es.BulkStatus = 503;

        _repo.WithNoDelay();

        Assert.Multiple(() =>
        {
            Assert.That(_repo.PendingWrites, Is.EqualTo(2), "not stranded, not dropped: held");
            Assert.That(_repo.TryGet("b", Tenant, out var held) && held!.Text == "buffered", Is.True, "and still read first");
        });

        // A live event rewrites one of the held documents: the held copy is older, and must never land on top of it.
        _repo.Index(N("a", "live, newer"), Tenant);
        Assert.That(_repo.PendingWrites, Is.EqualTo(1), "superseded by the live write");

        _es.BulkStatus = null;
        Assert.Multiple(() =>
        {
            Assert.That(_repo.FlushAllTenants(), Is.True, "the drain");
            Assert.That(_es.Source(TenantIndex, "a")!["text"]!.GetValue<string>(), Is.EqualTo("live, newer"));
            Assert.That(_es.Has(TenantIndex, "b"), Is.True);
            Assert.That(_repo.PendingWrites, Is.Zero);
        });
    }

    [Test]
    public void A_live_bulk_that_partly_failed_still_supersedes_the_held_copies_it_did_write()
    {
        _repo.Index(N("a", "held, older"), Tenant);
        _repo.Index(N("b", "held, older"), Tenant);
        _es.BulkStatus = 503;
        _repo.WithNoDelay();                       // both held
        _es.BulkStatus = null;
        _es.BulkItemStatus["b"] = 429;

        Assert.That(() => _repo.IndexMany([N("a", "live, newer"), N("b", "live, newer")], Tenant), Throws.InstanceOf<InvalidOperationException>(),
            "one of the two did not land: the event fails");
        Assert.Multiple(() =>
        {
            Assert.That(_es.Source(TenantIndex, "a")!["text"]!.GetValue<string>(), Is.EqualTo("live, newer"));
            Assert.That(_repo.PendingWrites, Is.EqualTo(1), "a's held copy is superseded by the write that landed; b's stays");
        });

        _es.BulkItemStatus.Clear();
        _repo.FlushAllTenants();                   // the drain
        Assert.That(_es.Source(TenantIndex, "a")!["text"]!.GetValue<string>(), Is.EqualTo("live, newer"),
            "the drain must never put the older held copy back over the write that landed");
    }

    [Test]
    public void A_named_index_delete_Elasticsearch_did_not_take_fails_the_event_and_keeps_the_buffered_copy()
    {
        _repo.Index(N("a", "x", shelf: "emea"), Tenant);
        _es.Down = true;

        Assert.That(() => _repo.RemoveFromShelf("a", "emea"), Throws.InstanceOf<InvalidOperationException>());
        Assert.That(_repo.PendingWrites, Is.EqualTo(1), "dropped anyway, the stored copy would stay with nothing left to remove it");
    }

    [Test]
    public void A_search_Elasticsearch_did_not_answer_fails_the_event()
    {
        _repo.Index(N("a", "wanted"), Tenant);
        _es.Down = true;

        Assert.That(() => _repo.WithText("wanted"), Throws.InstanceOf<InvalidOperationException>(), "half an answer would read as 'these are all'");
    }

    [Test]
    public void A_live_write_Elasticsearch_does_not_take_fails_the_event()
    {
        _repo.WithNoDelay();
        _es.Down = true;

        Assert.That(() => _repo.Index(N("a", "x"), Tenant), Throws.InstanceOf<InvalidOperationException>());
    }

    // ── a document routed to its own index ───────────────────────────────────

    [Test]
    public void A_document_routed_to_its_own_index_is_flushed_there_and_read_back_from_there()
    {
        _repo.Index(N("a", "shelved", shelf: "emea"), Tenant);

        Assert.That(_repo.TryGetOnShelf("a", "emea", out var buffered) && buffered!.Text == "shelved", Is.True, "from the buffer");
        _repo.FlushAllTenants();

        Assert.Multiple(() =>
        {
            Assert.That(_es.IndicesHolding("a"), Is.EqualTo(new[] { _repo.IndexOf("emea") }));
            Assert.That(_repo.TryGetOnShelf("a", "emea", out var stored) && stored!.Text == "shelved", Is.True, "from its index");
            Assert.That(_repo.TryGetOnShelf("a", "apac", out _), Is.False);
        });
    }

    [Test]
    public void Removing_from_a_named_index_takes_the_buffered_copy_bound_for_it_and_leaves_one_bound_elsewhere()
    {
        // Archived while still buffered: the next flush must not bring it back.
        _repo.Index(N("archived", "x", shelf: "emea"), Tenant);
        _repo.RemoveFromShelf("archived", "emea");

        // Moved: the old home's copy goes, the buffered copy bound for the new home stays.
        _es.Seed(_repo.IndexOf("emea"), "moved", new { id = "moved", text = "old home", shelf = "emea" });
        _repo.Index(N("moved", "new home", shelf: "apac"), Tenant);
        _repo.RemoveFromShelf("moved", "emea");

        _repo.FlushAllTenants();

        Assert.Multiple(() =>
        {
            Assert.That(_es.IndicesHolding("archived"), Is.Empty);
            Assert.That(_es.IndicesHolding("moved"), Is.EqualTo(new[] { _repo.IndexOf("apac") }));
        });
    }

    [Test]
    public void The_buffer_says_what_it_holds_without_asking_Elasticsearch()
    {
        _es.Seed(TenantIndex, "stored", new { id = "stored", text = "x" });
        _repo.Index(N("pending", "x"), Tenant);
        _repo.Remove("deleted", Tenant);
        var gets = _es.RequestsTo("GET", "/_doc/stored");

        Assert.Multiple(() =>
        {
            Assert.That(_repo.Buffered("pending", out var pending) && pending is not null, Is.True, "a pending write");
            Assert.That(_repo.Buffered("deleted", out var deleted) && deleted is null, Is.True, "a pending delete");
            Assert.That(_repo.Buffered("stored", out _), Is.False, "nothing buffered: Elasticsearch is the answer");
            Assert.That(_es.RequestsTo("GET", "/_doc/stored"), Is.EqualTo(gets));
        });
    }

    // ── a search ─────────────────────────────────────────────────────────────

    [Test]
    public void A_search_sees_the_buffer_and_never_a_copy_the_buffer_has_replaced()
    {
        _es.Seed(TenantIndex, "kept", new { id = "kept", text = "wanted" });
        _es.Seed(TenantIndex, "rewritten", new { id = "rewritten", text = "wanted" });
        _es.Seed(TenantIndex, "deleted", new { id = "deleted", text = "wanted" });
        _es.Seed(TenantIndex, "other", new { id = "other", text = "not wanted" });
        _repo.Index(N("rewritten", "no longer wanted"), Tenant);   // the stored copy still matches: it must not come back
        _repo.Remove("deleted", Tenant);
        _repo.Index(N("new", "wanted"), Tenant);                   // not in Elasticsearch yet

        var found = _repo.WithText("wanted").Select(n => n.Id).OrderBy(id => id, StringComparer.Ordinal).ToList();

        Assert.That(found, Is.EqualTo(new[] { "kept", "new" }));
    }

    [Test]
    public void A_search_leaves_the_buffered_ids_out_of_the_query_so_its_size_counts_only_what_Elasticsearch_answers_for()
    {
        _es.Seed(TenantIndex, "a-shadowed", new { id = "a-shadowed", text = "wanted" });
        _es.Seed(TenantIndex, "b-kept", new { id = "b-kept", text = "wanted" });
        _repo.Index(N("a-shadowed", "no longer wanted"), Tenant);

        var found = _repo.WithText("wanted", size: 1);

        Assert.That(found.Select(n => n.Id), Is.EqualTo(new[] { "b-kept" }),
            "with the shadowed id still in the query, the one hit Elasticsearch may answer with is the one thrown away");
    }

    [Test]
    public void A_search_when_live_is_the_plain_query()
    {
        _repo.WithNoDelay();
        _repo.Index(N("a", "wanted"), Tenant);
        _repo.Index(N("b", "not wanted"), Tenant);

        Assert.That(_repo.WithText("wanted").Select(n => n.Id), Is.EqualTo(new[] { "a" }));
    }
}
