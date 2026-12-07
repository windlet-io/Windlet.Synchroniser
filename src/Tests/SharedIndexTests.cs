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
        public IReadOnlyList<Note> Everywhere(string text) =>
            FindEverywhere(q => q.Term(t => t.Field("text.keyword").Value(text)), n => n.Text == text, 100);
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
    public void A_search_of_every_partition_sees_every_buffer_and_the_buffer_is_the_newer_truth()
    {
        using var repo = new NoteRepo(_es.Client, Buffered, _log);
        repo.Index(N("a1", "hello"), Alice);
        repo.Index(N("b1", "hello"), Bob);
        repo.FlushAllTenants();
        repo.Index(N("b2", "hello"), Bob);   // buffered only, as a catch-up holds an account
        repo.Index(N("a1", "bye"), Alice);   // buffered: Elasticsearch's "hello" is no longer so

        Assert.That(repo.Everywhere("hello").Select(n => $"{n.Partition}:{n.Id}").OrderBy(i => i), Is.EqualTo(new[] { "bob:b1", "bob:b2" }));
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
    public void The_index_is_created_with_its_types_mapped_and_no_type_guessed_from_a_first_value()
    {
        using var repo = new NoteRepo(_es.Client, 0, _log);
        repo.Index(N("x", "2026-10-23"), Alice);

        var mappings = _es.CreatedWith[NotesIndex]!["mappings"]!;
        Assert.That((mappings["date_detection"]?.GetValue<bool>(), mappings["numeric_detection"]?.GetValue<bool>()), Is.EqualTo(((bool?)false, (bool?)false)),
            "a text that reads as a date must not make its field a date for every partition");
    }

    [Test]
    public void The_platforms_documents_map_their_dates_and_numbers_by_their_types()
    {
        using var repo = new Platform.PlatformDocumentRepo(_es.Client, "windlet-platform", 0, _log);
        repo.Index(new Platform.Model.PlatformDoc { Id = "x", DocType = "Account" }, Alice);

        var properties = _es.CreatedWith["windlet-platform"]!["mappings"]!["properties"]!;
        Assert.That((properties["createdAt"]?["type"]?.GetValue<string>(), properties["pricePerSecond"]?["type"]?.GetValue<string>(), properties["attempt"]?["type"]?.GetValue<string>(), properties["message"]),
            Is.EqualTo(((string?)"date", (string?)"double", (string?)"long", (System.Text.Json.Nodes.JsonNode?)null)),
            "a price is a double from its first value on (a whole first price would map a long and cut every later one); a text is left to text and keyword");
    }

    [Test]
    public void A_read_Elasticsearch_did_not_answer_fails_the_event_never_reads_as_absent()
    {
        using var repo = new NoteRepo(_es.Client, 0, _log);
        repo.Index(N("x", "held"), Alice);
        _es.Down = true;

        Assert.That(() => repo.TryGet("x", Alice, out _), Throws.InstanceOf<StoreUnavailableException>(),
            "a fold that read 'not there' would log a gap and drop the event, or make the document again from nothing");
        Assert.That(() => repo.TryGetMany(["x"], Alice, out _), Throws.InstanceOf<StoreUnavailableException>());
        _es.Down = false;
        Assert.That(repo.TryGet("missing", Alice, out _), Is.False, "a document Elasticsearch says it does not hold is absent");
    }

    [Test]
    public void A_registrations_device_code_never_reaches_a_log_line_or_an_exception_when_Elasticsearch_fails()
    {
        const string deviceCode = "DEVICE-CODE-123";
        var platform = Platform.SynchroniserService.PlatformTenantId;
        var registration = new Platform.Model.PlatformDoc { Id = deviceCode, DocType = "Registration" };

        using (var live = new Platform.PlatformDocumentRepo(_es.Client, "windlet-platform", 0, _log))
        {
            live.Index(new Platform.Model.PlatformDoc { Id = "warm", DocType = "Registration" }, platform);   // the index exists: the failure is the write's own
            _es.FailNextWrites = 1;
            var failure = Assert.Catch<InvalidOperationException>(() => live.Index(registration, platform))!;
            Assert.That(failure.ToString(), Does.Not.Contain(deviceCode));
        }

        // A registration waits for the head (Windlet.Ui#28): the hand-over's flush is the one that sends it.
        foreach (var status in new[] { 400, 429 })
            using (var buffered = new Platform.PlatformDocumentRepo(_es.Client, "windlet-platform", Buffered, _log))
            {
                _es.BulkItemStatus[$"{platform}:{deviceCode}"] = status;
                buffered.Index(registration, platform);
                buffered.WithNoDelay();
                _es.BulkItemStatus.Clear();
            }

        Assert.That(_log.Errors, Is.Not.Empty, "the failures were logged");
        Assert.That(_log.ToString(), Does.Not.Contain(deviceCode));
    }

    [Test]
    public void A_bulk_refused_as_a_whole_is_sent_again_one_write_at_a_time_and_only_the_one_it_cannot_take_is_dropped()
    {
        var tooLong = "SECRET" + new string('x', 600);   // an id over 512 bytes: Elasticsearch refuses the whole bulk, naming it
        using var repo = new Platform.PlatformDocumentRepo(_es.Client, "windlet-platform", Buffered, _log);
        repo.Index(new Platform.Model.PlatformDoc { Id = "r-1", DocType = "Registration" }, Platform.SynchroniserService.PlatformTenantId);
        repo.Index(new Platform.Model.PlatformDoc { Id = tooLong, DocType = "Registration" }, Platform.SynchroniserService.PlatformTenantId);
        repo.Index(new Platform.Model.PlatformDoc { Id = "DEVICE'CODE-TAIL", DocType = "Registration" }, Platform.SynchroniserService.PlatformTenantId);
        _es.BulkItemStatus[$"{Platform.SynchroniserService.PlatformTenantId}:DEVICE'CODE-TAIL"] = 400;

        Assert.Multiple(() =>
        {
            repo.WithNoDelay();   // a registration waits for the head (Windlet.Ui#28): the hand-over's flush sends it
            Assert.That(repo.PendingWrites, Is.Zero, "what can never land is dropped: the buffer drains and the checkpoint moves");
            Assert.That(repo.FlushAllTenants(), Is.True);
            Assert.That(_es.Has("windlet-platform", $"{Platform.SynchroniserService.PlatformTenantId}:r-1"), Is.True, "the good write lands");
            Assert.That(_log.ToString(), Does.Not.Contain("SECRET").And.Not.Contain("CODE-TAIL"), "no id, however it is quoted, in a log line");
        });
    }

    [Test]
    public void Elasticsearchs_words_about_several_documents_name_none_of_the_platforms_whatever_their_order()
    {
        var platform = Platform.SynchroniserService.PlatformTenantId;
        using var repo = new Platform.PlatformDocumentRepo(_es.Client, "windlet-platform", Buffered, _log);
        var quoted = $"{platform}:DEVICE'CODE-TAIL";
        foreach (var other in new[] { $"{platform}:0", $"{platform}:x", "alice:a-1" })
        foreach (var ids in new[] { new[] { other, quoted }, new[] { quoted, other } })
        {
            var scrubbed = repo.ScrubAll($"failed: id '{quoted}' bad", ids)!;
            Assert.That(scrubbed, Does.Not.Contain("CODE-TAIL").And.Contain(Platform.PlatformDocumentRepo.Redacted(quoted)), string.Join(", ", ids));
        }
    }

    [Test]
    public void Ids_that_overlap_each_others_digests_are_each_replaced_by_their_own()
    {
        var platform = Platform.SynchroniserService.PlatformTenantId;
        using var repo = new Platform.PlatformDocumentRepo(_es.Client, "windlet-platform", Buffered, _log);
        string[] ids = [$"{platform}:sha", $"{platform}:sha256:ZZZZZZZZZZZZZZZZZZZZZZ", $"{platform}:AB", $"{platform}:ABC"];

        var scrubbed = repo.ScrubAll(string.Join(" and ", ids.Select(i => $"id '{i}'")), ids)!;
        Assert.That(scrubbed, Is.EqualTo(string.Join(" and ", ids.Select(i => $"id '{Platform.PlatformDocumentRepo.Redacted(i)}'"))));
    }

    [Test]
    public void A_bulk_too_large_as_a_whole_is_sent_write_by_write_and_a_write_too_large_alone_is_dropped()
    {
        using var repo = new NoteRepo(_es.Client, Buffered, _log);
        repo.Index(N("a", "one"), Alice);
        repo.Index(N("b", "two"), Alice);
        _es.BulkStatus = 413;

        Assert.That((repo.FlushAllTenants(), repo.PendingWrites), Is.EqualTo((true, 0)), "a request that can never pass as it is never holds the buffer and the checkpoint");
        Assert.That(_log.Errors.Count(e => e.Contains("sending each on its own")), Is.EqualTo(1));
        _es.BulkStatus = null;
    }

    [Test]
    public void A_search_or_a_forgetting_before_the_index_exists_finds_nothing_and_waits_for_nothing()
    {
        using var repo = new NoteRepo(_es.Client, Buffered, _log);
        repo.Index(N("a", "hello"), Alice);   // buffered: the index is made on the tenant's first use, then removed behind the repo
        _es.Client.Indices.Delete(NotesIndex);

        Assert.That(repo.WithText(Alice, "hello").Select(n => n.Id), Is.EqualTo(new[] { "a" }), "the buffer is the whole answer");
        Assert.That(() => repo.DeleteIndex(Bob), Throws.Nothing);
    }

    [Test]
    public void A_document_a_bulk_answered_404_for_is_held_never_dropped()
    {
        using var repo = new NoteRepo(_es.Client, Buffered, _log);
        repo.Index(N("x", "held"), Alice);
        _es.BulkItemStatus["alice:x"] = 404;

        Assert.That((repo.FlushAllTenants(), repo.PendingWrites), Is.EqualTo((false, 1)), "a 404 may pass: dropping it would let the checkpoint pass an event that never landed");
        _es.BulkItemStatus.Clear();
        Assert.That((repo.FlushAllTenants(), _es.Has(NotesIndex, "alice:x")), Is.EqualTo((true, true)));
    }

    [Test]
    public void A_document_that_cannot_carry_its_partition_cannot_share_an_index()
    {
        Assert.That(() => new UnpartitionedRepo(_es.Client), Throws.ArgumentException);
    }
}
