using System.Text;
using Contracts.Events.Accounting;
using Contracts.Events.Composing;
using Contracts.Events.Rendering;
using Core;
using Elastic.Clients.Elasticsearch;
using EventStore.PositionRepository.Gprc;
using KurrentDB.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Synchroniser;
using Synchroniser.Platform;
using Synchroniser.Platform.Model;
using Tests.Fakes;

namespace Tests;

public enum Store { Fake, LocalElasticsearch }

/// <summary>
/// Catching up folds exactly as live does. The platform projection folds on what it FINDS — an archive dates every asset
/// of the project, a new render dates the earlier render of its production, closing an account archives and dates
/// everything the account holds — and while the subscription catches up the previous events' writes are still in the
/// write buffer. CatchUpFrom is 0, so EVERY start is a catch-up, replayed over the index the previous start left. These
/// run the REAL service over the REAL repo in every shape a history can arrive in: live, buffered and flushed at the
/// hand-over, buffered with a flush in the middle, and replayed over the last index.
///
/// Twice: over the fake Elasticsearch (always — CI has no cluster) and over the testbed's own Elasticsearch, end to end,
/// wherever one answers on this machine (the host's own settings and client; skipped where none does). There each test
/// gets a throwaway index of its own, created WITHOUT a replica — a single node can never place one, and an unplaceable
/// replica still counts against the node's shard limit — and deleted when the test ends.
/// </summary>
[TestFixture(Store.Fake)]
[TestFixture(Store.LocalElasticsearch)]
public class CatchUpFoldTests(Store store)
{
    private const string Tenant = "e2e0ca7c-5eed-4c0d-9f01-0000000000a1";
    private const string Project = "208bb13f-c8a0-4b2c-a4b9-06dc68d1f2fa";
    private const string Production = "5f1c2d3e-4a5b-4c6d-8e7f-9a0b1c2d3e4f";
    private const string First = "asset://capture/40e8efe2-57fb-487b-9b9c-2d46f7e8c873";
    private const string Second = "asset://capture/51f9f0f3-68ac-4c8c-8cad-3e57f8f9d984";
    private const string OtherProject = "319cc24f-d9d1-4d3c-b5ca-17ed79e2e30b";
    private const string OtherProjectsAsset = "asset://capture/62a0a1a4-79bd-4d9d-9dbe-4f68a9a0e095";
    private const string EarlierRender = "asset://render/cccccccc-0000-4000-8000-000000000001";
    private const string NewerRender = "asset://render/cccccccc-0000-4000-8000-000000000002";
    private static readonly DateTime T0 = new(2026, 9, 8, 12, 0, 0, DateTimeKind.Utc);
    private const int Buffered = 3_600_000;   // the flush timer never fires: every flush is explicit

    public enum Arrival { Live, CaughtUpInOneFlush, CaughtUpWithAFlushInTheMiddle }

    private FakeElasticsearch? _fake;
    private ElasticsearchClient _client = null!;
    private string? _indexName;   // the repo's index name: the tenant's index is {Tenant}-{_indexName}
    private string Index => $"{Tenant}-{_indexName}";

    [SetUp]
    public void Start()
    {
        if (store == Store.Fake)
        {
            _fake = new FakeElasticsearch();
            _client = _fake.Client;
            _indexName = "platform-dev";
            return;
        }

        var settings = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("appsettings.dev.json", optional: true)
            .AddEnvironmentVariables()
            .Build().Get<Contracts.Settings>() ?? new Contracts.Settings();
        if (!Uri.TryCreate(settings.ElasticSearch_Link, UriKind.Absolute, out var link) || !link.IsLoopback)
            Assert.Ignore($"these cases run only against an Elasticsearch on this machine, and ElasticSearch_Link is '{settings.ElasticSearch_Link}'");
        _client = WorkerGrpc.CreateElasticClient(settings);
        if (!_client.Ping().IsValidResponse)
            Assert.Ignore($"no Elasticsearch answers at {link}: these cases run where the testbed is up");

        _indexName = $"platform-e2e-{Guid.NewGuid():N}";
        var created = _client.Indices.Create(Index, c => c.Settings(s => s.NumberOfReplicas(0)));
        Assert.That(created.IsValidResponse, Is.True, created.DebugInformation);
    }

