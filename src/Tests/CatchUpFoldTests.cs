using System.Text;
using Elastic.Clients.Elasticsearch;
using EventStore.PositionRepository.Gprc;
using KurrentDB.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Windlet.Synchroniser.Contracts.Events.Accounting;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform;
using Windlet.Synchroniser.Platform.Model;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

public enum Store { Fake, LocalElasticsearch }

/// <summary>
/// Catching up folds exactly as live does. The projection folds on what it FINDS (a key, a billing identity, a closing land
/// on the account the onboarding made; a decision and a claim on the registration the request made) and while the
/// subscription catches up the previous events' writes are still in the write buffer. CatchUpFrom is 0, so EVERY start is a
/// catch-up, replayed over the index the previous start left. These run the REAL service over the REAL repo, in the one
/// index every account shares, in every shape a history can arrive in: live, buffered and flushed at the hand-over, buffered
/// with a flush in the middle, and replayed over the last index.
///
/// Twice: over the fake Elasticsearch (always — CI has no cluster) and over the testbed's own Elasticsearch, end to end,
/// wherever one answers on this machine (the host's own settings and client; skipped where none does). There each test
/// gets ONE throwaway index of its own, created WITHOUT a replica — a single node can never place one, and an unplaceable
/// replica still counts against the node's shard limit — and deleted when the test ends.
/// </summary>
[TestFixture(Store.Fake)]
[TestFixture(Store.LocalElasticsearch)]
public class CatchUpFoldTests(Store store)
{
    private const string Tenant = "be9e0176-d898-40a0-b558-eaa6f748b6aa";
    private const string Other = "c0ffee00-d898-40a0-b558-eaa6f748b6ab";
    private const string TheWorkspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string Registration = "device-code-of-the-agent";
    private const string Platform = SynchroniserService.PlatformTenantId;
    private static readonly DateTime T0 = new(2026, 10, 23, 9, 0, 0, DateTimeKind.Utc);
    private const int Buffered = 3_600_000;   // the flush timer never fires: every flush is explicit

    public enum Arrival { Live, CaughtUpInOneFlush, CaughtUpWithAFlushInTheMiddle }

    private FakeElasticsearch? _fake;
    private ElasticsearchClient _client = null!;
    private string? _index;

