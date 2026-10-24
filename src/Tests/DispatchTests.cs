using System.Text.Json;
using Windlet.Synchroniser.Contracts.Events.Accounting;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform;
using Windlet.Synchroniser.Platform.Model;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

/// <summary>
/// The way an event the subscription received reaches its fold (<c>FoldAsync</c>, what the KurrentDB adapter calls with the
/// recorded data and metadata): the event types nobody folds and the events with no metadata are passed over, a lane's old
/// throwaway account is skipped while catching up, and a fold the store failed is tried again rather than lost.
/// </summary>
public class DispatchTests
{
    private const string Tenant = "be9e0176-d898-40a0-b558-eaa6f748b6aa";
    private static readonly DateTime T0 = new(2026, 10, 23, 9, 0, 0, DateTimeKind.Utc);

    private FakeElasticsearch _es = null!;
    private PlatformDocumentRepo _repo = null!;
    private RecordingLogger _log = null!;
    private SynchroniserService _sut = null!;

    [SetUp]
    public void Start()
    {
        _es = new FakeElasticsearch();
        _log = new RecordingLogger();
        _repo = new PlatformDocumentRepo(_es.Client, "windlet-platform", 0, _log);
        _sut = new SynchroniserService(_repo, new FakePublisher(), Events.Params(_repo, "Windlet.Synchroniser.Platform"), _log) { RetryDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero] };
        _sut.StartLiveProcessing();
    }

    [TearDown]
    public void Stop()
    {
        _repo.Dispose();
        _es.Dispose();
        Assert.That(_es.Faults, Is.Empty, "the fake Elasticsearch could not make sense of a request: the test proved nothing");
    }

    private static (string Data, string Metadata) Recorded(object evt, string correlationId, string? tenant, DateTime at)
    {
        var (data, metadata) = Events.Of(evt, correlationId, tenant, at);
        return (data.GetRawText(), metadata.GetRawText());
    }

    private Task<bool> Fold(object evt, string correlationId, string? tenant, DateTime at, DateTime? recorded = null)
    {
        var (data, metadata) = Recorded(evt, correlationId, tenant, at);
        return _sut.FoldAsync(evt.GetType().Name, recorded ?? at, data, metadata);
    }

    private PlatformDoc? Account() => _repo.TryGet(Tenant, Tenant, out var doc) ? doc : null;

    [Test]
    public async Task A_fold_the_store_failed_for_a_moment_is_tried_again_and_lands()
    {
        await Fold(new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, Tenant, Tenant, T0);
        _es.FailNextWrites = 2;

        Assert.That(await Fold(new ApiKeyGeneratedV1 { Hash = new string('a', 64) }, Tenant, Tenant, T0.AddMinutes(1)), Is.True);
        Assert.That(Account()!.KeyHash, Is.EqualTo(new string('a', 64)), "a key the store missed twice opens the account once it answers");
        Assert.That(_log.Errors.Count(e => e.Contains("trying again")), Is.EqualTo(2));
    }

    [Test]
    public async Task A_fold_waits_on_the_store_for_as_long_as_it_takes_so_no_later_event_moves_the_checkpoint_past_it()
    {
        await Fold(new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, Tenant, Tenant, T0);
        _es.FailNextWrites = 12;   // more failures than there are delays: the last delay repeats

        Assert.That(await Fold(new ApiKeyGeneratedV1 { Hash = new string('a', 64) }, Tenant, Tenant, T0.AddMinutes(1)), Is.True);
        Assert.That(Account()!.KeyHash, Is.EqualTo(new string('a', 64)));
        Assert.That(_log.Errors.Count(e => e.Contains("trying again")), Is.EqualTo(12));
    }

    [Test]
    public async Task A_fold_whose_credential_Elasticsearch_does_not_take_now_waits_for_it()
    {
        await Fold(new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, Tenant, Tenant, T0);
        _es.FailNextWrites = 3;
        _es.FailWritesWith = 403;

        Assert.That(await Fold(new ApiKeyGeneratedV1 { Hash = new string('a', 64) }, Tenant, Tenant, T0.AddMinutes(1)), Is.True, "a key rotated is put right; the event is not lost meanwhile");
        Assert.That(Account()!.KeyHash, Is.EqualTo(new string('a', 64)));
    }

    [Test]
    public async Task A_fold_the_store_refuses_as_it_is_is_let_through_at_once()
    {
        await Fold(new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, Tenant, Tenant, T0);
        _es.FailNextWrites = 1;
        _es.FailWritesWith = 400;

        Assert.That(async () => await Fold(new ApiKeyGeneratedV1 { Hash = new string('a', 64) }, Tenant, Tenant, T0.AddMinutes(1)),
            Throws.InvalidOperationException, "a refusal can never succeed as it is: the subscription logs it and goes on");
        Assert.That(_log.Errors.Count(e => e.Contains("trying again")), Is.Zero);
    }

    [Test]
    public void A_fold_waiting_on_the_store_stops_with_the_service()
    {
        using var stopping = new CancellationTokenSource();
        _sut.RetryDelays = [TimeSpan.FromMinutes(5)];
        _es.Down = true;
        var (data, metadata) = Recorded(new ApiKeyGeneratedV1 { Hash = new string('a', 64) }, Tenant, Tenant, T0);
        var folding = _sut.FoldAsync(nameof(ApiKeyGeneratedV1), T0, data, metadata, stopping.Token);
        stopping.Cancel();

        Assert.That(async () => await folding, Throws.InstanceOf<OperationCanceledException>());
        _es.Down = false;
    }

    [Test]
    public async Task An_event_nobody_folds_or_one_with_no_metadata_is_passed_over()
    {
        var (data, metadata) = Recorded(new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, Tenant, Tenant, T0);
        Assert.That(await _sut.FoldAsync("ProjectStartedV1", T0, data, metadata), Is.False, "Sudio's events are not Windlet's");
        Assert.That(await _sut.FoldAsync("NodeReadingsReportedV1", T0, data, metadata), Is.False, "a node's readings are telemetry: older ones in history fold nothing");
        Assert.That(await _sut.FoldAsync(nameof(IndividualOnboardedV1), T0, data, " "), Is.False);
        Assert.That(Account(), Is.Null);
    }

    [Test]
    public async Task A_lanes_old_throwaway_account_is_skipped_while_catching_up_and_folded_live()
    {
        const string lane = "e2e1a2b3-0000-4000-8000-000000000001";
        using var catchingUp = new PlatformDocumentRepo(_es.Client, "windlet-platform", 0, _log);
        var replay = new SynchroniserService(catchingUp, new FakePublisher(), Events.Params(catchingUp, "Windlet.Synchroniser.Platform"), _log);
        var (data, metadata) = Recorded(new IndividualOnboardedV1 { Email = "lane@example.com", OnboardedAt = T0 }, lane, lane, T0);

        Assert.That(await replay.FoldAsync(nameof(IndividualOnboardedV1), DateTime.UtcNow.AddDays(-7), data, metadata), Is.False);
        Assert.That(await _sut.FoldAsync(nameof(IndividualOnboardedV1), DateTime.UtcNow.AddDays(-7), data, metadata), Is.True, "live, a lane's account is folded");
    }
}