    [TearDown]
    public void Stop()
    {
        if (_fake is not null)
        {
            _fake.Dispose();
            Assert.That(_fake.Faults, Is.Empty, "the fake Elasticsearch could not make sense of a request: the test proved nothing");
            return;
        }
        if (_indexName is null) return;
        var deleted = _client.Indices.Delete(Index);
        Assert.That(deleted.IsValidResponse, Is.True, $"the throwaway index {Index} was left behind: {deleted.DebugInformation}");
        // The platform partition's index too (the command histories land there): left behind once per run, it filled the
        // testbed's Elasticsearch to its thousand-shard limit (2026-10-18).
        var platform = _client.Indices.Delete($"{SynchroniserService.PlatformTenantId}-{_indexName}");
        Assert.That(platform.IsValidResponse || platform.ApiCallDetails?.HttpStatusCode == 404, Is.True, $"the platform's throwaway index was left behind: {platform.DebugInformation}");
    }

    /// <summary>The projection as the host builds it: the real repo under the real service, live or catching up.</summary>
    private sealed class Projector : IDisposable
    {
        public PlatformDocumentRepo Repo { get; }
        public SynchroniserService Service { get; }

        public Projector(ElasticsearchClient client, string indexName, bool live, IPositionRepository? positions = null)
        {
            Repo = new PlatformDocumentRepo(client, indexName, live ? 0 : Buffered, NullLogger.Instance);
            Service = new SynchroniserService(Repo, new FakePublisher(),
                new SyncroniserParams<PlatformDoc>(new object(), Repo, (object?)positions ?? new object(), new object(), "Synchroniser.Platform", 0),
                NullLogger.Instance);
        }

        public void Send(object evt, string correlationId, DateTime at)
        {
            var (data, metadata) = Events.Of(evt, correlationId, Tenant, at);
            Service.ProcessEventAppeared(evt.GetType().Name, data, metadata);
        }

        public void Dispose() => Repo.Dispose();
    }

    private Projector Projection(bool live, IPositionRepository? positions = null) => new(_client, _indexName!, live, positions);

    /// <summary>What Elasticsearch holds for an id (a real-time GET: no refresh needed).</summary>
    private PlatformDoc? Stored(string id)
    {
        var response = _client.Get<PlatformDoc>(id, g => g.Index(Index));
        return response.Found ? response.Source : null;
    }

    private static UploadRequestedV1 Upload(string asset, DateTime at) => new()
    {
        AssetId = asset, Kind = "capture", ContentType = "video/webm", Bytes = 10, StorageKey = $"{Tenant}/{Project}/capture/{asset[^8..]}",
        UploadUrl = "u", UploadUrlExpiresAt = at.AddHours(1), RequestedAt = at
    };

    private static AssetUploadedV1 Uploaded(string asset, DateTime at) => new() { AssetId = asset, ContentType = "video/webm", Bytes = 10, ReadyAt = at };

    // ── an archive dates every asset of the project ──────────────────────────