    [SetUp]
    public void Start()
    {
        if (store == Store.Fake)
        {
            _fake = new FakeElasticsearch();
            _client = _fake.Client;
            _index = "windlet-platform";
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

        _index = $"windlet-platform-e2e-{Guid.NewGuid():N}";
        // As the repo creates it (its mapping), but without the replica a single node can never place.
        var created = _client.Indices.Create<PlatformDoc>(_index, c => c.Settings(s => s.NumberOfReplicas(0)).Mappings(Windlet.Synchroniser.Core.DocumentRepo<PlatformDoc>.Mappings));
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
        if (_index is null) return;
        var deleted = _client.Indices.Delete(_index);
        Assert.That(deleted.IsValidResponse, Is.True, $"the throwaway index {_index} was left behind: {deleted.DebugInformation}");
    }

    /// <summary>The projection as the host builds it: the real repo under the real service, live or catching up.</summary>
    private sealed class Projector : IDisposable
    {
        public PlatformDocumentRepo Repo { get; }
        public SynchroniserService Service { get; }

        public Projector(ElasticsearchClient client, string indexName, bool live, IPositionRepository? positions = null)
        {
            Repo = new PlatformDocumentRepo(client, indexName, live ? 0 : Buffered, NullLogger.Instance);
            Service = new SynchroniserService(Repo,
                new SyncroniserParams<PlatformDoc>(new object(), Repo, (object?)positions ?? new object(), new object(), "Windlet.Synchroniser.Platform", 0),
                NullLogger.Instance);
        }

        public void Send(object evt, string correlationId, string? tenant, DateTime at, Dictionary<string, string>? sender = null)
        {
            var (data, metadata) = sender is null ? Events.Of(evt, correlationId, tenant, at) : Events.Of(evt, correlationId, tenant, at, sender);
            Service.ProcessEventAppeared(evt.GetType().Name, data, metadata);
        }

        public void Dispose() => Repo.Dispose();
    }

    private Projector Projection(bool live, IPositionRepository? positions = null) => new(_client, _index!, live, positions);

    /// <summary>What Elasticsearch holds for a document of a partition (a real-time GET: no refresh needed).</summary>
    private PlatformDoc? Stored(string id, string partition = Tenant)
    {
        var response = _client.Get<PlatformDoc>($"{partition}:{id}", g => g.Index(_index!));
        return response.Found ? response.Source : null;
    }

    // ── the folds that read what the previous events wrote ──

    [TestCase(Arrival.Live)]
    [TestCase(Arrival.CaughtUpInOneFlush)]
    [TestCase(Arrival.CaughtUpWithAFlushInTheMiddle)]
    public void An_order_placed_on_a_node_and_told_by_it_folds_onto_what_the_history_made_however_it_arrives(Arrival arrival)
    {
        const string order = "5b0c6a7e-1f2d-4c3b-9a8e-7d6c5b4a3f21";
        const string node = "1d2c3b4a-5f6e-4d7c-8b9a-0f1e2d3c4b5a";
        using var p = Projection(live: arrival == Arrival.Live);

        p.Send(new Contracts.Events.Market.NodeRegisteredV1 { TenantId = Other, Name = "lab-a", KeyHash = new string('a', 64), RegisteredAt = T0 }, node, Other, T0);
        p.Send(new Contracts.Events.Market.JobQueuedV1 { TenantId = Tenant, Size = "gpu-24g", Image = "i", Args = ["a"], MemoryBytes = 1, ComputeApi = "cuda", PricePerSecond = 0.0004, Currency = "EUR", QueuedAt = T0 }, order, Tenant, T0);
        if (arrival == Arrival.CaughtUpWithAFlushInTheMiddle)
            Assert.That((p.Repo.FlushAllTenants(), Stored(order) is not null, Stored(node, Other)), Is.EqualTo((false, true, (PlatformDoc?)null)),
                "the order lands; the node, which holds a key, waits for the head");
        p.Send(new Contracts.Events.Market.NodeStateChangedV1 { State = "up", ChangedAt = T0.AddSeconds(1) }, node, Other, T0.AddSeconds(1));
        p.Send(new Contracts.Events.Market.JobPlacedV1 { NodeId = node, Node = "lab-a", NodeTenantId = Other, Device = "gpu-0", PlacedAt = T0.AddSeconds(2) }, order, Tenant, T0.AddSeconds(2));
        p.Send(new Contracts.Events.Market.NodeFactReportedV1 { NodeId = node, FactId = "f-1", FactType = "JobStarted", Fact = "{\"type\":\"JobStarted\",\"data\":{\"job\":\"j\"}}", ReportedAt = T0.AddSeconds(3) }, order, Tenant, T0.AddSeconds(3));
        p.Send(new Contracts.Events.Market.JobFailedV1 { Reason = SynchroniserService.NodeLostReason, EndedAt = T0.AddSeconds(4) }, order, Tenant, T0.AddSeconds(4));
        if (arrival != Arrival.Live)
            p.Repo.WithNoDelay();

        var stored = Stored(order);
        Assert.That(stored, Is.Not.Null);
        Assert.That((stored!.DocType, stored.NodeId, stored.NodeTenantId, stored.Job, stored.StartedAt, stored.Phase, stored.Outcome),
            Is.EqualTo((DocTypes.Order, (string?)node, (string?)Other, (string?)"j", (DateTime?)T0.AddSeconds(3), (string?)"ended", (string?)"lost")));
        Assert.That(Stored(node, Other)!.State, Is.EqualTo("up"));
    }


    [TestCase(Arrival.Live)]
    [TestCase(Arrival.CaughtUpInOneFlush)]
    [TestCase(Arrival.CaughtUpWithAFlushInTheMiddle)]
    public void An_order_its_node_failed_is_queued_again_once_and_placed_on_another_however_the_history_arrives_and_redelivers_it(Arrival arrival)
    {
        const string order = "6c1d7b8f-2a3e-4d4c-8b9f-8e7d6c5b4a32";
        const string first = "2e3d4c5b-6a7f-4e8d-9cab-1a2b3c4d5e6f";
        const string second = "3f4e5d6c-7b8a-4f9e-8dbc-2b3c4d5e6f7a";
        using var p = Projection(live: arrival == Arrival.Live);

        p.Send(new Contracts.Events.Market.JobQueuedV1 { TenantId = Tenant, Size = "gpu-24g", Image = "i", Args = ["a"], MemoryBytes = 1, ComputeApi = "cuda", PricePerSecond = 0.0004, Currency = "EUR", QueuedAt = T0 }, order, Tenant, T0);
        p.Send(new Contracts.Events.Market.JobPlacedV1 { NodeId = first, Node = "lab-a", NodeTenantId = Other, Device = "gpu-0", PlacedAt = T0.AddSeconds(1) }, order, Tenant, T0.AddSeconds(1));
        var requeued = new Contracts.Events.Market.JobRequeuedV1 { NodeId = first, Reason = "the node that ran it was restarted", Attempt = 2, RequeuedAt = T0.AddSeconds(2) };
        p.Send(requeued, order, Tenant, T0.AddSeconds(2));
        if (arrival == Arrival.CaughtUpWithAFlushInTheMiddle)
            p.Repo.FlushAllTenants();
        p.Send(new Contracts.Events.Market.JobPlacedV1 { NodeId = first, Node = "lab-a", NodeTenantId = Other, Device = "gpu-0", PlacedAt = T0.AddSeconds(1) }, order, Tenant, T0.AddSeconds(1));
        p.Send(requeued, order, Tenant, T0.AddSeconds(2));
        Assert.That(arrival == Arrival.Live ? Stored(order)!.NodeId : null, Is.Null, "the first attempt's placement delivered again leaves it queued");
        p.Send(new Contracts.Events.Market.JobPlacedV1 { NodeId = second, Node = "lab-b", NodeTenantId = Other, Device = "gpu-0", PlacedAt = T0.AddSeconds(3) }, order, Tenant, T0.AddSeconds(3));
        p.Send(requeued, order, Tenant, T0.AddSeconds(2));
        if (arrival != Arrival.Live)
            p.Repo.WithNoDelay();

        var stored = Stored(order)!;
        Assert.That((stored.Phase, stored.Attempt, stored.NodeId, stored.RequeuedAt), Is.EqualTo(((string?)"queued", (int?)2, (string?)second, (DateTime?)T0.AddSeconds(2))),
            "a redelivery after the next placement leaves it placed");
        Assert.That(System.Text.Json.Nodes.JsonNode.Parse(stored.AttemptsJson!)!.AsArray().Select(a => (a!["attempt"]!.GetValue<int>(), a["node_id"]!.GetValue<string>())),
            Is.EqualTo(new[] { (1, first) }));
    }

    [TestCase(Arrival.Live)]
    [TestCase(Arrival.CaughtUpInOneFlush)]
    [TestCase(Arrival.CaughtUpWithAFlushInTheMiddle)]
    public void An_agents_registration_and_the_key_it_claims_fold_onto_what_the_history_made_however_it_arrives(Arrival arrival)
    {
        using var p = Projection(live: arrival == Arrival.Live);

        p.Send(new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, Tenant, Tenant, T0);
        p.Send(new RegistrationRequestedV1 { AgentLabel = "Claude Desktop", UserCode = "7HGDC6W7", CreatedAt = T0.AddMinutes(1), ExpiresAt = T0.AddMinutes(16), Connection = "acme-payroll-dev", CredentialLifetime = "session" }, Registration, null, T0.AddMinutes(1));
        if (arrival == Arrival.CaughtUpWithAFlushInTheMiddle)
            Assert.That((p.Repo.FlushAllTenants(), Stored(Registration, Platform), Stored(Tenant)), Is.EqualTo((false, (PlatformDoc?)null, (PlatformDoc?)null)),
                "the registration and the account wait for the head in the buffer…");
        p.Send(new RegistrationApprovedV1 { TenantId = Tenant, ApprovedAt = T0.AddMinutes(2) }, Registration, Tenant, T0.AddMinutes(2));
        p.Send(new RegistrationClaimedV1 { TenantId = Tenant, KeyLabel = "Claude Desktop", ClaimedAt = T0.AddMinutes(3) }, Registration, Tenant, T0.AddMinutes(3));
        p.Send(new ApiKeyGeneratedV1 { Hash = new string('a', 64), KeyLabel = "Claude Desktop" }, Tenant, Tenant, T0.AddMinutes(3));   // …and move on there
        p.Send(new BillingIdentitySetV1 { LegalName = "Jo Bloggs Trading", AddressLines = ["2 Low Rd"], Country = "IE", BillingEmail = "jo@x.com", SetAt = T0.AddMinutes(4) }, Tenant, Tenant, T0.AddMinutes(4));
        if (arrival != Arrival.Live)
            p.Repo.WithNoDelay();   // caught up: the hand-over flush

        Assert.Multiple(() =>
        {
            var registration = Stored(Registration, Platform)!;
            Assert.That((registration.Status, registration.TenantId, registration.ApprovedAt), Is.EqualTo(((string?)"claimed", (string?)Tenant, (DateTime?)T0.AddMinutes(2))),
                "the claim folds onto the approval the buffer holds, never onto the flushed pending copy");
            Assert.That((registration.Connection, registration.CredentialLifetime), Is.EqualTo(((string?)"acme-payroll-dev", (string?)"session")),
                "the name and the lifetime the agent asked for outlive the approval and the claim");
            var account = Stored(Tenant)!;
            Assert.That((account.KeyHash, account.KeyLabel, account.LegalName, account.Email), Is.EqualTo(((string?)new string('a', 64), (string?)"Claude Desktop", (string?)"Jo Bloggs Trading", (string?)"person@company.com")),
                "each fact lands on the account as the previous ones left it, flushed yet or not");
            Assert.That((account.Partition, registration.Partition), Is.EqualTo(((string?)Tenant, (string?)Platform)), "each document carries its partition, the readers' filter");
            Assert.That(p.Repo.PendingWrites, Is.Zero);
        });
    }

    [TestCase(Arrival.Live)]
    [TestCase(Arrival.CaughtUpInOneFlush)]
    [TestCase(Arrival.CaughtUpWithAFlushInTheMiddle)]
    public void Closing_an_account_takes_the_key_it_holds_now_however_the_history_arrives(Arrival arrival)
    {
        using var p = Projection(live: arrival == Arrival.Live);

        p.Send(new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, Tenant, Tenant, T0);
        p.Send(new ApiKeyGeneratedV1 { Hash = new string('a', 64) }, Tenant, Tenant, T0.AddMinutes(1));
        if (arrival == Arrival.CaughtUpWithAFlushInTheMiddle)
            Assert.That((p.Repo.FlushAllTenants(), Stored(Tenant)), Is.EqualTo((false, (PlatformDoc?)null)), "the keyed account waits for the head");
        p.Send(new ApiKeyGeneratedV1 { Hash = new string('b', 64) }, Tenant, Tenant, T0.AddMinutes(2));
        p.Send(new IndividualOnboardedV1 { Email = "other@company.com", OnboardedAt = T0 }, Other, Other, T0.AddMinutes(2));
        p.Send(new ApiKeyGeneratedV1 { Hash = new string('c', 64) }, Other, Other, T0.AddMinutes(2));
        p.Send(new AccountClosedV1 { Reason = "moving on", ClosedAt = T0.AddDays(1) }, Tenant, Tenant, T0.AddDays(1));
        if (arrival != Arrival.Live)
            p.Repo.WithNoDelay();

        Assert.Multiple(() =>
        {
            Assert.That((Stored(Tenant)!.ClosedAt, Stored(Tenant)!.KeyHash, Stored(Tenant)!.Email), Is.EqualTo(((DateTime?)T0.AddDays(1), (string?)null, (string?)"person@company.com")));
            Assert.That((Stored(Other, Other)!.ClosedAt, Stored(Other, Other)!.KeyHash), Is.EqualTo(((DateTime?)null, (string?)new string('c', 64))), "another account in the same index is not this closing's");
        });
    }

    [TestCase(Arrival.Live)]
    [TestCase(Arrival.CaughtUpInOneFlush)]
    [TestCase(Arrival.CaughtUpWithAFlushInTheMiddle)]
    public void Revoking_a_key_takes_the_key_the_account_holds_now_and_a_later_fold_never_brings_it_back_however_the_history_arrives(Arrival arrival)
    {
        using var p = Projection(live: arrival == Arrival.Live);

        p.Send(new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, Tenant, Tenant, T0);
        p.Send(new ApiKeyGeneratedV1 { Hash = new string('a', 64), KeyLabel = "account page" }, Tenant, Tenant, T0.AddMinutes(1));
        p.Send(new IndividualOnboardedV1 { Email = "other@company.com", OnboardedAt = T0 }, Other, Other, T0.AddMinutes(1));
        p.Send(new ApiKeyGeneratedV1 { Hash = new string('c', 64) }, Other, Other, T0.AddMinutes(1));
        if (arrival == Arrival.CaughtUpWithAFlushInTheMiddle)
            Assert.That((p.Repo.FlushAllTenants(), Stored(Tenant)), Is.EqualTo((false, (PlatformDoc?)null)), "the keyed account waits for the head in the buffer…");
        p.Send(new ApiKeyRevokedV1 { RevokedAt = T0.AddMinutes(2) }, Tenant, Tenant, T0.AddMinutes(2));
        // …and the next fold reads the account the revoke left there.
        p.Send(new BillingIdentitySetV1 { LegalName = "Jo Bloggs Trading", AddressLines = ["2 Low Rd"], Country = "IE", BillingEmail = "jo@x.com", SetAt = T0.AddMinutes(3) }, Tenant, Tenant, T0.AddMinutes(3));
        if (arrival != Arrival.Live)
            p.Repo.WithNoDelay();

        Assert.Multiple(() =>
        {
            var account = Stored(Tenant)!;
            Assert.That((account.KeyHash, account.KeyLabel, account.KeyCreatedAt, account.LegalName), Is.EqualTo(((string?)null, (string?)null, (DateTime?)null, (string?)"Jo Bloggs Trading")),
                "the revoke holds through the fold after it, flushed yet or not");
            Assert.That(Stored(Other, Other)!.KeyHash, Is.EqualTo(new string('c', 64)), "another account's key in the same index is not this revoke's");
        });

        p.Send(new ApiKeyGeneratedV1 { Hash = new string('b', 64), KeyLabel = "Claude Desktop" }, Tenant, Tenant, T0.AddMinutes(3));
        p.Repo.WithNoDelay();
        Assert.That((Stored(Tenant)!.KeyHash, Stored(Tenant)!.KeyLabel), Is.EqualTo(((string?)new string('b', 64), (string?)"Claude Desktop")));
    }

    [Test]
    public void Forgetting_an_account_just_written_live_removes_every_document_of_its_partition_and_none_of_another()
    {
        using var p = Projection(live: true);
        p.Send(new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, Tenant, Tenant, T0);
        p.Send(new ApiKeyGeneratedV1 { Hash = new string('a', 64) }, Tenant, Tenant, T0.AddMinutes(1));
        p.Send(new FeedbackSubmittedV1 { FeedbackId = "f-1", Message = "hello" }, Tenant, Tenant, T0.AddMinutes(1));
        p.Send(new IndividualOnboardedV1 { Email = "other@company.com", OnboardedAt = T0 }, Other, Other, T0);

        // At once: live writes are not searchable until a refresh, and a delete by query reaches only what is.
        var (data, metadata) = Events.Of(new { TenantId = Tenant }, Tenant, Tenant, T0.AddMinutes(2));
        p.Service.ProcessEventAppeared("TenantForgottenV1", data, metadata);

        Assert.That((Stored(Tenant), Stored("f-1"), Stored(Other, Other)?.Email), Is.EqualTo(((PlatformDoc?)null, (PlatformDoc?)null, (string?)"other@company.com")));
    }

    [Test]
    public void A_text_that_reads_as_a_date_never_fixes_its_fields_type_for_the_other_accounts()
    {
        using var p = Projection(live: true);
        p.Send(new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, Tenant, Tenant, T0);
        p.Send(new IndividualOnboardedV1 { Email = "other@company.com", OnboardedAt = T0 }, Other, Other, T0);
        p.Send(new FeedbackSubmittedV1 { FeedbackId = "f-1", Message = "2026-10-23", Page = "2026-10-23" }, Tenant, Tenant, T0.AddMinutes(1));
        p.Send(new FeedbackSubmittedV1 { FeedbackId = "f-2", Message = "my job never started", Page = "/orders" }, Other, Other, T0.AddMinutes(2));

        Assert.That((Stored("f-1")?.Message, Stored("f-2", Other)?.Message), Is.EqualTo(((string?)"2026-10-23", (string?)"my job never started")));
    }

    // ── every start: the whole history again, over the index the last start left ──

    private static void History(Projector p, bool closeTheAccount)
    {
        p.Send(new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, Tenant, Tenant, T0);
        p.Send(new RegistrationRequestedV1 { AgentLabel = "Claude Desktop", UserCode = "7HGDC6W7", CreatedAt = T0.AddMinutes(1), ExpiresAt = T0.AddMinutes(16) }, Registration, null, T0.AddMinutes(1));
        p.Send(new RegistrationApprovedV1 { TenantId = Tenant, ApprovedAt = T0.AddMinutes(2) }, Registration, Tenant, T0.AddMinutes(2));
        p.Send(new RegistrationClaimedV1 { TenantId = Tenant, KeyLabel = "Claude Desktop", ClaimedAt = T0.AddMinutes(3) }, Registration, Tenant, T0.AddMinutes(3));
        p.Send(new ApiKeyGeneratedV1 { Hash = new string('a', 64), KeyLabel = "Claude Desktop" }, Tenant, Tenant, T0.AddMinutes(3));
        p.Send(new FeedbackSubmittedV1 { FeedbackId = "f-1", Message = "hello", Email = "person@company.com" }, Tenant, Tenant, T0.AddMinutes(4));
        p.Send(new WorkspaceOnboardedV1 { Name = "Acme", OwnerId = Tenant, CreatedAt = T0.AddMinutes(5) }, Other, Other, T0.AddMinutes(5));
        if (closeTheAccount)
            p.Send(new AccountClosedV1 { Reason = "moving on", ClosedAt = T0.AddDays(1) }, Tenant, Tenant, T0.AddDays(1));
    }

    private IReadOnlyDictionary<string, string> Snapshot()
    {
        _client.Indices.Refresh(_index!);   // live writes are Refresh.False: make them searchable before listing them
        var response = _client.Search<PlatformDoc>(s => s.Indices(_index!).Size(1000));
        Assert.That(response.IsValidResponse, Is.True, response.DebugInformation);
        var serializer = _client.ElasticsearchClientSettings.SourceSerializer;
        return response.Hits.ToDictionary(h => h.Id!, h =>
        {
            using var stream = new MemoryStream();
            serializer.Serialize(h.Source!, stream);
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
        Assert.That(before.Keys, Is.EquivalentTo(new[] { $"{Tenant}:{Tenant}", $"{Platform}:{Registration}", $"{Tenant}:f-1", $"{Tenant}:{SynchroniserService.SupportThreadId}", $"{Other}:{Other}" }),
            "one index, each document under its partition's id");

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

    [Test]
    public void A_start_that_replays_over_the_last_index_never_lets_a_key_the_store_took_back_read_as_live_before_the_head()
    {
        const string node = "1d2c3b4a-5f6e-4d7c-8b9a-0f1e2d3c4b5a";
        const string admin = "a1b2c3d4-0000-4000-8000-000000000001";
        string Old(char c) => new(c, 64);
        var history = new (object Evt, string Correlation, string? Tenant, DateTime At)[]
        {
            (new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, Tenant, Tenant, T0),
            (new RegistrationRequestedV1 { AgentLabel = "Claude Desktop", UserCode = "7HGDC6W7", CreatedAt = T0, ExpiresAt = T0.AddMinutes(15) }, Registration, null, T0),
            (new RegistrationApprovedV1 { TenantId = Tenant, ApprovedAt = T0.AddMinutes(1) }, Registration, Tenant, T0.AddMinutes(1)),
            (new ApiKeyGeneratedV1 { Hash = Old('a'), KeyLabel = "account page" }, Tenant, Tenant, T0.AddMinutes(1)),
            (new Contracts.Events.Market.NodeRegisteredV1 { TenantId = Tenant, Name = "lab-a", KeyHash = Old('n'), RegisteredAt = T0.AddMinutes(1) }, node, Tenant, T0.AddMinutes(1)),
            (new AdminKeyIssuedV1 { Hash = Old('d'), Label = "ops", IssuedAt = T0.AddMinutes(1) }, admin, null, T0.AddMinutes(1)),
            (new ApiKeyRevokedV1 { RevokedAt = T0.AddMinutes(2) }, Tenant, Tenant, T0.AddMinutes(2)),
            (new Contracts.Events.Market.NodeKeyRevokedV1 { RevokedAt = T0.AddMinutes(2) }, node, Tenant, T0.AddMinutes(2)),
            (new AdminKeyRevokedV1 { RevokedAt = T0.AddMinutes(2) }, admin, null, T0.AddMinutes(2)),
            (new RegistrationClaimedV1 { TenantId = Tenant, KeyLabel = "Claude Desktop", ClaimedAt = T0.AddMinutes(3) }, Registration, Tenant, T0.AddMinutes(3)),
        };

        // The previous start: every key revoked and the registration claimed, the index left behind.
        using (var previous = Projection(live: true))
            foreach (var (evt, correlation, tenant, at) in history)
                previous.Send(evt, correlation, tenant, at);
        var before = Snapshot();

        // This start: the same history from 0 over that index, a flush after every event, as the timer may fire at any of them.
        using var again = Projection(live: false);
        Assert.Multiple(() =>
        {
            foreach (var (evt, correlation, tenant, at) in history)
            {
                again.Send(evt, correlation, tenant, at);
                again.Repo.FlushAllTenants();
                var step = evt.GetType().Name;
                Assert.That((Stored(Tenant)?.KeyHash, Stored(node)?.KeyHash, Stored(admin, Platform)?.KeyHash), Is.EqualTo(((string?)null, (string?)null, (string?)null)),
                    $"after {step} the index reads a key the store revoked as live");
                Assert.That(Stored(Registration, Platform)?.Status, Is.EqualTo("claimed"), $"after {step} the index reads the claimed registration as open to a claim");
            }
        });

        again.Repo.WithNoDelay();
        Assert.That(Snapshot(), Is.EquivalentTo(before), "at the head the read model is the one the last start left");
    }

    [Test]
    public void A_start_that_replays_a_removal_over_the_last_index_never_puts_out_a_member_who_came_back_before_the_head()
    {
        const string first = "a1b2c3d4-0000-4000-8000-000000000001";
        const string second = "a1b2c3d4-0000-4000-8000-000000000002";
        var history = new (object Evt, DateTime At)[]
        {
            (new WorkspaceCreatedV1 { Name = "Acme", OwnerId = Tenant, CreatedAt = T0 }, T0),
            (new MemberInvitedV1 { InvitationId = first, Email = "maria@example.com", WorkspaceName = "Acme", InvitedBy = Tenant, InvitedAt = T0.AddMinutes(1), ExpiresAt = T0.AddDays(14) }, T0.AddMinutes(1)),
            (new MemberJoinedV1 { InvitationId = first, MemberId = Other, Email = "maria@example.com", Role = "member", JoinedAt = T0.AddMinutes(2) }, T0.AddMinutes(2)),
            (new MemberRemovedV1 { MemberId = Other, RemovedBy = Tenant, RemovedAt = T0.AddMinutes(3) }, T0.AddMinutes(3)),
            (new MemberInvitedV1 { InvitationId = second, Email = "maria@example.com", WorkspaceName = "Acme", InvitedBy = Tenant, InvitedAt = T0.AddMinutes(4), ExpiresAt = T0.AddDays(14) }, T0.AddMinutes(4)),
            (new MemberJoinedV1 { InvitationId = second, MemberId = Other, Email = "maria@example.com", Role = "member", JoinedAt = T0.AddMinutes(5) }, T0.AddMinutes(5)),
        };

        using (var previous = Projection(live: true))
            foreach (var (evt, at) in history)
                previous.Send(evt, TheWorkspace, TheWorkspace, at);
        var before = Snapshot();

        using var again = Projection(live: false);
        Assert.Multiple(() =>
        {
            foreach (var (evt, at) in history)
            {
                again.Send(evt, TheWorkspace, TheWorkspace, at);
                again.Repo.FlushAllTenants();
                var step = evt.GetType().Name;
                Assert.That(Stored($"member:{Other}", TheWorkspace), Is.Not.Null, $"after {step} the gates read a current member as out");
                Assert.That(Stored($"membership:{TheWorkspace}", Other), Is.Not.Null, $"after {step} their list lost a workspace they are in");
            }
        });

        again.Repo.WithNoDelay();
        Assert.That(Snapshot(), Is.EquivalentTo(before), "at the head the read model is the one the last start left");
    }

    [Test]
    public void A_start_that_replays_a_removed_template_over_the_last_index_never_shows_it_gone_or_old()
    {
        var history = new (object Evt, DateTime At)[]
        {
            (new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, T0),
            (new TemplateSavedV1 { Name = "our-trainer", Template = "{\"v\":1}", SavedAt = T0.AddMinutes(1) }, T0.AddMinutes(1)),
            (new TemplateRemovedV1 { Name = "our-trainer", RemovedAt = T0.AddMinutes(2) }, T0.AddMinutes(2)),
            (new TemplateSavedV1 { Name = "our-trainer", Template = "{\"v\":2}", SavedAt = T0.AddMinutes(3) }, T0.AddMinutes(3)),
        };
        var id = SynchroniserService.TemplateId("our-trainer");

        using (var previous = Projection(live: true))
            foreach (var (evt, at) in history)
                previous.Send(evt, Tenant, Tenant, at);

        using var again = Projection(live: false);
        Assert.Multiple(() =>
        {
            foreach (var (evt, at) in history)
            {
                again.Send(evt, Tenant, Tenant, at);
                again.Repo.FlushAllTenants();
                Assert.That(Stored(id)?.TemplateJson, Is.EqualTo("{\"v\":2}"), $"after {evt.GetType().Name} the account still holds the template it saved last");
            }
        });

        again.Repo.WithNoDelay();
        Assert.That(Stored(id)?.TemplateJson, Is.EqualTo("{\"v\":2}"));
    }

    [Test]
    public void A_replayed_removal_of_a_template_that_stayed_removed_takes_it_out_at_the_hand_over()
    {
        var history = new (object Evt, DateTime At)[]
        {
            (new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, T0),
            (new TemplateSavedV1 { Name = "our-trainer", Template = "{\"v\":1}", SavedAt = T0.AddMinutes(1) }, T0.AddMinutes(1)),
        };
        var id = SynchroniserService.TemplateId("our-trainer");

        using (var previous = Projection(live: true))
            foreach (var (evt, at) in history)
                previous.Send(evt, Tenant, Tenant, at);

        using var again = Projection(live: false);
        foreach (var (evt, at) in history)
            again.Send(evt, Tenant, Tenant, at);
        again.Send(new TemplateRemovedV1 { Name = "our-trainer", RemovedAt = T0.AddMinutes(2) }, Tenant, Tenant, T0.AddMinutes(2));
        again.Repo.FlushAllTenants();
        Assert.That(Stored(id), Is.Not.Null, "what waits for the head stays in the buffer");

        again.Repo.WithNoDelay();
        Assert.That(Stored(id), Is.Null);
    }

    [Test]
    public void A_start_that_replays_a_cleared_model_key_over_the_last_index_never_takes_out_the_key_set_after_it()
    {
        var history = new (object Evt, DateTime At)[]
        {
            (new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, T0),
            (new ModelProviderKeySetV1 { Provider = "openai", KeyCiphertext = "first", KeyHint = "1111", SetAt = T0.AddMinutes(1) }, T0.AddMinutes(1)),
            (new ModelProviderKeyClearedV1 { Provider = "openai", ClearedAt = T0.AddMinutes(2) }, T0.AddMinutes(2)),
            (new ModelProviderKeySetV1 { Provider = "openai", KeyCiphertext = "second", KeyHint = "2222", SetAt = T0.AddMinutes(3) }, T0.AddMinutes(3)),
        };
        var id = SynchroniserService.ModelKeyId("openai");

        using (var previous = Projection(live: true))
            foreach (var (evt, at) in history)
                previous.Send(evt, Tenant, Tenant, at);

        using var again = Projection(live: false);
        Assert.Multiple(() =>
        {
            foreach (var (evt, at) in history)
            {
                again.Send(evt, Tenant, Tenant, at);
                again.Repo.FlushAllTenants();
                Assert.That(Stored(id)?.ModelKeyHint, Is.EqualTo("2222"), $"after {evt.GetType().Name} the person still holds the key they set last");
            }
        });

        again.Repo.WithNoDelay();
        Assert.That(Stored(id)?.ModelKeyHint, Is.EqualTo("2222"));
    }

    [Test]
    public void A_replayed_clear_of_a_model_key_that_stayed_cleared_takes_it_out_at_the_hand_over()
    {
        var history = new (object Evt, DateTime At)[]
        {
            (new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, T0),
            (new ModelProviderKeySetV1 { Provider = "openai", KeyCiphertext = "first", KeyHint = "1111", SetAt = T0.AddMinutes(1) }, T0.AddMinutes(1)),
        };
        var id = SynchroniserService.ModelKeyId("openai");

        using (var previous = Projection(live: true))
            foreach (var (evt, at) in history)
                previous.Send(evt, Tenant, Tenant, at);

        using var again = Projection(live: false);
        foreach (var (evt, at) in history)
            again.Send(evt, Tenant, Tenant, at);
        again.Send(new ModelProviderKeyClearedV1 { Provider = "openai", ClearedAt = T0.AddMinutes(2) }, Tenant, Tenant, T0.AddMinutes(2));
        again.Repo.FlushAllTenants();
        Assert.That(Stored(id), Is.Not.Null, "what waits for the head stays in the buffer");

        again.Repo.WithNoDelay();
        Assert.That(Stored(id), Is.Null);
    }

    [Test]
    public void A_replayed_removal_of_a_member_who_stayed_out_takes_them_out_at_the_hand_over()
    {
        const string invitation = "a1b2c3d4-0000-4000-8000-000000000001";
        var history = new (object Evt, DateTime At)[]
        {
            (new WorkspaceCreatedV1 { Name = "Acme", OwnerId = Tenant, CreatedAt = T0 }, T0),
            (new MemberJoinedV1 { InvitationId = invitation, MemberId = Other, Email = "maria@example.com", Role = "member", JoinedAt = T0.AddMinutes(2) }, T0.AddMinutes(2)),
        };
        // The last start stopped with them in; the removal came while it was down.
        using (var previous = Projection(live: true))
            foreach (var (evt, at) in history)
                previous.Send(evt, TheWorkspace, TheWorkspace, at);

        using var again = Projection(live: false);
        foreach (var (evt, at) in history)
            again.Send(evt, TheWorkspace, TheWorkspace, at);
        again.Send(new MemberRemovedV1 { MemberId = Other, RemovedBy = Tenant, RemovedAt = T0.AddMinutes(3) }, TheWorkspace, TheWorkspace, T0.AddMinutes(3));
        again.Repo.FlushAllTenants();
        Assert.That(again.Repo.PendingWrites, Is.Positive, "what waits for the head stays in the buffer");

        again.Repo.WithNoDelay();
        Assert.That(Stored($"member:{Other}", TheWorkspace), Is.Null);
        Assert.That(Stored($"membership:{TheWorkspace}", Other), Is.Null);
    }

    [TestCase(Arrival.Live)]
    [TestCase(Arrival.CaughtUpInOneFlush)]
    [TestCase(Arrival.CaughtUpWithAFlushInTheMiddle)]
    public void A_close_finds_every_member_and_every_waiting_invitation_however_the_history_arrives(Arrival arrival)
    {
        const string joined = "a1b2c3d4-0000-4000-8000-000000000001";
        const string waiting = "a1b2c3d4-0000-4000-8000-000000000002";
        using var p = Projection(live: arrival == Arrival.Live);

        p.Send(new WorkspaceCreatedV1 { Name = "Acme", OwnerId = Tenant, CreatedAt = T0 }, TheWorkspace, TheWorkspace, T0);
        p.Send(new MemberInvitedV1 { InvitationId = joined, Email = "maria@example.com", WorkspaceName = "Acme", InvitedBy = Tenant, InvitedAt = T0, ExpiresAt = T0.AddDays(14) }, TheWorkspace, TheWorkspace, T0);
        p.Send(new MemberJoinedV1 { InvitationId = joined, MemberId = Other, Email = "maria@example.com", Role = "member", JoinedAt = T0.AddMinutes(1) }, TheWorkspace, TheWorkspace, T0.AddMinutes(1));
        p.Send(new MemberInvitedV1 { InvitationId = waiting, Email = "luca@example.com", WorkspaceName = "Acme", InvitedBy = Tenant, InvitedAt = T0.AddMinutes(2), ExpiresAt = T0.AddDays(14) }, TheWorkspace, TheWorkspace, T0.AddMinutes(2));
        if (arrival == Arrival.CaughtUpWithAFlushInTheMiddle) p.Repo.FlushAllTenants();
        p.Send(new WorkspaceClosedV1 { ClosedBy = Tenant, ClosedAt = T0.AddDays(1) }, TheWorkspace, TheWorkspace, T0.AddDays(1));
        if (arrival != Arrival.Live) p.Repo.WithNoDelay();

        Assert.Multiple(() =>
        {
            foreach (var person in new[] { Tenant, Other })
            {
                Assert.That(Stored($"member:{person}", TheWorkspace), Is.Null, person);
                Assert.That(Stored($"membership:{TheWorkspace}", person), Is.Null, person);
            }
            Assert.That(Stored(waiting, Platform)?.Status, Is.EqualTo("closed"));
            Assert.That(Stored(joined, Platform)?.Status, Is.EqualTo("accepted"));
        });
    }

    [Test]
    public void A_start_that_replays_a_platform_setting_over_the_last_index_never_serves_a_value_an_administrator_replaced_before_the_head()
    {
        const string quota = "registry.quota_bytes";
        var history = new (object Evt, DateTime At)[]
        {
            (new PlatformSettingSetV1 { Name = quota, Value = "107374182400", SetAt = T0 }, T0),
            (new PlatformSettingSetV1 { Name = quota, Value = "214748364800", SetAt = T0.AddMinutes(1) }, T0.AddMinutes(1)),
            (new PlatformSettingSetV1 { Name = quota, Value = "53687091200", SetAt = T0.AddMinutes(2) }, T0.AddMinutes(2)),
        };

        using (var previous = Projection(live: true))
            foreach (var (evt, at) in history)
                previous.Send(evt, Platform, null, at);
        var before = Snapshot();

        using var again = Projection(live: false);
        Assert.Multiple(() =>
        {
            foreach (var (evt, at) in history)
            {
                again.Send(evt, Platform, null, at);
                again.Repo.FlushAllTenants();
                Assert.That(Stored(quota, Platform)?.SettingValue, Is.EqualTo("53687091200"), $"after the value set at {at:t} the index serves a value an administrator replaced");
            }
        });

        again.Repo.WithNoDelay();
        Assert.That(Snapshot(), Is.EquivalentTo(before), "at the head the read model is the one the last start left");
    }

    [Test]
    public async Task A_start_that_replays_an_accounts_cash_over_the_last_index_adds_nothing_and_a_rebuilt_index_adds_it_once()
    {
        async Task History(Projector p)
        {
            p.Send(new IndividualOnboardedV1 { Email = "person@company.com", OnboardedAt = T0 }, Tenant, Tenant, T0);
            foreach (var (grant, amount, position) in new[] { ("g-1", 25_000_000L, 100UL), ("g-2", 1_000_000L, 200UL) })
            {
                var (data, metadata) = Events.Of(new CashGrantedV1 { GrantId = grant, Amount = amount, Reason = "beta credit", At = T0 }, Tenant, Tenant, T0);
                await p.Service.FoldAsync(nameof(CashGrantedV1), DateTime.UtcNow, data.GetRawText(), metadata.GetRawText(), default, new Position(position, position));
            }
        }

        using (var fresh = Projection(live: false))
        {
            await History(fresh);
            fresh.Repo.FlushAllTenants();
            Assert.That(Stored(SynchroniserService.CashId), Is.Null, "a rebuilt index serves no part of a balance before the head");
            fresh.Repo.WithNoDelay();
        }
        Assert.That(Stored(SynchroniserService.CashId)?.CashBalance, Is.EqualTo(26_000_000));
        var before = Snapshot();

        using var again = Projection(live: false);
        await History(again);
        again.Repo.FlushAllTenants();
        Assert.That(Stored(SynchroniserService.CashId)?.CashBalance, Is.EqualTo(26_000_000), "the index keeps the balance through the replay");
        again.Repo.WithNoDelay();

        Assert.That(Snapshot(), Is.EquivalentTo(before), "at the head the read model is the one the last start left");
    }

    [Test]
    public void A_start_that_replays_a_fleet_nodes_lifecycle_over_the_last_index_never_reads_a_spent_token_or_a_retired_key_as_live()
    {
        const string fleet = "fleet-001";
        const string node = "2e3d4c5b-6a7f-4e8d-9cab-1f2e3d4c5b6a";
        var history = new (object Evt, DateTime At)[]
        {
            (new Contracts.Events.Market.NodeOnboardingStartedV1 { TenantId = fleet, Name = "verda-a100-1", TokenHash = new string('a', 64), ExpiresAt = T0.AddHours(1), StartedAt = T0 }, T0),
            (new Contracts.Events.Market.NodeOnboardingStartedV1 { TenantId = fleet, Name = "verda-a100-1", TokenHash = new string('b', 64), ExpiresAt = T0.AddHours(2), StartedAt = T0.AddMinutes(1) }, T0.AddMinutes(1)),
            (new Contracts.Events.Market.NodeOnboardedV1 { KeyHash = new string('c', 64), OnboardedAt = T0.AddMinutes(2) }, T0.AddMinutes(2)),
            (new Contracts.Events.Market.NodeOpenedV1 { OpenedAt = T0.AddMinutes(3) }, T0.AddMinutes(3)),
            (new Contracts.Events.Market.NodeClosedV1 { ClosedAt = T0.AddMinutes(4) }, T0.AddMinutes(4)),
            (new Contracts.Events.Market.NodeRetiredV1 { RetiredAt = T0.AddMinutes(5) }, T0.AddMinutes(5)),
        };

        // The previous start: the node onboarded, its token replaced, claimed, opened, closed and retired, the index left behind.
        using (var previous = Projection(live: true))
            foreach (var (evt, at) in history)
                previous.Send(evt, node, fleet, at);
        var before = Snapshot();
        Assert.That((Stored(node, fleet)?.Status, Stored(node, fleet)?.TokenHash, Stored(node, fleet)?.KeyHash), Is.EqualTo(((string?)"retired", (string?)null, (string?)null)));

        // This start: the same history from 0 over that index, a flush after every event, as the timer may fire at any of them.
        using var again = Projection(live: false);
        Assert.Multiple(() =>
        {
            foreach (var (evt, at) in history)
            {
                again.Send(evt, node, fleet, at);
                again.Repo.FlushAllTenants();
                var stored = Stored(node, fleet);
                Assert.That((stored?.Status, stored?.TokenHash, stored?.KeyHash), Is.EqualTo(((string?)"retired", (string?)null, (string?)null)),
                    $"after {evt.GetType().Name} the index reads a spent token or a retired key as live");
            }
        });

        again.Repo.WithNoDelay();
        Assert.That(Snapshot(), Is.EquivalentTo(before), "at the head the read model is the one the last start left");
    }

    [Test]
    public void A_start_that_replays_a_nodes_onboarding_keeps_the_person_who_first_sent_it_as_who_brought_it_on()
    {
        const string node = "4a5b6c7d-8e9f-4a0b-9c1d-2e3f4a5b6c7d";
        var by = (string person, string kind) => new Dictionary<string, string> { ["sender-id"] = person, ["sender-kind"] = kind };
        var history = new (object Evt, DateTime At, Dictionary<string, string>? Sender)[]
        {
            (new Contracts.Events.Market.NodeOnboardingStartedV1 { TenantId = Other, Name = "lab-b", TokenHash = new string('a', 64), ExpiresAt = T0.AddHours(1), StartedAt = T0 }, T0, by("maria", "agent")),
            (new Contracts.Events.Market.NodeOnboardingStartedV1 { TenantId = Other, Name = "lab-b", TokenHash = new string('b', 64), ExpiresAt = T0.AddHours(2), StartedAt = T0.AddMinutes(1) }, T0.AddMinutes(1), by("luca", "person")),
            (new Contracts.Events.Market.NodeOnboardedV1 { KeyHash = new string('c', 64), OnboardedAt = T0.AddMinutes(2) }, T0.AddMinutes(2), null),
            (new Contracts.Events.Market.NodeOpenedV1 { OpenedAt = T0.AddMinutes(3) }, T0.AddMinutes(3), null),
        };

        using (var previous = Projection(live: true))
            foreach (var (evt, at, sender) in history)
                previous.Send(evt, node, Other, at, sender);
        var before = Snapshot();
        Assert.That(Stored(node, Other)?.BroughtOnBy, Is.EqualTo("maria"), "Windlet.Ui#223: the first sender holds it");

        using var again = Projection(live: false);
        Assert.Multiple(() =>
        {
            foreach (var (evt, at, sender) in history)
            {
                again.Send(evt, node, Other, at, sender);
                again.Repo.FlushAllTenants();
                Assert.That(Stored(node, Other)?.BroughtOnBy, Is.EqualTo("maria"), $"after {evt.GetType().Name} a replay hands the node to a later sender");
            }
        });

        again.Repo.WithNoDelay();
        Assert.That(Snapshot(), Is.EquivalentTo(before), "at the head the read model is the one the last start left");
    }

    [Test]
    public void A_start_that_replays_a_nodes_idleness_over_the_last_index_leaves_it_as_the_last_start_did()
    {
        const string node = "3f4e5d6c-7b8a-4f9e-8dbc-2a3f4e5d6c7b";
        var history = new (object Evt, DateTime At)[]
        {
            (new Contracts.Events.Market.NodeRegisteredV1 { TenantId = Other, Name = "lab-a", KeyHash = new string('a', 64), RegisteredAt = T0 }, T0),
            (new Contracts.Events.Market.NodeOpenedV1 { OpenedAt = T0.AddMinutes(1) }, T0.AddMinutes(1)),
            (new Contracts.Events.Market.NodeStateChangedV1 { State = "up", ChangedAt = T0.AddMinutes(2) }, T0.AddMinutes(2)),
            (new Contracts.Events.Market.NodeIdledV1 { Since = T0.AddMinutes(2), IdledAt = T0.AddMinutes(12) }, T0.AddMinutes(12)),
            (new Contracts.Events.Market.NodeIdleEndedV1 { EndedAt = T0.AddMinutes(20) }, T0.AddMinutes(20)),
            (new Contracts.Events.Market.NodeIdledV1 { Since = T0.AddMinutes(30), IdledAt = T0.AddMinutes(40) }, T0.AddMinutes(40)),
        };

        using (var previous = Projection(live: true))
            foreach (var (evt, at) in history)
                previous.Send(evt, node, Other, at);
        var before = Snapshot();
        Assert.That(Stored(node, Other)?.IdleSince, Is.EqualTo(T0.AddMinutes(30)), "the date is read back from the index as it was written");

        // This start: the same history from 0 over that index. A node's document waits for the hand-over, so no flush on the way
        // reads it idle since the first time, nor not idle.
        using var again = Projection(live: false);
        Assert.Multiple(() =>
        {
            foreach (var (evt, at) in history)
            {
                again.Send(evt, node, Other, at);
                again.Repo.FlushAllTenants();
                Assert.That(Stored(node, Other)?.IdleSince, Is.EqualTo(T0.AddMinutes(30)), $"after {evt.GetType().Name} the index reads an idleness the history has since ended");
            }
        });

        again.Repo.WithNoDelay();
        Assert.That(Snapshot(), Is.EquivalentTo(before), "at the head the read model is the one the last start left");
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