    [TestCase(Arrival.Live)]
    [TestCase(Arrival.CaughtUpInOneFlush)]
    [TestCase(Arrival.CaughtUpWithAFlushInTheMiddle)]
    public void An_archive_dates_every_asset_of_the_project_however_the_history_arrives(Arrival arrival)
    {
        var archived = T0.AddMinutes(10);
        using var p = Projection(live: arrival == Arrival.Live);

        p.Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Ledgerline", Purpose = "demo", StartedAt = T0 }, Project, T0);
        p.Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Getting started", Purpose = "tutorial", StartedAt = T0 }, Production, T0);
        p.Send(Upload(First, T0.AddMinutes(1)), Project, T0.AddMinutes(1));
        if (arrival == Arrival.CaughtUpWithAFlushInTheMiddle)
            Assert.That(p.Repo.FlushAllTenants(), Is.True);   // Elasticsearch now holds the first recording PENDING…
        p.Send(Uploaded(First, T0.AddMinutes(2)), Project, T0.AddMinutes(2));   // …and the buffer holds it ready
        p.Send(Upload(Second, T0.AddMinutes(3)), Project, T0.AddMinutes(3));
        p.Send(Uploaded(Second, T0.AddMinutes(4)), Project, T0.AddMinutes(4));    // never flushed before the archive
        p.Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Another", Purpose = "demo", StartedAt = T0.AddMinutes(5) }, OtherProject, T0.AddMinutes(5));
        p.Send(Upload(OtherProjectsAsset, T0.AddMinutes(5)), OtherProject, T0.AddMinutes(5));
        p.Send(new ProjectArchivedV1 { ArchivedAt = archived }, Project, archived);
        if (arrival != Arrival.Live)
            p.Repo.WithNoDelay();   // caught up: the hand-over flush

        var expires = archived.Add(SynchroniserService.ArchivedAssetRetention);
        Assert.Multiple(() =>
        {
            Assert.That(Stored(Project)!.Status, Is.EqualTo("archived"));
            foreach (var asset in new[] { First, Second })
            {
                Assert.That(Stored(asset)!.Status, Is.EqualTo("ready"), $"{asset}: the archive must not write the last flush's copy back over what the previous events folded");
                Assert.That(Stored(asset)!.ExpiresAt, Is.EqualTo(expires), $"{asset}: every asset of an archived project is dated for the janitor, flushed yet or not");
            }
            Assert.That(Stored(Production)!.ExpiresAt, Is.Null, "the project's ASSETS are dated: its production is a document of another kind with the same project id");
            Assert.That(Stored(OtherProjectsAsset)!.ExpiresAt, Is.Null, "an asset of the account's other project is not this archive's");
            Assert.That(p.Repo.PendingWrites, Is.Zero);
        });
    }

    // ── a new render dates the earlier render of its production ──────────────

    private static void Render(Projector p, string asset, string stream, DateTime requested, DateTime completed, bool flushBeforeItCompletes = false)
    {
        p.Send(new RenderRequestedV1
        {
            TenantId = Tenant, ProjectId = Project, ProductionId = Production, AssetId = asset, FootageAssetId = First, Preset = "clean",
            StorageKey = $"{Tenant}/{Project}/render/{stream}", RequestedAt = requested
        }, stream, requested);
        if (flushBeforeItCompletes)
            Assert.That(p.Repo.FlushAllTenants(), Is.True);
        p.Send(new RenderCompletedV1 { AssetId = asset, ContentType = "video/mp4", Bytes = 1234, DurationSeconds = 12, CompletedAt = completed }, stream, completed);
    }

    [TestCase(Arrival.Live)]
    [TestCase(Arrival.CaughtUpInOneFlush)]
    [TestCase(Arrival.CaughtUpWithAFlushInTheMiddle)]
    public void A_new_render_dates_the_earlier_render_of_its_production_however_the_history_arrives(Arrival arrival)
    {
        var newerCompleted = T0.AddMinutes(9);
        using var p = Projection(live: arrival == Arrival.Live);

        p.Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Ledgerline", Purpose = "demo", StartedAt = T0 }, Project, T0);
        p.Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Getting started", Purpose = "tutorial", StartedAt = T0.AddMinutes(1) }, Production, T0.AddMinutes(1));
        // With a flush in the middle, Elasticsearch holds the earlier render PENDING while the buffer holds it ready.
        Render(p, EarlierRender, "cccccccc-0000-4000-8000-000000000001", T0.AddMinutes(2), T0.AddMinutes(3), flushBeforeItCompletes: arrival == Arrival.CaughtUpWithAFlushInTheMiddle);
        Render(p, NewerRender, "cccccccc-0000-4000-8000-000000000002", T0.AddMinutes(8), newerCompleted);
        if (arrival != Arrival.Live)
            p.Repo.WithNoDelay();

        Assert.Multiple(() =>
        {
            Assert.That(Stored(EarlierRender)!.ExpiresAt, Is.EqualTo(newerCompleted.Add(SynchroniserService.SupersededRenderRetention)),
                "superseded by the newer cut of its production: the janitor takes its bytes a day on");
            Assert.That(Stored(EarlierRender)!.Status, Is.EqualTo("ready"));
            Assert.That(Stored(NewerRender)!.ExpiresAt, Is.Null, "the newest cut is the production's video");
            Assert.That(p.Repo.PendingWrites, Is.Zero);
        });
    }

    // ── closing an account reaches everything it holds ───────────────────────

    [TestCase(Arrival.Live)]
    [TestCase(Arrival.CaughtUpInOneFlush)]
    [TestCase(Arrival.CaughtUpWithAFlushInTheMiddle)]
    public void Closing_an_account_archives_and_dates_everything_it_holds_however_the_history_arrives(Arrival arrival)
    {
        var closed = T0.AddDays(1);
        using var p = Projection(live: arrival == Arrival.Live);

        p.Send(new IndividualOnboardedV1 { Email = "e2e@example.com", License = "Beta", BillingStart = T0, LicenseExpiration = T0.AddYears(1), Features = [] }, Tenant, T0);
        p.Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Ledgerline", Purpose = "demo", StartedAt = T0 }, Project, T0);
        p.Send(Upload(First, T0.AddMinutes(1)), Project, T0.AddMinutes(1));
        if (arrival == Arrival.CaughtUpWithAFlushInTheMiddle)
            Assert.That(p.Repo.FlushAllTenants(), Is.True);
        p.Send(Uploaded(First, T0.AddMinutes(2)), Project, T0.AddMinutes(2));
        p.Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Getting started", Purpose = "tutorial", StartedAt = T0.AddMinutes(3) }, Production, T0.AddMinutes(3));
        p.Send(new AccountClosedV1 { Reason = "test run cleanup", ClosedAt = closed }, Tenant, closed);
        if (arrival != Arrival.Live)
            p.Repo.WithNoDelay();

        Assert.Multiple(() =>
        {
            Assert.That(Stored(Tenant)!.ClosedAt, Is.EqualTo(closed));
            Assert.That(Stored(Project)!.Status, Is.EqualTo("archived"), "a closed account keeps no open project");
            Assert.That(Stored(Production)!.Status, Is.EqualTo("archived"));
            Assert.That(Stored(First)!.ExpiresAt, Is.EqualTo(closed), "every file of a closed account is due for removal at once");
            Assert.That(Stored(First)!.Status, Is.EqualTo("ready"));
        });
    }

    // ── every start: the whole history again, over the index the last start left ──

    private static void History(Projector p, bool closeTheAccount)
    {
        p.Send(new IndividualOnboardedV1 { Email = "e2e@example.com", License = "Beta", BillingStart = T0, LicenseExpiration = T0.AddYears(1), Features = [] }, Tenant, T0);
        p.Send(new ProjectStartedV1 { TenantId = Tenant, Name = "Ledgerline", Purpose = "demo", StartedAt = T0 }, Project, T0);
        p.Send(Upload(First, T0.AddMinutes(1)), Project, T0.AddMinutes(1));
        p.Send(Uploaded(First, T0.AddMinutes(2)), Project, T0.AddMinutes(2));
        p.Send(new ProductionStartedV1 { TenantId = Tenant, ProjectId = Project, Name = "Getting started", Purpose = "tutorial", StartedAt = T0.AddMinutes(3) }, Production, T0.AddMinutes(3));
        Render(p, EarlierRender, "cccccccc-0000-4000-8000-000000000001", T0.AddMinutes(4), T0.AddMinutes(5));
        Render(p, NewerRender, "cccccccc-0000-4000-8000-000000000002", T0.AddMinutes(6), T0.AddMinutes(7));
        // Closing dates every file at once: it would hide an earlier cut the render left undated, so an open account is replayed too.
        if (closeTheAccount)
            p.Send(new AccountClosedV1 { Reason = "test run cleanup", ClosedAt = T0.AddDays(1) }, Tenant, T0.AddDays(1));
    }

    private IReadOnlyDictionary<string, string> Snapshot()
    {
        _client.Indices.Refresh(Index);   // live writes are Refresh.False: make them searchable before listing them
        var response = _client.Search<PlatformDoc>(s => s.Indices(Index).Size(1000));
        Assert.That(response.IsValidResponse, Is.True, response.DebugInformation);
        var serializer = _client.ElasticsearchClientSettings.SourceSerializer;
        return response.Documents.ToDictionary(d => d.Id, d =>
        {
            using var stream = new MemoryStream();
            serializer.Serialize(d, stream);
            return Encoding.UTF8.GetString(stream.ToArray());
        });
    }

    [TestCase(false, TestName = "A_start_that_replays_an_open_accounts_history_over_the_last_index_rebuilds_the_same_read_model")]
    [TestCase(true, TestName = "A_start_that_replays_a_closed_accounts_history_over_the_last_index_rebuilds_the_same_read_model")]
    public void A_start_that_replays_the_whole_history_over_the_last_index_rebuilds_the_same_read_model(bool closeTheAccount)
    {
        // The previous start: the history projected, the index left behind.
        using (var previous = Projection(live: true))
            History(previous, closeTheAccount);
        var before = Snapshot();
        Assert.That(before.Keys, Is.SupersetOf(new[] { Tenant, Project, Production, First, EarlierRender, NewerRender }));

        // This start (CatchUpFrom 0): the same history from the beginning, over that index, in one flush window —
        // the documents are made fresh in the buffer while Elasticsearch still holds how the last start left them.
        using var again = Projection(live: false);
        History(again, closeTheAccount);
        again.Repo.WithNoDelay();

        var after = Snapshot();
        Assert.Multiple(() =>
        {
            foreach (var (id, doc) in before)
                Assert.That(after.GetValueOrDefault(id), Is.EqualTo(doc), $"{id} came out of the replay different");
            Assert.That(after.Keys, Is.EquivalentTo(before.Keys));
        });
    }

    // ── the checkpoint ───────────────────────────────────────────────────────

    private sealed class SavedPositions : IPositionRepository
    {
        public List<Position> Sets { get; } = [];
        public string PositionEventType => "PositionSaved";
        public Position Get() => Sets.Count > 0 ? Sets[^1] : Position.Start;
        public bool TryGet(out Position position) { position = Get(); return Sets.Count > 0; }
        public void Set(Position position) => Sets.Add(position);
    }

    [Test]
    public void The_checkpoint_waits_for_the_flush_that_covers_it()
    {
        var saved = new SavedPositions();
        using var p = Projection(live: false, saved);
        var position = new Position(42, 42);

        p.Service.Checkpoints!.Set(position);
        Assert.That(saved.Sets, Is.Empty, "the event's documents are still buffered: a crash now must resume before it");

        p.Repo.FlushAllTenants();
        Assert.That(saved.Sets, Is.EqualTo(new[] { position }));

        p.Repo.WithNoDelay();
        var live = new Position(43, 43);
        p.Service.Checkpoints.Set(live);
        Assert.That(saved.Sets, Is.EqualTo(new[] { position, live }), "live: written before the position is set");
    }
}
