using System.Text.Json.Nodes;
using Windlet.Synchroniser.Contracts.Events.Market;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform;
using Windlet.Synchroniser.Platform.Model;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

/// <summary>
/// Windlet.Market's orders and nodes: each folded onto its document in its account's partition, and the fact told on the
/// account's events stream as BEST's CloudEvent, addressed to the node that must act on it.
/// </summary>
public class MarketTests
{
    private const string Orderer = "acct-ada";
    private const string Host = "acct-host";
    private const string OrderId = "5b0c6a7e-1f2d-4c3b-9a8e-7d6c5b4a3f21";
    private const string NodeId = "1d2c3b4a-5f6e-4d7c-8b9a-0f1e2d3c4b5a";
    private static readonly DateTime T0 = new(2026, 10, 24, 9, 0, 0, DateTimeKind.Utc);

    private FakePlatformStore _store = null!;
    private RecordingLogger _log = null!;
    private FakeChangeStream _stream = null!;
    private SynchroniserService _sut = null!;

    [SetUp]
    public void Setup()
    {
        _store = new FakePlatformStore();
        _log = new RecordingLogger();
        _stream = new FakeChangeStream();
        _sut = new SynchroniserService(_store, Events.Params(_store, "Windlet.Synchroniser.Platform"), _log, _stream);
        _sut.StartLiveProcessing();
    }

    private void Send(object evt, string correlationId, string tenant, DateTime? at = null)
    {
        var (data, meta) = Events.Of(evt, correlationId, tenant, at ?? T0);
        _sut.ProcessEventAppeared(evt.GetType().Name, data, meta);
    }

    private PlatformDoc Order => _store[OrderId, Orderer];
    private PlatformDoc Node(string partition = Host) => _store[NodeId, partition];
    private List<(string TenantId, JsonObject Envelope)> Told(string type) => _stream.Appended.Where(a => a.TenantId != SynchroniserService.AdminFeed && a.Envelope["type"]!.GetValue<string>() == type).ToList();
    private List<(string TenantId, JsonObject Envelope)> ToldAdmin(string type) => _stream.Appended.Where(a => a.TenantId == SynchroniserService.AdminFeed && a.Envelope["type"]!.GetValue<string>() == type).ToList();

    private void Queue() => Send(new JobQueuedV1
    {
        TenantId = Orderer, Size = "gpu-24g", Image = "ghcr.io/example/train:1.2", Args = ["--epochs", "3"], DeadlineSeconds = 600, MemoryBytes = 25769803776,
        ComputeApi = "cuda", ComputeVersion = "12.4", PricePerSecond = 0.0004, Currency = "EUR", SenderId = Orderer, SenderKind = "agent", QueuedAt = T0
    }, OrderId, Orderer);

    private void Place(string nodeTenant = Host) =>
        Send(new JobPlacedV1 { NodeId = NodeId, Node = "lab-a", NodeTenantId = nodeTenant, Device = "gpu-0", PlacedAt = T0.AddSeconds(2) }, OrderId, Orderer, T0.AddSeconds(2));

    private void Fact(string type, string id, JsonObject? data = null, DateTime? at = null)
    {
        var fact = new JsonObject { ["specversion"] = "1.0", ["id"] = id, ["source"] = "windlet-node/lab-a", ["type"] = type, ["data"] = data ?? new JsonObject { ["job"] = "job-7", ["peer"] = "lab-a" } };
        Send(new NodeFactReportedV1 { NodeId = NodeId, FactId = id, FactType = type, Fact = fact.ToJsonString(), ReportedAt = at ?? T0.AddSeconds(5) }, OrderId, Orderer, at ?? T0.AddSeconds(5));
    }

    // ── an order's metering (Windlet.Ui#94, decision 16) ──

    private void Metered(long seconds, long billed, string cause, long amount, DateTime at) =>
        Send(new RunMeteredV1
        {
            Seconds = seconds, BilledSeconds = billed, Cause = cause, PricePerSecond = 0.0004m, AmountMillionths = amount, Currency = "EUR",
            NodeId = NodeId, StartedAt = T0.AddSeconds(5), EndedAt = at
        }, OrderId, Orderer, at);

    [Test]
    public void An_orders_metering_is_kept_on_it_and_told_to_its_account_without_its_node()
    {
        Queue();
        Place();
        Fact("JobStarted", "f-1", new JsonObject { ["job"] = "job-7" }, T0.AddSeconds(5));
        Fact("JobFinished", "f-2", new JsonObject { ["job"] = "job-7" }, T0.AddSeconds(105));
        _stream.Appended.Clear();
        Metered(100, 100, "job", 40_000, T0.AddSeconds(105));

        Assert.Multiple(() =>
        {
            Assert.That((Order.MeteredSeconds, Order.BilledSeconds, Order.BilledMillionths, Order.MeteredCause), Is.EqualTo(((long?)100, (long?)100, (long?)40_000, "job")));
            var told = Told("RunMetered").Single();
            Assert.That(told.TenantId, Is.EqualTo(Orderer));
            var data = told.Envelope["data"]!.AsObject();
            Assert.That((data["order"]!.GetValue<string>(), data["seconds"]!.GetValue<long>(), data["billed_seconds"]!.GetValue<long>(), data["cost"]!.GetValue<decimal>(), data["currency"]!.GetValue<string>(), data["cause"]!.GetValue<string>()),
                Is.EqualTo((OrderId, 100L, 100L, 0.04m, "EUR", "job")));
            Assert.That(data.ContainsKey("node_id") || data.ContainsKey("node") || data.ContainsKey("peer"), Is.False, "the renter is never told the node");
            Assert.That(_stream.Appended.Where(a => a.TenantId == Host), Is.Empty, "the node's operator is not told what the renter was billed");
            var admin = ToldAdmin("RunMetered").Single().Envelope["data"]!.AsObject();
            Assert.That((admin["account"]!.GetValue<string>(), admin["node_id"]!.GetValue<string>(), admin["cost"]!.GetValue<decimal>()), Is.EqualTo((Orderer, NodeId, 0.04m)),
                "the admin feed is told it as every order's fact, with the account and the node");
        });
    }

    [Test]
    public void An_order_its_node_ended_after_its_start_reads_as_billed_nothing()
    {
        Queue();
        Place();
        Fact("JobStarted", "f-1", new JsonObject { ["job"] = "job-7" }, T0.AddSeconds(5));
        Send(new JobFailedV1 { Reason = SynchroniserService.NodeLostReason, EndedAt = T0.AddSeconds(55) }, OrderId, Orderer, T0.AddSeconds(55));
        Metered(50, 0, "node", 0, T0.AddSeconds(55));
        Assert.That((Order.MeteredSeconds, Order.BilledSeconds, Order.BilledMillionths, Order.MeteredCause, Order.Outcome), Is.EqualTo(((long?)50, (long?)0, (long?)0, "node", OrderOutcomes.Lost)));
    }

    // ── an order ──

    [Test]
    public void A_finished_order_keeps_what_its_job_exited_with()
    {
        Queue();
        Place();
        Fact("JobStarted", "f-1", new JsonObject { ["job"] = "job-7" }, T0.AddSeconds(5));
        Assert.That(Order.ExitCode, Is.Null);
        Fact("JobFinished", "f-2", new JsonObject { ["job"] = "job-7", ["exit_code"] = 1 }, T0.AddSeconds(65));
        Assert.That((Order.Outcome, Order.ExitCode), Is.EqualTo(("finished", (int?)1)));
    }

    [Test]
    public void An_order_an_agent_placed_keeps_the_key_it_was_sent_with_and_one_taken_before_keeps_none()
    {
        var evt = new JobQueuedV1
        {
            TenantId = Orderer, Size = "gpu-24g", Image = "ghcr.io/example/train:1.2", Args = [], MemoryBytes = 25769803776, ComputeApi = "cuda",
            PricePerSecond = 0.0004, Currency = "EUR", SenderId = Orderer, SenderKind = "agent", QueuedAt = T0
        };
        var (data, meta) = Events.Of(evt, OrderId, Orderer, T0, new Dictionary<string, string> { ["sender-id"] = Orderer, ["sender-kind"] = "agent", ["sender-key"] = "k-2", ["sender-key-label"] = "ci runner" });
        _sut.ProcessEventAppeared(evt.GetType().Name, data, meta);
        Assert.That((Order.SenderKey, Order.SenderKeyLabel), Is.EqualTo(((string?)"k-2", (string?)"ci runner")), "Windlet.Ui#184");

        Send(evt, "order-before", Orderer);
        Assert.That((_store["order-before", Orderer].SenderKey, _store["order-before", Orderer].SenderKeyLabel), Is.EqualTo(((string?)null, (string?)null)));
    }

    [Test]
    public void An_order_is_folded_in_the_ordering_accounts_partition_with_its_receipt_and_told_as_JobQueued()
    {
        Queue();

        Assert.Multiple(() =>
        {
            Assert.That((Order.DocType, Order.TenantId, Order.Phase, Order.Size, Order.Cloud, Order.Attempt), Is.EqualTo((DocTypes.Order, (string?)Orderer, (string?)"queued", (string?)"gpu-24g", (string?)"windlet", (int?)1)));
            Assert.That((Order.PricePerSecond, Order.Currency, Order.DeadlineSeconds, Order.QueuedAt), Is.EqualTo(((double?)0.0004, (string?)"EUR", (int?)600, (DateTime?)T0)));
            Assert.That((Order.Image, Order.ArgsJson, Order.MemoryBytes, Order.ComputeApi, Order.SenderKind), Is.EqualTo(((string?)"ghcr.io/example/train:1.2", (string?)"[\"--epochs\",\"3\"]", (long?)25769803776, (string?)"cuda", (string?)"agent")));
        });
        var (tenant, queued) = Told("JobQueued").Single();
        Assert.Multiple(() =>
        {
            Assert.That(tenant, Is.EqualTo(Orderer));
            Assert.That(queued["source"]!.GetValue<string>(), Is.EqualTo("io.windlet.platform"));
            Assert.That(queued["correlationid"]!.GetValue<string>(), Is.EqualTo(OrderId));
            Assert.That(queued["id"], Is.Null, "the stream's offset is its id");
            Assert.That(queued["data"]!["receipt"]!["price_per_second"]!.GetValue<double>(), Is.EqualTo(0.0004));
            Assert.That(queued["windletnode"], Is.Null);
        });
        Assert.That(_stream.Appended.Where(a => a.TenantId != SynchroniserService.AdminFeed).Select(a => a.Envelope["type"]!.GetValue<string>()), Is.EqualTo(new[] { "JobQueued" }));
        Assert.That(Order.HostMemoryBytes, Is.Null, "the first version has no host memory floor");
    }

    [Test]
    public void An_order_queued_on_the_second_version_is_folded_the_same_with_its_host_memory_floor()
    {
        Send(new JobQueuedV2
        {
            TenantId = Orderer, Size = "large", Image = "ghcr.io/example/train:1.2", Args = ["--epochs", "3"], DeadlineSeconds = 600, MemoryBytes = 34359738368,
            ComputeApi = "cuda", ComputeVersion = "12.8", HostMemoryBytes = 68719476736, PricePerSecond = 0.00019, Currency = "EUR", SenderId = Orderer,
            SenderKind = "agent", QueuedAt = T0
        }, OrderId, Orderer);

        Assert.Multiple(() =>
        {
            Assert.That((Order.DocType, Order.TenantId, Order.Phase, Order.Size, Order.QueuedAt), Is.EqualTo((DocTypes.Order, (string?)Orderer, (string?)"queued", (string?)"large", (DateTime?)T0)));
            Assert.That((Order.MemoryBytes, Order.ComputeApi, Order.ComputeVersion, Order.HostMemoryBytes), Is.EqualTo(((long?)34359738368, (string?)"cuda", (string?)"12.8", (long?)68719476736)));
            Assert.That((Order.PricePerSecond, Order.Currency, Order.DeadlineSeconds, Order.SenderKind), Is.EqualTo(((double?)0.00019, (string?)"EUR", (int?)600, (string?)"agent")));
        });
        Assert.That(Told("JobQueued").Single().Envelope["data"]!["size"]!.GetValue<string>(), Is.EqualTo("large"), "told as any order taken");
    }

    [Test]
    public void A_placement_tells_the_node_the_host_memory_floor_it_caps_the_orders_container_at_and_none_for_an_order_queued_without_one()
    {
        Send(new JobQueuedV2
        {
            TenantId = Orderer, Size = "medium", Image = "ghcr.io/example/train:1.2", MemoryBytes = 25769803776, ComputeApi = "cuda", ComputeVersion = "12.8",
            HostMemoryBytes = 34359738368, PricePerSecond = 0.00011, Currency = "EUR", SenderId = Orderer, SenderKind = "agent", QueuedAt = T0
        }, OrderId, Orderer);
        Place();

        Assert.That(Told("JobPlaced").Select(p => p.Envelope["data"]!["host_memory_bytes"]!.GetValue<long>()), Is.EqualTo(new[] { 34359738368L, 34359738368L }),
            "the orderer's copy and the node's: the size's floor, no hardware");

        _stream.Appended.Clear();
        Send(new JobFailedV1 { Reason = "stopped", EndedAt = T0.AddSeconds(3) }, OrderId, Orderer, T0.AddSeconds(3));
        var earlier = Guid.NewGuid().ToString();
        Send(new JobQueuedV1
        {
            TenantId = Orderer, Size = "small", Image = "ghcr.io/example/train:1.2", MemoryBytes = 8589934592, ComputeApi = "cuda", ComputeVersion = "12",
            PricePerSecond = 0.00004, Currency = "EUR", SenderId = Orderer, SenderKind = "agent", QueuedAt = T0
        }, earlier, Orderer);
        Send(new JobPlacedV1 { NodeId = NodeId, Node = "lab-a", NodeTenantId = Host, Device = "gpu-0", PlacedAt = T0.AddSeconds(4) }, earlier, Orderer, T0.AddSeconds(4));
        Assert.That(Told("JobPlaced").Select(p => p.Envelope["data"]!.AsObject().ContainsKey("host_memory_bytes")), Is.EqualTo(new[] { false, false }),
            "an order queued before the floors names none, so the node gives it its own fallback");
    }

    [Test]
    public void Every_fact_reaches_the_stream_only_once_its_document_is_searchable_where_the_API_reads_it_by_a_search()
    {
        var searchableWhenTold = new List<(string Type, string[] Searchable)>();
        _stream.OnAppend = (tenant, envelope) => { if (tenant != SynchroniserService.AdminFeed) searchableWhenTold.Add((envelope["type"]!.GetValue<string>(), _store.MadeSearchable.ToArray())); };
        Queue();
        Place();
        Fact("JobStarted", "f-1");
        Send(new NodeRegisteredV1 { TenantId = Host, Name = "lab-a", KeyHash = new string('a', 64), RegisteredAt = T0 }, NodeId, Host, T0);
        _store.MadeSearchable.Clear();
        Send(new NodeStateChangedV1 { State = "up", ChangedAt = T0.AddSeconds(10) }, NodeId, Host, T0.AddSeconds(10));

        Assert.That(searchableWhenTold.Select(t => t.Type), Is.EqualTo(new[] { "JobQueued", "JobPlaced", "JobPlaced", "NodeChanged", "JobStarted", "NodeChanged", "NodeChanged", "NodeStateChanged" }));
        Assert.That(searchableWhenTold[6].Searchable, Does.Contain(Host), "the node's key, searchable before the account re-reads it");
        Assert.That(searchableWhenTold.Take(6).All(t => t.Searchable.Contains(Orderer)), Is.True, "a node that hears JobPlaced finds its order placed");
        Assert.That(searchableWhenTold.Last().Searchable, Does.Contain(Host), "the node's state, searchable before it is told");
    }

    [Test]
    public void An_order_moving_on_another_accounts_node_tells_its_operator_NodeChanged_by_the_node_never_the_order_nor_its_metering()
    {
        Queue();
        Place();
        Fact("JobStarted", "f-1");
        Metered(60, 60, "interval", 24000, T0.AddSeconds(65));
        Send(new JobRequeuedV1 { NodeId = NodeId, Reason = "the node that ran it was stopped by its owner", Attempt = 2, RequeuedAt = T0.AddSeconds(90) }, OrderId, Orderer, T0.AddSeconds(90));

        var told = _stream.Appended.Where(a => a.TenantId == Host && a.Envelope["type"]!.GetValue<string>() == "NodeChanged").Select(a => a.Envelope).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(told.Select(e => e["data"]!["event"]!.GetValue<string>()), Is.EqualTo(new[] { "JobPlaced", "NodeFactReported", "JobRequeued" }), "placed, started and left; never metered");
            Assert.That(told.Select(e => e["correlationid"]!.GetValue<string>()), Is.All.EqualTo(NodeId));
            Assert.That(told.Select(e => e["data"]!["node"]!.GetValue<string>()), Is.All.EqualTo("lab-a"));
            Assert.That(told.Select(e => e.ToJsonString()), Is.All.Not.Contain(OrderId).And.All.Not.Contain(Orderer), "neither the order nor its account");
            Assert.That(told.Select(e => (e["windletnode"], e["windletaudience"])), Is.All.EqualTo(((JsonNode?)null, (JsonNode?)null)), "the operator's person reads it, not the node");
        });
    }

    [Test]
    public void The_operator_hears_another_accounts_order_end_on_its_node_but_never_its_output_and_the_admin_feed_is_still_told_last()
    {
        Queue();
        Place();
        Fact("JobStarted", "f-1");
        Send(new JobStoppedV1 { Reason = "stopped by its client", EndedAt = T0.AddSeconds(30) }, OrderId, Orderer, T0.AddSeconds(30));
        Send(new OutputsStoredV1 { Bytes = 4096, Files = [new OutputFile { Path = "a", Bytes = 1 }], FileCount = 1, Seconds = 3, StoredAt = T0.AddSeconds(40) }, OrderId, Orderer, T0.AddSeconds(40));

        Assert.That(_stream.Appended.Where(a => a.TenantId == Host && a.Envelope["type"]!.GetValue<string>() == "NodeChanged").Select(a => a.Envelope["data"]!["event"]!.GetValue<string>()),
            Is.EqualTo(new[] { "JobPlaced", "NodeFactReported", "JobStopped" }), "the result is the renter's");
        Assert.That(_stream.Appended.Last().TenantId, Is.EqualTo(SynchroniserService.AdminFeed));
        var factTold = _stream.Appended.SkipWhile(a => a.Envelope["type"]!.GetValue<string>() != "JobStarted").Take(3).Select(a => (a.TenantId, a.Envelope["type"]!.GetValue<string>()));
        Assert.That(factTold, Is.EqualTo(new[] { (Orderer, "JobStarted"), (Host, "NodeChanged"), (SynchroniserService.AdminFeed, "JobStarted") }), "a node fact's append ends with the admin feed's copy");
    }

    [Test]
    public void An_order_on_the_accounts_own_node_tells_no_operator_NodeChanged()
    {
        Queue();
        Place(nodeTenant: Orderer);
        Fact("JobStarted", "f-1");

        Assert.That(Told("NodeChanged"), Is.Empty, "the account reads the order's facts themselves");
    }

    [Test]
    public void A_node_fact_that_is_no_CloudEvent_tells_the_orderer_OrderChanged_and_the_operator_NodeChanged_in_one_append()
    {
        Queue();
        Place();
        _stream.Appended.Clear();
        _stream.Positions.Clear();
        Send(new NodeFactReportedV1 { NodeId = NodeId, FactId = "f-9", FactType = "JobStarted", Fact = "not json", ReportedAt = T0.AddSeconds(5) }, OrderId, Orderer, T0.AddSeconds(5));

        Assert.That(_stream.Appended.Select(a => (a.TenantId, a.Envelope["type"]!.GetValue<string>())), Is.EqualTo(new[] { (Orderer, "OrderChanged"), (Host, "NodeChanged") }));
        Assert.That(_stream.Positions, Has.Count.EqualTo(1));
        Assert.That(Told("OrderChanged").Single().Envelope["data"]!.AsObject().Select(p => (p.Key, p.Value!.GetValue<string>())), Is.EqualTo(new[] { ("order", OrderId), ("event", "NodeFactReported") }));
    }

    [Test]
    public void A_placement_on_the_accounts_own_node_is_addressed_to_it_on_the_accounts_stream_with_what_to_run()
    {
        Queue();
        Place(nodeTenant: Orderer);

        Assert.That((Order.NodeId, Order.NodeName, Order.NodeTenantId, Order.Device, Order.PlacedAt), Is.EqualTo(((string?)NodeId, (string?)"lab-a", (string?)Orderer, (string?)"gpu-0", (DateTime?)T0.AddSeconds(2))));
        var (tenant, placed) = Told("JobPlaced").Single();
        Assert.Multiple(() =>
        {
            Assert.That(tenant, Is.EqualTo(Orderer));
            Assert.That(placed["windletnode"]!.GetValue<string>(), Is.EqualTo(NodeId));
            Assert.That(placed["windletaudience"], Is.Null);
            var data = placed["data"]!;
            Assert.That((data["order"]!.GetValue<string>(), data["peer"]!.GetValue<string>(), data["device"]!.GetValue<string>(), data["image"]!.GetValue<string>()),
                Is.EqualTo((OrderId, "lab-a", "gpu-0", "ghcr.io/example/train:1.2")));
            Assert.That(data["args"]!.AsArray().Select(a => a!.GetValue<string>()), Is.EqualTo(new[] { "--epochs", "3" }));
            Assert.That((data["memory_bytes"]!.GetValue<long>(), data["deadline_seconds"]!.GetValue<int>()), Is.EqualTo((25769803776L, 600)));
        });
    }

    [Test]
    public void A_placement_on_another_accounts_node_is_told_to_the_orderer_unaddressed_and_to_the_node_alone_on_its_account()
    {
        Queue();
        Place();

        var placed = Told("JobPlaced");
        Assert.That(placed.Select(p => p.TenantId), Is.EqualTo(new[] { Orderer, Host }));
        Assert.Multiple(() =>
        {
            Assert.That(placed[0].Envelope["windletnode"], Is.Null, "the orderer's stream never addresses another account's node");
            Assert.That(placed[1].Envelope["windletnode"]!.GetValue<string>(), Is.EqualTo(NodeId));
            Assert.That(placed[1].Envelope["windletaudience"]!.GetValue<string>(), Is.EqualTo("node"), "kept to the node's credential: the host's person and agent never read the order");
            Assert.That((placed[0].Envelope["data"]!["peer"], placed[0].Envelope["data"]!["device"]), Is.EqualTo(((JsonNode?)null, (JsonNode?)null)),
                "another account's node is opaque to the orderer: neither its name nor its device");
            Assert.That(placed[1].Envelope["data"]!["peer"]!.GetValue<string>(), Is.EqualTo("lab-a"), "the node's own copy names it");
        });
        Assert.That(Told("NodeChanged").Select(t => (t.TenantId, t.Envelope["data"]!["event"]!.GetValue<string>())), Is.EqualTo(new[] { (Host, "JobPlaced") }), "the operator's get-node lists it");
        Send(new JobStoppingV1 { Reason = "stopped by its client", AskedAt = T0.AddSeconds(9) }, OrderId, Orderer, T0.AddSeconds(9));
        Assert.That(Told("JobStopping")[0].Envelope["data"]!["peer"], Is.Null);
    }

    [Test]
    public void The_nodes_facts_move_the_order_and_are_retold_verbatim_under_the_orders_correlation()
    {
        Queue();
        Place(nodeTenant: Orderer);
        Fact("ImagePulling", "f-1", at: T0.AddSeconds(3));
        Assert.That(Order.Phase, Is.EqualTo("pulling"));
        Fact("JobStarted", "f-2", at: T0.AddSeconds(5));
        Assert.That((Order.Phase, Order.StartedAt, Order.Job), Is.EqualTo(((string?)"running", (DateTime?)T0.AddSeconds(5), (string?)"job-7")));
        Fact("JobFinished", "f-3", new JsonObject { ["job"] = "job-7", ["exit_code"] = 0 }, T0.AddSeconds(65));
        Assert.That((Order.Phase, Order.Outcome, Order.EndedAt), Is.EqualTo(((string?)"ended", (string?)"finished", (DateTime?)T0.AddSeconds(65))));

        var (tenant, started) = Told("JobStarted").Single();
        Assert.Multiple(() =>
        {
            Assert.That(tenant, Is.EqualTo(Orderer));
            Assert.That(started["source"]!.GetValue<string>(), Is.EqualTo("windlet-node/lab-a"), "the node's own source");
            Assert.That(started["correlationid"]!.GetValue<string>(), Is.EqualTo(OrderId));
            Assert.That(started["id"], Is.Null, "the node's id gives way to the stream's offset");
            Assert.That(started["windletnode"]!.GetValue<string>(), Is.EqualTo(NodeId), "the account's own node reads its own facts back");
        });
        Assert.That(Told("JobFinished").Single().Envelope["data"]!["exit_code"]!.GetValue<int>(), Is.EqualTo(0));
    }

    [Test]
    public void A_fact_of_a_node_of_another_account_is_retold_on_the_orderers_stream_unaddressed()
    {
        Queue();
        Place();
        Fact("JobStarted", "f-2");
        var started = Told("JobStarted").Single();
        Assert.That((started.TenantId, started.Envelope["windletnode"]), Is.EqualTo((Orderer, (JsonNode?)null)));
        Assert.That((started.Envelope["source"]!.GetValue<string>(), started.Envelope["data"]!["peer"], started.Envelope["data"]!["job"]!.GetValue<string>()),
            Is.EqualTo(("windlet-node", (JsonNode?)null, "job-7")), "the fact is told, the node that told it is not named");
    }

    [Test]
    public void An_order_whose_node_was_lost_ends_lost_and_the_node_hears_its_end()
    {
        Queue();
        Place();
        Fact("JobStarted", "f-2");
        Send(new JobFailedV1 { Reason = SynchroniserService.NodeLostReason, EndedAt = T0.AddMinutes(3) }, OrderId, Orderer, T0.AddMinutes(3));

        Assert.That((Order.Phase, Order.Outcome, Order.Reason), Is.EqualTo(((string?)"ended", (string?)"lost", (string?)SynchroniserService.NodeLostReason)));
        Assert.That(Told("JobFailed").Select(f => f.TenantId), Is.EqualTo(new[] { Orderer, Host }));
        Assert.That(Told("JobFailed")[0].Envelope["data"]!["reason"]!.GetValue<string>(), Is.EqualTo(SynchroniserService.NodeLostReason));
        Assert.That((Told("JobFailed")[0].Envelope["data"]!["peer"], Told("JobFailed")[1].Envelope["data"]!["peer"]!.GetValue<string>()), Is.EqualTo(((JsonNode?)null, "lab-a")),
            "the orderer is not told which node, the node's own copy names it");
    }

    [Test]
    public void An_order_its_node_failed_before_the_start_is_queued_again_off_the_node_and_the_node_alone_is_told_to_stop_it()
    {
        Queue();
        Place();
        _stream.Appended.Clear();
        _stream.Positions.Clear();
        Send(new JobRequeuedV1 { NodeId = NodeId, Reason = "the node that ran it was stopped by its owner", Attempt = 2, RequeuedAt = T0.AddSeconds(20) }, OrderId, Orderer, T0.AddSeconds(20));

        Assert.Multiple(() =>
        {
            Assert.That((Order.Phase, Order.Attempt, Order.RequeuedAt, Order.QueuedAt), Is.EqualTo(((string?)"queued", (int?)2, (DateTime?)T0.AddSeconds(20), (DateTime?)T0)));
            Assert.That((Order.NodeId, Order.NodeName, Order.NodeTenantId, Order.Device, Order.PlacedAt), Is.EqualTo(((string?)null, (string?)null, (string?)null, (string?)null, (DateTime?)null)));
            var attempt = JsonNode.Parse(Order.AttemptsJson!)!.AsArray().Single()!;
            Assert.That((attempt["attempt"]!.GetValue<int>(), attempt["reason"]!.GetValue<string>(), attempt["node_id"]!.GetValue<string>()), Is.EqualTo((1, "the node that ran it was stopped by its owner", NodeId)));

            var stop = Told("JobStopping").Single();
            Assert.That((stop.TenantId, stop.Envelope["windletnode"]!.GetValue<string>(), stop.Envelope["windletaudience"]!.GetValue<string>(), stop.Envelope["data"]!["peer"]!.GetValue<string>()),
                Is.EqualTo((Host, NodeId, "node", "lab-a")), "the node that failed it stops what it may still pull; no one else reads it");
            var queued = Told("JobQueued").Single();
            Assert.That((queued.TenantId, queued.Envelope["data"]!["attempt"]!.GetValue<int>(), queued.Envelope["data"]!["reason"]!.GetValue<string>()),
                Is.EqualTo((Orderer, 2, "the node that ran it was stopped by its owner")));
            Assert.That(queued.Envelope.ContainsKey("windletnode") || queued.Envelope["data"]!.AsObject().ContainsKey("peer"), Is.False, "the orderer is not told which node");
            Assert.That(ToldAdmin("JobQueued").Single().Envelope["data"]!["node_id"]!.GetValue<string>(), Is.EqualTo(NodeId), "the administrator sees which node failed it");
            Assert.That(_stream.Positions, Has.Count.EqualTo(1), "all it tells in one append");
            Assert.That(Told("NodeChanged").Select(t => (t.TenantId, t.Envelope["data"]!["event"]!.GetValue<string>())), Is.EqualTo(new[] { (Host, "JobRequeued") }), "the operator's get-node no longer lists it");
        });

        _stream.Appended.Clear();
        Send(new JobRequeuedV1 { NodeId = NodeId, Reason = "the node that ran it was stopped by its owner", Attempt = 2, RequeuedAt = T0.AddSeconds(20) }, OrderId, Orderer, T0.AddSeconds(20));
        Assert.That(JsonNode.Parse(Order.AttemptsJson!)!.AsArray(), Has.Count.EqualTo(1), "delivered again: the attempt is kept once");
        Assert.That((Told("JobStopping").Single().TenantId, Told("JobQueued").Single().Envelope["data"]!["attempt"]!.GetValue<int>()), Is.EqualTo((Host, 2)),
            "and told again, the node's stop with it, for a stream behind the document");

        Place();
        Assert.That(Order.NodeId, Is.Null, "the first attempt's placement delivered again: the node failed it since, so it stays queued");
        const string other = "4a5b6c7d-8e9f-4a0b-9c1d-2e3f4a5b6c7d";
        Send(new JobPlacedV1 { NodeId = other, Node = "lab-b", NodeTenantId = Host, Device = "gpu-0", PlacedAt = T0.AddSeconds(30) }, OrderId, Orderer, T0.AddSeconds(30));
        Send(new JobRequeuedV1 { NodeId = NodeId, Reason = "the node that ran it was stopped by its owner", Attempt = 2, RequeuedAt = T0.AddSeconds(20) }, OrderId, Orderer, T0.AddSeconds(20));
        Assert.That((Order.Attempt, Order.NodeId), Is.EqualTo(((int?)2, (string?)other)), "placed since: a redelivery leaves the placement");
        Send(new JobRequeuedV1 { NodeId = other, Reason = SynchroniserService.NodeLostReason, Attempt = 3, RequeuedAt = T0.AddSeconds(40) }, OrderId, Orderer, T0.AddSeconds(40));
        Assert.That(JsonNode.Parse(Order.AttemptsJson!)!.AsArray().Select(a => a!["attempt"]!.GetValue<int>()), Is.EqualTo(new[] { 1, 2 }));
        Send(new JobFailedV1 { Reason = SynchroniserService.NodeLostReason + "; it was placed on 3 nodes and none could run it, so nothing was billed: order it again later", EndedAt = T0.AddSeconds(60) }, OrderId, Orderer, T0.AddSeconds(60));
        Assert.That((Order.Phase, Order.Outcome), Is.EqualTo(((string?)"ended", (string?)"lost")), "its last node lost: lost");
    }

    [Test]
    public void An_order_no_node_took_fails_with_its_reason_and_tells_no_node()
    {
        Queue();
        Send(new JobFailedV1 { Reason = "no node could take it before its deadline", EndedAt = T0.AddMinutes(10) }, OrderId, Orderer, T0.AddMinutes(10));
        Assert.That((Order.Outcome, Order.Reason, Order.EndedAt), Is.EqualTo(((string?)"failed", (string?)"no node could take it before its deadline", (DateTime?)T0.AddMinutes(10))));
        Assert.That(Told("JobFailed").Select(f => f.TenantId), Is.EqualTo(new[] { Orderer }));
    }

    [Test]
    public void A_stop_asks_the_node_and_the_markets_JobStopped_ends_the_order()
    {
        Queue();
        Place(nodeTenant: Orderer);
        Send(new JobStoppingV1 { Reason = "stopped by its client", AskedAt = T0.AddSeconds(30) }, OrderId, Orderer, T0.AddSeconds(30));
        Assert.That(Order.StoppingSince, Is.EqualTo(T0.AddSeconds(30)));
        Assert.That(Told("JobStopping").Single().Envelope["windletnode"]!.GetValue<string>(), Is.EqualTo(NodeId));

        Send(new JobStoppedV1 { Reason = "stopped by its client; the node did not confirm in time", EndedAt = T0.AddSeconds(61) }, OrderId, Orderer, T0.AddSeconds(61));
        Assert.That((Order.Outcome, Order.Reason), Is.EqualTo(((string?)"stopped", (string?)"stopped by its client; the node did not confirm in time")));
    }

    [Test]
    public void A_fact_about_an_order_never_taken_is_logged_and_folds_nothing()
    {
        Place();
        Assert.That(_store.OfType(DocTypes.Order), Is.Empty);
        Assert.That(_stream.Appended, Is.Empty);
        Assert.That(_log.Errors, Has.Some.Contains("JobPlacedV1"));
    }

    // ── a node ──

    [Test]
    public void A_node_is_folded_in_its_operators_partition_with_its_keys_hash_and_comes_up()
    {
        Send(new NodeRegisteredV1 { TenantId = Host, Name = "lab-a", KeyHash = new string('a', 64), RegisteredAt = T0 }, NodeId, Host);
        Assert.That((Node().DocType, Node().Name, Node().State, Node().KeyHash, Node().RegisteredAt),
            Is.EqualTo((DocTypes.Node, (string?)"lab-a", (string?)"registered", (string?)new string('a', 64), (DateTime?)T0)));

        Send(new NodeStateChangedV1 { State = "up", ChangedAt = T0.AddSeconds(10) }, NodeId, Host, T0.AddSeconds(10));
        Assert.That((Node().State, Node().Applies), Is.EqualTo(((string?)"up", T0.AddSeconds(10))));

        var (tenant, changed) = Told("NodeStateChanged").Single();
        Assert.Multiple(() =>
        {
            Assert.That(tenant, Is.EqualTo(Host));
            Assert.That(changed["correlationid"]!.GetValue<string>(), Is.EqualTo(NodeId), "the node reads its own state by its id");
            Assert.That((changed["data"]!["node"]!.GetValue<string>(), changed["data"]!["state"]!.GetValue<string>()), Is.EqualTo(("lab-a", "up")));
        });
        Assert.That(_stream.Appended.Where(a => a.TenantId == Host).Select(a => a.Envelope["type"]!.GetValue<string>()), Is.EqualTo(new[] { "NodeChanged", "NodeStateChanged" }),
            "registered, then up: the state is told as its own fact");
    }

    [Test]
    public void A_nodes_key_replaced_then_revoked_leaves_it_with_none()
    {
        Send(new NodeRegisteredV1 { TenantId = Host, Name = "lab-a", KeyHash = new string('a', 64), RegisteredAt = T0 }, NodeId, Host);
        Send(new NodeKeyReplacedV1 { KeyHash = new string('b', 64), ReplacedAt = T0.AddMinutes(1) }, NodeId, Host, T0.AddMinutes(1));
        Assert.That((Node().KeyHash, Node().KeyCreatedAt), Is.EqualTo(((string?)new string('b', 64), (DateTime?)T0.AddMinutes(1))));
        Send(new NodeKeyRevokedV1 { RevokedAt = T0.AddMinutes(2) }, NodeId, Host, T0.AddMinutes(2));
        Assert.That((Node().KeyHash, Node().KeyRevokedAt, Node().KeyCreatedAt), Is.EqualTo(((string?)null, (DateTime?)T0.AddMinutes(2), (DateTime?)T0.AddMinutes(1))), "when the key was issued is kept for the admin's reading of the revoked key");
        var told = Told("NodeChanged").ToList();
        Assert.That(told.Select(t => (t.TenantId, t.Envelope["data"]!["node"]!.GetValue<string>(), t.Envelope["data"]!["event"]!.GetValue<string>())),
            Is.EqualTo(new[] { (Host, "lab-a", "NodeRegistered"), (Host, "lab-a", "NodeKeyReplaced"), (Host, "lab-a", "NodeKeyRevoked") }),
            "the node's account hears each change to its key, so its key page re-reads (Windlet.Ui#136)");
        Assert.That(told.Select(t => t.Envelope.ToJsonString()), Has.None.Contain(new string('a', 64)).And.None.Contain(new string('b', 64)), "never the key's hash");
        Assert.That(told.All(t => t.Envelope["correlationid"]!.GetValue<string>() == NodeId), Is.True);
    }

    [Test]
    public void A_node_lost_is_told_on_its_operators_stream()
    {
        Send(new NodeRegisteredV1 { TenantId = Host, Name = "lab-a", KeyHash = new string('a', 64), RegisteredAt = T0 }, NodeId, Host);
        Send(new NodeStateChangedV1 { State = "up", ChangedAt = T0.AddSeconds(10) }, NodeId, Host, T0.AddSeconds(10));
        Send(new NodeStateChangedV1 { State = "lost", ChangedAt = T0.AddMinutes(5) }, NodeId, Host, T0.AddMinutes(5));
        Assert.That(Node().State, Is.EqualTo("lost"));
        Assert.That(Told("NodeStateChanged").Select(t => t.Envelope["data"]!["state"]!.GetValue<string>()), Is.EqualTo(new[] { "up", "lost" }));
    }

    [Test]
    public void A_node_keeps_the_person_who_first_sent_onboard_node_and_none_for_an_administrators()
    {
        void Onboard(string node, string by, string kind, char hash, DateTime at)
        {
            var evt = new NodeOnboardingStartedV1 { TenantId = Host, Name = node, TokenHash = new string(hash, 64), ExpiresAt = at.AddHours(1), StartedAt = at };
            var (data, meta) = Events.Of(evt, $"{Host}/{node}", Host, at, new Dictionary<string, string> { ["sender-id"] = by, ["sender-kind"] = kind });
            _sut.ProcessEventAppeared(evt.GetType().Name, data, meta);
        }
        Onboard("lab-b", "maria", "agent", 'c', T0);
        Onboard("lab-b", "luca", "person", 'd', T0.AddMinutes(1));
        Assert.That((_store[$"{Host}/lab-b", Host].BroughtOnBy, _store[$"{Host}/lab-b", Host].TokenHash), Is.EqualTo(((string?)"maria", (string?)new string('d', 64))), "Windlet.Ui#223: the first sender holds it");
        Onboard("lab-c", "admin-1", "admin", 'e', T0);
        Assert.That(_store[$"{Host}/lab-c", Host].BroughtOnBy, Is.Null);
    }

    [Test]
    public void A_node_of_the_fleet_is_folded_onboarding_with_its_tokens_hash_then_keyed_opened_closed_and_retired()
    {
        Send(new NodeOnboardingStartedV1 { TenantId = Host, Name = "lab-a", TokenHash = new string('c', 64), ExpiresAt = T0.AddHours(1), StartedAt = T0 }, NodeId, Host);
        Assert.That((Node().DocType, Node().Name, Node().State, Node().Status, Node().TokenHash, Node().ExpiresAt, Node().KeyHash),
            Is.EqualTo((DocTypes.Node, (string?)"lab-a", (string?)"registered", (string?)"onboarding", (string?)new string('c', 64), (DateTime?)T0.AddHours(1), (string?)null)));

        Send(new NodeOnboardingStartedV1 { TenantId = Host, Name = "lab-a", TokenHash = new string('d', 64), ExpiresAt = T0.AddHours(2), StartedAt = T0.AddMinutes(1) }, NodeId, Host, T0.AddMinutes(1));
        Assert.That((Node().TokenHash, Node().ExpiresAt, Node().CreatedAt), Is.EqualTo(((string?)new string('d', 64), (DateTime?)T0.AddHours(2), (DateTime?)T0)), "the token replaced, the node the same");

        Send(new NodeOnboardedV1 { KeyHash = new string('a', 64), OnboardedAt = T0.AddMinutes(2) }, NodeId, Host, T0.AddMinutes(2));
        Assert.That((Node().Status, Node().TokenHash, Node().ExpiresAt, Node().KeyHash, Node().KeyCreatedAt, Node().OnboardedAt),
            Is.EqualTo(((string?)"onboarded", (string?)null, (DateTime?)null, (string?)new string('a', 64), (DateTime?)T0.AddMinutes(2), (DateTime?)T0.AddMinutes(2))));

        Send(new NodeOpenedV1 { OpenedAt = T0.AddMinutes(3) }, NodeId, Host, T0.AddMinutes(3));
        Assert.That(Node().Status, Is.EqualTo("open"));
        Send(new NodeClosedV1 { ClosedAt = T0.AddMinutes(4) }, NodeId, Host, T0.AddMinutes(4));
        Assert.That(Node().Status, Is.EqualTo("closed"));
        Send(new NodeRetiredV1 { RetiredAt = T0.AddMinutes(5) }, NodeId, Host, T0.AddMinutes(5));
        Assert.That((Node().Status, Node().KeyHash, Node().RetiredAt, Node().Applies),
            Is.EqualTo(((string?)"retired", (string?)null, (DateTime?)T0.AddMinutes(5), T0.AddMinutes(5))));
        Assert.That((Node().KeyCreatedAt, Node().KeyRevokedAt), Is.EqualTo(((DateTime?)T0.AddMinutes(2), (DateTime?)T0.AddMinutes(5))), "the key it held ends with the node, and is still known to have been issued");

        var own = _stream.Appended.Where(a => a.TenantId != SynchroniserService.AdminFeed).ToList();
        Assert.That(own.Select(a => (a.TenantId, a.Envelope["type"]!.GetValue<string>(), a.Envelope["data"]!["event"]!.GetValue<string>())),
            Is.EqualTo(new[] { "NodeOnboardingStarted", "NodeOnboardingStarted", "NodeOnboarded", "NodeOpened", "NodeClosed", "NodeRetired" }.Select(e => (Host, "NodeChanged", e))),
            "its account hears each change to its node by name (Windlet.Ui#136); the status itself is the administrators'");
        Assert.That(own.All(a => a.Envelope["windletnode"] is null && a.Envelope["data"]!.AsObject().Count == 2), Is.True, "never addressed to the node, never more than its name and the change");
        Assert.That(_stream.Positions, Has.Count.EqualTo(6), "one append per event, its NodeStatusChanged with it");
        Assert.That(ToldAdmin("NodeStatusChanged").Select(t => (t.Envelope["data"]!["node_id"]!.GetValue<string>(), t.Envelope["data"]!["node"]!.GetValue<string>(), t.Envelope["data"]!["status"]!.GetValue<string>())),
            Is.EqualTo(new[] { (NodeId, "lab-a", "onboarding"), (NodeId, "lab-a", "onboarding"), (NodeId, "lab-a", "onboarded"), (NodeId, "lab-a", "open"), (NodeId, "lab-a", "closed"), (NodeId, "lab-a", "retired") }),
            "each fact's status on the admin feed, a start whose document is already indexed (a token replaced, or a replay over the last index) included");
    }

    [Test]
    public void A_nodes_settings_fold_onto_its_document_and_its_account_hears_of_each()
    {
        Send(new NodeRegisteredV1 { TenantId = Host, Name = "lab-a", KeyHash = new string('a', 64), RegisteredAt = T0 }, NodeId, Host, T0);
        var told = _stream.Appended.Count;
        Send(new NodeSettingSetV1 { Name = "image_bound_bytes", Value = 42949672960, SetAt = T0.AddMinutes(1) }, NodeId, Host, T0.AddMinutes(1));
        Send(new NodeSettingSetV1 { Name = "cpus", Value = 4, SetAt = T0.AddMinutes(2) }, NodeId, Host, T0.AddMinutes(2));
        Assert.That(Node().NodeSettingsJson, Is.EqualTo("{\"cpus\":4,\"image_bound_bytes\":42949672960}"));
        Send(new NodeSettingSetV1 { Name = "cpus", Value = null, SetAt = T0.AddMinutes(3) }, NodeId, Host, T0.AddMinutes(3));
        Assert.That(Node().NodeSettingsJson, Is.EqualTo("{\"image_bound_bytes\":42949672960}"), "a null puts one back and leaves the others");
        Send(new NodeSettingSetV1 { Name = "image_bound_bytes", Value = null, SetAt = T0.AddMinutes(4) }, NodeId, Host, T0.AddMinutes(4));
        Assert.That(Node().NodeSettingsJson, Is.Null, "nothing set is no value at all");
        Assert.That(_stream.Appended.Skip(told).Select(a => (a.TenantId, a.Envelope["type"]!.GetValue<string>())), Is.EqualTo(Enumerable.Repeat((Host, "NodeChanged"), 4)));
    }

    private void AnOpenNodeUp()
    {
        Send(new NodeRegisteredV1 { TenantId = Host, Name = "lab-a", KeyHash = new string('a', 64), RegisteredAt = T0 }, NodeId, Host);
        Send(new NodeOpenedV1 { OpenedAt = T0.AddSeconds(5) }, NodeId, Host, T0.AddSeconds(5));
        Send(new NodeStateChangedV1 { State = "up", ChangedAt = T0.AddSeconds(10) }, NodeId, Host, T0.AddSeconds(10));
    }

    [Test]
    public void A_node_idled_keeps_since_when_and_its_end_clears_it_each_told_to_its_account_once()
    {
        AnOpenNodeUp();
        var told = _stream.Appended.Count;
        var appends = _stream.Positions.Count;
        Send(new NodeIdledV1 { Since = T0.AddMinutes(1), IdledAt = T0.AddMinutes(11) }, NodeId, Host, T0.AddMinutes(11));
        Assert.That((Node().IdleSince, Node().Applies, Node().State, Node().Status), Is.EqualTo(((DateTime?)T0.AddMinutes(1), T0.AddMinutes(11), (string?)"up", (string?)"open")),
            "since when it has had nothing to run, not when it was said");
        Assert.That(_stream.Appended.Skip(told).Select(a => (a.TenantId, a.Envelope["type"]!.GetValue<string>(), a.Envelope["data"]!["node"]!.GetValue<string>(), a.Envelope["data"]!["event"]!.GetValue<string>(), a.Envelope["correlationid"]!.GetValue<string>())),
            Is.EqualTo(new[] { (Host, "NodeChanged", "lab-a", "NodeIdled", NodeId) }), "its account alone, once: its status has not changed, so the admin feed hears nothing");

        Send(new NodeStateChangedV1 { State = "up", ChangedAt = T0.AddMinutes(12) }, NodeId, Host, T0.AddMinutes(12));
        Assert.That(Node().IdleSince, Is.EqualTo(T0.AddMinutes(1)), "a node told up again is as idle as it was");

        told = _stream.Appended.Count;
        Send(new NodeIdleEndedV1 { EndedAt = T0.AddMinutes(20) }, NodeId, Host, T0.AddMinutes(20));
        Assert.That((Node().IdleSince, Node().Applies), Is.EqualTo(((DateTime?)null, T0.AddMinutes(20))));
        Assert.That(_stream.Appended.Skip(told).Select(a => (a.TenantId, a.Envelope["type"]!.GetValue<string>(), a.Envelope["data"]!["event"]!.GetValue<string>())),
            Is.EqualTo(new[] { (Host, "NodeChanged", "NodeIdleEnded") }));
        Assert.That(_stream.Positions, Has.Count.EqualTo(appends + 3), "one append per event");
    }

    [TestCase("closed")]
    [TestCase("retired")]
    [TestCase("lost")]
    [TestCase("registered")]
    public void An_idle_node_closed_retired_or_no_longer_up_is_idle_no_longer_in_the_same_telling(string how)
    {
        AnOpenNodeUp();
        Send(new NodeIdledV1 { Since = T0.AddMinutes(1), IdledAt = T0.AddMinutes(11) }, NodeId, Host, T0.AddMinutes(11));
        Assert.That(Node().IdleSince, Is.Not.Null);
        var appends = _stream.Positions.Count;
        var told = _stream.Appended.Count;
        var at = T0.AddMinutes(15);
        object evt = how switch
        {
            "closed" => new NodeClosedV1 { ClosedAt = at },
            "retired" => new NodeRetiredV1 { RetiredAt = at },
            _ => new NodeStateChangedV1 { State = how, ChangedAt = at }
        };
        Send(evt, NodeId, Host, at);
        Assert.That(Node().IdleSince, Is.Null);
        Assert.That(_stream.Positions, Has.Count.EqualTo(appends + 1), "the fold's one append, no second telling for the idleness gone");
        Assert.That(_stream.Appended.Skip(told).Count(a => a.TenantId == Host), Is.EqualTo(1));
    }

    [Test]
    public void An_idle_fact_about_a_node_never_declared_makes_no_document_and_tells_nothing()
    {
        Send(new NodeIdledV1 { Since = T0, IdledAt = T0.AddMinutes(10) }, NodeId, Host, T0.AddMinutes(10));
        Send(new NodeIdleEndedV1 { EndedAt = T0.AddMinutes(11) }, NodeId, Host, T0.AddMinutes(11));
        Assert.That(_store.OfType(DocTypes.Node), Is.Empty);
        Assert.That(_stream.Appended, Is.Empty);
        Assert.That(_log.Errors, Has.Some.Contains("NodeIdledV1").And.Some.Contains("NodeIdleEndedV1"));
    }

    [Test]
    public void An_idle_fact_delivered_again_leaves_its_node_as_it_is()
    {
        AnOpenNodeUp();
        Send(new NodeIdledV1 { Since = T0.AddMinutes(1), IdledAt = T0.AddMinutes(11) }, NodeId, Host, T0.AddMinutes(11));
        var first = System.Text.Json.JsonSerializer.Serialize(Node());
        Send(new NodeIdledV1 { Since = T0.AddMinutes(1), IdledAt = T0.AddMinutes(11) }, NodeId, Host, T0.AddMinutes(11));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(Node()), Is.EqualTo(first));

        Send(new NodeIdleEndedV1 { EndedAt = T0.AddMinutes(20) }, NodeId, Host, T0.AddMinutes(20));
        var ended = System.Text.Json.JsonSerializer.Serialize(Node());
        Send(new NodeIdleEndedV1 { EndedAt = T0.AddMinutes(20) }, NodeId, Host, T0.AddMinutes(20));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(Node()), Is.EqualTo(ended));
        Assert.That(Node().IdleSince, Is.Null);
        Assert.That(Told("NodeChanged").Select(t => t.Envelope["data"]!["event"]!.GetValue<string>()).Where(e => e.StartsWith("NodeIdle")),
            Is.EqualTo(new[] { "NodeIdled", "NodeIdled", "NodeIdleEnded", "NodeIdleEnded" }),
            "offered again as every node fold is: the change stream tells only what is past its own checkpoint (ChangeQueue)");
    }

    [Test]
    public void A_lifecycle_fact_about_a_node_never_declared_is_logged_as_a_gap()
    {
        Send(new NodeOpenedV1 { OpenedAt = T0 }, NodeId, Host);
        Assert.That(_store.OfType(DocTypes.Node), Is.Empty);
        Assert.That(_log.Errors, Has.Some.Contains("NodeOpenedV1"));
    }

    // ── the admin feed ──

    private const string Admin = SynchroniserService.AdminFeed;

    [Test]
    public void An_order_taken_is_told_on_the_admin_feed_with_its_account_and_no_node()
    {
        Queue();

        var (_, queued) = ToldAdmin("JobQueued").Single();
        Assert.Multiple(() =>
        {
            Assert.That(queued["source"]!.GetValue<string>(), Is.EqualTo("io.windlet.platform"));
            Assert.That(queued["correlationid"]!.GetValue<string>(), Is.EqualTo(OrderId));
            Assert.That(queued["data"]!["account"]!.GetValue<string>(), Is.EqualTo(Orderer));
            Assert.That(queued["data"]!.AsObject().ContainsKey("node_id"), Is.False);
            Assert.That(queued["data"]!.AsObject().ContainsKey("args"), Is.False);
        });
    }

    [Test]
    public void A_placement_is_told_on_the_admin_feed_with_the_account_the_node_and_its_device_and_never_the_args_whichever_node_it_is_on()
    {
        Queue();
        Place();
        Place(nodeTenant: Orderer);

        var placed = ToldAdmin("JobPlaced");
        Assert.That(placed, Has.Count.EqualTo(2));
        foreach (var (_, envelope) in placed)
        {
            var data = envelope["data"]!.AsObject();
            Assert.Multiple(() =>
            {
                Assert.That((data["account"]!.GetValue<string>(), data["node_id"]!.GetValue<string>(), data["peer"]!.GetValue<string>(), data["device"]!.GetValue<string>()), Is.EqualTo((Orderer, NodeId, "lab-a", "gpu-0")));
                Assert.That(data.ContainsKey("args"), Is.False);
                Assert.That(envelope["windletnode"], Is.Null);
                Assert.That(envelope["windletaudience"], Is.Null);
            });
        }
        Assert.That(Told("JobPlaced").Select(p => p.Envelope["data"]!.AsObject().ContainsKey("account")), Is.All.False, "the account's own copies are as they were");
    }

    [Test]
    public void A_nodes_facts_and_the_markets_ends_are_told_on_the_admin_feed_as_the_platforms_own_with_account_and_node()
    {
        Queue();
        Place();
        Fact("JobStarted", "f-1", new JsonObject { ["job"] = "job-7", ["peer"] = "lab-a", ["device"] = "gpu-0", ["args"] = new JsonArray("--secret") });
        Send(new JobStoppingV1 { Reason = "stopped by its client", AskedAt = T0.AddSeconds(9) }, OrderId, Orderer, T0.AddSeconds(9));
        Send(new JobFailedV1 { Reason = SynchroniserService.NodeLostReason, EndedAt = T0.AddSeconds(20) }, OrderId, Orderer, T0.AddSeconds(20));

        foreach (var type in new[] { "JobStarted", "JobStopping", "JobFailed" })
        {
            var (_, envelope) = ToldAdmin(type).Single();
            var data = envelope["data"]!.AsObject();
            Assert.Multiple(() =>
            {
                Assert.That(envelope["source"]!.GetValue<string>(), Is.EqualTo("io.windlet.platform"), type);
                Assert.That(envelope["correlationid"]!.GetValue<string>(), Is.EqualTo(OrderId), type);
                Assert.That((data["account"]!.GetValue<string>(), data["node_id"]!.GetValue<string>()), Is.EqualTo((Orderer, NodeId)), type);
                Assert.That(data.ContainsKey("args"), Is.False, type);
            });
        }
        Assert.That(ToldAdmin("JobStarted").Single().Envelope["data"]!["peer"]!.GetValue<string>(), Is.EqualTo("lab-a"));
        Assert.That(Told("JobStarted").Single().Envelope["source"]!.GetValue<string>(), Is.EqualTo("windlet-node"), "the orderer's copy of another account's node is as it was");
    }

    [Test]
    public void A_node_registered_is_told_on_the_admin_feed_as_fleet_or_hosted_and_a_state_change_with_its_id_for_either()
    {
        Send(new NodeRegisteredV1 { TenantId = Host, Name = "lab-a", KeyHash = new string('a', 64), RegisteredAt = T0 }, NodeId, Host);
        var fleetNode = "2e3d4c5b-6a7f-4e8d-9c0b-1a2f3e4d5c6b";
        Send(new NodeRegisteredV1 { TenantId = "fleet-001", Name = "fleet-a", KeyHash = new string('b', 64), RegisteredAt = T0 }, fleetNode, "fleet-001");
        Send(new NodeStateChangedV1 { State = "up", ChangedAt = T0.AddSeconds(10) }, fleetNode, "fleet-001", T0.AddSeconds(10));

        var registered = ToldAdmin("NodeRegistered");
        Assert.That(registered.Select(r => r.Envelope["data"]!.ToJsonString()), Is.EqualTo(new[]
        {
            $"{{\"node_id\":\"{NodeId}\",\"node\":\"lab-a\",\"owner\":{{\"kind\":\"hosted\",\"account\":\"{Host}\"}}}}",
            $"{{\"node_id\":\"{fleetNode}\",\"node\":\"fleet-a\",\"owner\":{{\"kind\":\"fleet\"}}}}"
        }));
        Assert.That(registered[0].Envelope["correlationid"]!.GetValue<string>(), Is.EqualTo(NodeId));
        Assert.That(_stream.Appended.Any(a => a.TenantId != Admin && a.Envelope["type"]!.GetValue<string>() == "NodeRegistered"), Is.False, "no account's stream is told it");
        var state = ToldAdmin("NodeStateChanged").Single().Envelope;
        Assert.That((state["data"]!["node_id"]!.GetValue<string>(), state["data"]!["state"]!.GetValue<string>(), state["correlationid"]!.GetValue<string>()), Is.EqualTo((fleetNode, "up", fleetNode)));
    }

    [Test]
    public void A_fact_about_an_order_never_taken_tells_the_admin_feed_nothing_either()
    {
        Send(new JobFailedV1 { Reason = "x", EndedAt = T0 }, OrderId, Orderer);
        Assert.That(_stream.Appended, Is.Empty);
    }

    // ── a replay ──

    [Test]
    public async Task A_replay_folds_the_same_documents_and_offers_every_fact_to_the_stream_at_its_position()
    {
        var store = new FakePlatformStore();
        var stream = new FakeChangeStream();
        var catchingUp = new SynchroniserService(store, Events.Params(store, "Windlet.Synchroniser.Platform"), _log, stream);
        Task Replay(object evt, string correlationId, string tenant, DateTime at, ulong position)
        {
            var (data, meta) = Events.Of(evt, correlationId, tenant, at);
            return catchingUp.FoldAsync(evt.GetType().Name, at, data.GetRawText(), meta.GetRawText(), at: new KurrentDB.Client.Position(position, position));
        }

        await Replay(new JobQueuedV1 { TenantId = Orderer, Size = "gpu-24g", Image = "i", MemoryBytes = 1, ComputeApi = "cuda", PricePerSecond = 0.0004, Currency = "EUR", QueuedAt = T0 }, OrderId, Orderer, T0, 100);
        await Replay(new NodeRegisteredV1 { TenantId = Host, Name = "lab-a", KeyHash = new string('a', 64), RegisteredAt = T0 }, NodeId, Host, T0, 200);
        await Replay(new JobPlacedV1 { NodeId = NodeId, Node = "lab-a", NodeTenantId = Host, Device = "gpu-0", PlacedAt = T0 }, OrderId, Orderer, T0, 300);
        await Replay(new NodeStateChangedV1 { State = "up", ChangedAt = T0 }, NodeId, Host, T0, 400);

        Assert.That((store[OrderId, Orderer].NodeId, store[NodeId, Host].State), Is.EqualTo(((string?)NodeId, (string?)"up")));
        Assert.That(stream.Positions.Select(p => p?.CommitPosition), Is.EqualTo(new ulong?[] { 100, 200, 300, 400 }),
            "the stream decides by its checkpoint what was told already: the projection offers each fact with where it was recorded, one append per event");
        Assert.That(stream.Appended.Select(a => (a.TenantId, a.Envelope["type"]!.GetValue<string>())),
            Is.EqualTo(new[]
            {
                (Orderer, "JobQueued"), (SynchroniserService.AdminFeed, "JobQueued"), (Host, "NodeChanged"), (SynchroniserService.AdminFeed, "NodeRegistered"),
                (Orderer, "JobPlaced"), (Host, "JobPlaced"), (Host, "NodeChanged"), (SynchroniserService.AdminFeed, "JobPlaced"),
                (Host, "NodeStateChanged"), (SynchroniserService.AdminFeed, "NodeStateChanged")
            }), "the placement's copies go in the one append, the admin feed's last");
    }

    [Test]
    public async Task The_stream_hears_the_projection_is_live_only_once_the_index_is_refreshed_and_not_while_it_catches_up()
    {
        var store = new FakePlatformStore();
        var stream = new FakeChangeStream();
        var catchingUp = new SynchroniserService(store, Events.Params(store, "Windlet.Synchroniser.Platform"), _log, stream);
        var refreshedByThen = -1;
        stream.OnLive = () => refreshedByThen = store.MadeSearchable.Count;
        var (data, meta) = Events.Of(new JobQueuedV1 { TenantId = Orderer, Size = "gpu-24g", Image = "i", MemoryBytes = 1, ComputeApi = "cuda", PricePerSecond = 0.0004, Currency = "EUR", QueuedAt = T0 }, OrderId, Orderer, T0);

        await catchingUp.FoldAsync(nameof(JobQueuedV1), T0, data.GetRawText(), meta.GetRawText(), at: new KurrentDB.Client.Position(300, 300));
        Assert.That((stream.Appended.Count, stream.IsLive), Is.EqualTo((2, false)), "the replay's fact is appended, and waits: its document is still in the catch-up's buffer");

        catchingUp.StartLiveProcessing();
        Assert.That((stream.IsLive, refreshedByThen), Is.EqualTo((true, 1)), "the hand-over flushed the buffer; the index is refreshed, then the stream sends");
    }

    [Test]
    public void An_order_by_a_filter_folds_what_it_asked_for_and_its_accepted_offers_at_their_queued_prices_with_the_highest_as_its_price()
    {
        Send(new JobQueuedV9
        {
            TenantId = Orderer, Size = null!, Asked = "cuda-24gb", Image = "img", MemoryBytes = 25769803776, ComputeApi = "cuda", ComputeVersion = "12", HostMemoryBytes = 25769803776,
            DiskBytes = 53687091200, Currency = "EUR", QueuedAt = T0,
            Accepted = [new AcceptedOffer { Offer = "rtx-3090", PricePerSecond = 0.00008, Model = "RTX 3090", DeviceNames = ["NVIDIA GeForce RTX 3090"] }, new AcceptedOffer { Offer = "rtx-5090", PricePerSecond = 0.00019, Model = "RTX 5090", DeviceNames = ["NVIDIA GeForce RTX 5090"] }]
        }, OrderId, Orderer);

        Assert.Multiple(() =>
        {
            Assert.That((Order.Asked, Order.Size, Order.PricePerSecond, Order.DiskBytes, Order.HostMemoryBytes), Is.EqualTo(("cuda-24gb", (string?)null, (double?)0.00019, (long?)53687091200, (long?)25769803776)));
            Assert.That(JsonNode.Parse(Order.AcceptedJson!)!.ToJsonString(), Is.EqualTo("""[{"offer":"rtx-3090","model":"RTX 3090","price_per_second":8E-05,"device_names":["NVIDIA GeForce RTX 3090"]},{"offer":"rtx-5090","model":"RTX 5090","price_per_second":0.00019,"device_names":["NVIDIA GeForce RTX 5090"]}]"""));
            var data = Told("JobQueued").Single().Envelope["data"]!.AsObject();
            Assert.That((data["asked"]!.GetValue<string>(), data.ContainsKey("size")), Is.EqualTo(("cuda-24gb", false)), "an order by a filter names no size");
            var receipt = data["receipt"]!.AsObject();
            Assert.That(receipt.Select(p => p.Key), Is.EqualTo(new[] { "asked", "accepted", "price_per_second", "currency" }));
            Assert.That(receipt["accepted"]!.AsArray().Select(a => (a!["offer"]!.GetValue<string>(), a["model"]!.GetValue<string>(), a["price_per_second"]!.GetValue<double>())), Is.EqualTo(new[] { ("rtx-3090", "RTX 3090", 0.00008), ("rtx-5090", "RTX 5090", 0.00019) }));
            Assert.That(data.ToJsonString(), Does.Not.Contain("NVIDIA"), "the device names its cards are matched by never reach the account");
        });
    }

    [Test]
    public void An_order_taken_with_floors_keeps_them_on_its_document_for_market_pm_and_tells_its_account_none_of_them()
    {
        Send(new JobQueuedV10
        {
            TenantId = Orderer, Size = "large", Image = "img", MemoryBytes = 34359738368, ComputeApi = "cuda", DiskBytes = 107374182400, ImageBytes = 500,
            ImageRoomFloorBytes = 53687091200, DownloadFloorBytesPerSecond = 15_000_000, Currency = "EUR", QueuedAt = T0
        }, OrderId, Orderer);
        Send(new JobQueuedV11
        {
            TenantId = Orderer, Size = null!, Asked = "rtx-5090", Image = "img", MemoryBytes = 34359738368, ComputeApi = "cuda", Currency = "EUR", QueuedAt = T0,
            ImageRoomFloorBytes = 53687091200, DownloadFloorBytesPerSecond = 15_000_000,
            Accepted = [new AcceptedOffer { Offer = "rtx-5090", PricePerSecond = 0.00019, Model = "RTX 5090", DeviceNames = ["NVIDIA GeForce RTX 5090"] }]
        }, "8d2e7f3a-4b5c-4d6e-9f0a-1b2c3d4e5f60", Orderer);

        Assert.Multiple(() =>
        {
            Assert.That((Order.Size, Order.DiskBytes, Order.ImageBytes, Order.ImageRoomFloorBytes, Order.DownloadFloorBytesPerSecond),
                Is.EqualTo(("large", (long?)107374182400, (long?)500, (long?)53687091200, (long?)15_000_000)));
            var byOffer = _store["8d2e7f3a-4b5c-4d6e-9f0a-1b2c3d4e5f60", Orderer];
            Assert.That((byOffer.Asked, byOffer.ImageRoomFloorBytes, byOffer.DownloadFloorBytesPerSecond), Is.EqualTo(("rtx-5090", (long?)53687091200, (long?)15_000_000)));
            Assert.That(Told("JobQueued").Select(t => t.Envelope["data"]!.ToJsonString()), Has.All.Not.Contain("floor").IgnoreCase, "a floor is the platform's, not told to the account");
        });
    }

    [Test]
    public void An_order_by_an_offer_is_placed_and_requeued_naming_what_it_asked_for_and_no_size()
    {
        Send(new JobQueuedV9
        {
            TenantId = Orderer, Size = null!, Asked = "rtx-3090", Image = "img", MemoryBytes = 25769803776, ComputeApi = "cuda", Currency = "EUR", QueuedAt = T0,
            Accepted = [new AcceptedOffer { Offer = "rtx-3090", PricePerSecond = 0.00008 }]
        }, OrderId, Orderer);
        Place();
        Send(new JobRequeuedV1 { NodeId = NodeId, Reason = "the node that ran it was stopped by its owner", Attempt = 2, RequeuedAt = T0.AddSeconds(20) }, OrderId, Orderer, T0.AddSeconds(20));

        var placed = Told("JobPlaced").Single(p => p.TenantId == Orderer).Envelope["data"]!.AsObject();
        var requeued = Told("JobQueued").Last().Envelope["data"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That((placed["asked"]?.GetValue<string>(), placed.ContainsKey("size")), Is.EqualTo(("rtx-3090", false)), "placed as it was taken");
            Assert.That((requeued["attempt"]!.GetValue<int>(), requeued["asked"]?.GetValue<string>(), requeued.ContainsKey("size")), Is.EqualTo((2, "rtx-3090", false)), "requeued as it was taken");
        });
    }

    [Test]
    public void An_order_by_a_filter_placed_as_one_of_its_offers_takes_that_offers_price_and_names_it_on_its_receipt()
    {
        Send(new JobQueuedV9
        {
            TenantId = Orderer, Size = null!, Asked = "cuda-24gb", Image = "img", MemoryBytes = 25769803776, ComputeApi = "cuda", Currency = "EUR", QueuedAt = T0,
            Accepted = [new AcceptedOffer { Offer = "rtx-3090", PricePerSecond = 0.00008, Model = "RTX 3090", DeviceNames = ["NVIDIA GeForce RTX 3090"] }, new AcceptedOffer { Offer = "rtx-4090", PricePerSecond = 0.00011, Model = "RTX 4090", DeviceNames = ["NVIDIA GeForce RTX 4090"] }]
        }, OrderId, Orderer);
        Send(new JobPlacedV3 { NodeId = NodeId, Node = "lab-a", NodeTenantId = Host, Device = "gpu-0", Offer = "rtx-3090", Model = "RTX 3090", PricePerSecond = 0.00008, PlacedAt = T0.AddSeconds(2) }, OrderId, Orderer, T0.AddSeconds(2));

        var receipt = Told("JobPlaced").Single(p => p.TenantId == Orderer).Envelope["data"]!["receipt"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That((Order.Offer, Order.Model, Order.PricePerSecond, Order.NodeId), Is.EqualTo(("rtx-3090", "RTX 3090", (double?)0.00008, NodeId)));
            Assert.That(receipt.Select(p => p.Key), Is.EqualTo(new[] { "asked", "accepted", "offer", "model", "price_per_second", "currency" }));
            Assert.That((receipt["offer"]!.GetValue<string>(), receipt["price_per_second"]!.GetValue<double>()), Is.EqualTo(("rtx-3090", 0.00008)), "the price set at placement");
        });
    }

    [Test]
    public void An_order_placed_on_a_node_of_its_own_account_names_no_price_on_its_receipt()
    {
        Send(new JobQueuedV9
        {
            TenantId = Orderer, Size = null!, Asked = "cuda-24gb", Image = "img", MemoryBytes = 25769803776, ComputeApi = "cuda", Currency = "EUR", QueuedAt = T0,
            Accepted = [new AcceptedOffer { Offer = "rtx-3090", PricePerSecond = 0.00008, Model = "RTX 3090", DeviceNames = ["NVIDIA GeForce RTX 3090"] }]
        }, OrderId, Orderer);
        Send(new JobPlacedV3 { NodeId = NodeId, Node = "lab-a", NodeTenantId = Orderer, Device = "gpu-0", Offer = "rtx-3090", Model = "RTX 3090", PricePerSecond = 0.00008, PlacedAt = T0.AddSeconds(2) }, OrderId, Orderer, T0.AddSeconds(2));

        var receipt = Told("JobPlaced").Single(p => p.TenantId == Orderer).Envelope["data"]!["receipt"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(Order.PricePerSecond, Is.EqualTo((double?)0.00008), "the fact keeps the offer's price");
            Assert.That(receipt["price_per_second"]!.GetValue<double>(), Is.Zero, "Windlet.Ui#173: its own node costs it nothing");
            Assert.That(receipt["accepted"]![0]!["price_per_second"]!.GetValue<double>(), Is.Zero);
        });
    }

    [Test]
    public void An_order_by_size_keeps_its_receipt_as_it_was()
    {
        Queue();

        Assert.That(Order.Asked, Is.Null);
        Assert.That(Told("JobQueued").Single().Envelope["data"]!["receipt"]!.AsObject().Select(p => p.Key), Is.EqualTo(new[] { "size", "price_per_second", "currency" }));
    }

    [Test]
    public void An_orders_name_is_kept_on_its_document_and_told_as_OrderChanged_and_a_name_for_an_order_never_declared_is_skipped()
    {
        Send(new OrderNamedV1 { Name = "eval full154 on blog", NamedAt = T0 }, OrderId, Orderer);
        Assert.That(_store.TryGet(OrderId, Orderer, out _), Is.False, "no order yet");

        QueueByFilter();
        _stream.Appended.Clear();
        Send(new OrderNamedV1 { Name = "eval full154 on blog", NamedAt = T0.AddSeconds(1) }, OrderId, Orderer, T0.AddSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(Order.OrderName, Is.EqualTo("eval full154 on blog"));
            Assert.That(Told("OrderChanged").Single().Envelope["data"]!.AsObject().Select(p => (p.Key, p.Value!.GetValue<string>())),
                Is.EqualTo(new[] { ("order", OrderId), ("event", "OrderNamed") }));
        });
    }

    [Test]
    public void The_node_an_order_is_held_to_is_kept_on_its_document_and_told_as_OrderChanged()
    {
        QueueByFilter();
        _stream.Appended.Clear();
        Send(new JobHeldToNodeV1 { Node = "cam-01", Store = "local:cam-01:/srv/team", HeldAt = T0.AddSeconds(1) }, OrderId, Orderer, T0.AddSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(Order.HeldToNode, Is.EqualTo("cam-01"));
            Assert.That(Told("OrderChanged").Single().Envelope["data"]!.AsObject().Select(p => (p.Key, p.Value!.GetValue<string>())),
                Is.EqualTo(new[] { ("order", OrderId), ("event", "JobHeldToNode") }));
        });
    }

    [Test]
    public void An_order_by_an_offer_that_names_no_accepted_offer_is_not_projected()
    {
        Send(new JobQueuedV9 { TenantId = Orderer, Size = null!, Asked = "rtx-3090", Image = "img", MemoryBytes = 1, ComputeApi = "cuda", Currency = "EUR", QueuedAt = T0, Accepted = [] }, OrderId, Orderer);

        Assert.That(_store.TryGet(OrderId, Orderer, out _), Is.False);
    }

    [Test]
    public void An_order_by_a_filter_requeued_off_its_card_names_no_offer_and_is_priced_at_the_highest_accepted_again()
    {
        QueueByFilter();
        Send(new JobPlacedV3 { NodeId = NodeId, Node = "lab-a", NodeTenantId = Host, Device = "gpu-0", Offer = "rtx-3090", Model = "RTX 3090", PricePerSecond = 0.00008, PlacedAt = T0.AddSeconds(2) }, OrderId, Orderer, T0.AddSeconds(2));
        Send(new JobRequeuedV1 { NodeId = NodeId, Reason = "the node that ran it was restarted", Attempt = 2, RequeuedAt = T0.AddSeconds(20) }, OrderId, Orderer, T0.AddSeconds(20));

        var receipt = Told("JobQueued").Last().Envelope["data"]!["receipt"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That((Order.Offer, Order.Model, Order.PricePerSecond), Is.EqualTo(((string?)null, (string?)null, (double?)0.00011)));
            Assert.That(receipt.Select(p => p.Key), Is.EqualTo(new[] { "asked", "accepted", "price_per_second", "currency" }), "queued again, on no card");
            Assert.That(receipt["price_per_second"]!.GetValue<double>(), Is.EqualTo(0.00011), "the highest accepted until it is placed again");
        });
    }

    [Test]
    public void Another_accounts_node_is_told_the_offer_an_order_was_placed_as_and_not_the_others_it_accepts()
    {
        QueueByFilter();
        Send(new JobPlacedV3 { NodeId = NodeId, Node = "lab-a", NodeTenantId = Host, Device = "gpu-0", Offer = "rtx-3090", Model = "RTX 3090", PricePerSecond = 0.00008, PlacedAt = T0.AddSeconds(2) }, OrderId, Orderer, T0.AddSeconds(2));

        var receipt = Told("JobPlaced").Single(p => p.TenantId == Host).Envelope["data"]!["receipt"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(receipt.Select(p => p.Key), Is.EqualTo(new[] { "asked", "offer", "model", "price_per_second", "currency" }));
            Assert.That(receipt.ToJsonString(), Does.Not.Contain("rtx-4090"));
        });
    }

    [Test]
    public void A_requeue_of_an_order_by_a_filter_delivered_again_after_its_next_placement_is_told_again_on_no_card()
    {
        QueueByFilter();
        Send(new JobPlacedV3 { NodeId = NodeId, Node = "lab-a", NodeTenantId = Host, Device = "gpu-0", Offer = "rtx-3090", Model = "RTX 3090", PricePerSecond = 0.00008, PlacedAt = T0.AddSeconds(2) }, OrderId, Orderer, T0.AddSeconds(2));
        var requeue = new JobRequeuedV1 { NodeId = NodeId, Reason = "the node that ran it was restarted", Attempt = 2, RequeuedAt = T0.AddSeconds(20) };
        Send(requeue, OrderId, Orderer, T0.AddSeconds(20));
        const string other = "4a5b6c7d-8e9f-4a0b-9c1d-2e3f4a5b6c7d";
        Send(new JobPlacedV3 { NodeId = other, Node = "lab-b", NodeTenantId = Host, Device = "gpu-0", Offer = "rtx-4090", Model = "RTX 4090", PricePerSecond = 0.00011, PlacedAt = T0.AddSeconds(30) }, OrderId, Orderer, T0.AddSeconds(30));
        _stream.Appended.Clear();
        Send(requeue, OrderId, Orderer, T0.AddSeconds(20));

        var receipt = Told("JobQueued").Single().Envelope["data"]!["receipt"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That((Order.Offer, Order.NodeId), Is.EqualTo(((string?)"rtx-4090", (string?)other)), "the placement since stands");
            Assert.That(receipt.Select(p => p.Key), Is.EqualTo(new[] { "asked", "accepted", "price_per_second", "currency" }), "told again as it was first told");
            Assert.That(receipt["price_per_second"]!.GetValue<double>(), Is.EqualTo(0.00011));
        });
    }

    [Test]
    public void A_requeue_delivered_again_after_a_placement_on_its_own_accounts_node_is_told_again_with_the_prices_it_had()
    {
        QueueByFilter();
        Send(new JobPlacedV3 { NodeId = NodeId, Node = "lab-a", NodeTenantId = Host, Device = "gpu-0", Offer = "rtx-3090", Model = "RTX 3090", PricePerSecond = 0.00008, PlacedAt = T0.AddSeconds(2) }, OrderId, Orderer, T0.AddSeconds(2));
        var requeue = new JobRequeuedV1 { NodeId = NodeId, Reason = "the node that ran it was restarted", Attempt = 2, RequeuedAt = T0.AddSeconds(20) };
        Send(requeue, OrderId, Orderer, T0.AddSeconds(20));
        const string own = "4a5b6c7d-8e9f-4a0b-9c1d-2e3f4a5b6c7d";
        Send(new JobPlacedV3 { NodeId = own, Node = "lab-b", NodeTenantId = Orderer, Device = "gpu-0", Offer = "rtx-4090", Model = "RTX 4090", PricePerSecond = 0.00011, PlacedAt = T0.AddSeconds(30) }, OrderId, Orderer, T0.AddSeconds(30));
        _stream.Appended.Clear();
        Send(requeue, OrderId, Orderer, T0.AddSeconds(20));

        var receipt = Told("JobQueued").Single().Envelope["data"]!["receipt"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(receipt["price_per_second"]!.GetValue<double>(), Is.EqualTo(0.00011), "told again as it was first told, on no card");
            Assert.That(receipt["accepted"]!.AsArray().Select(a => a!["price_per_second"]!.GetValue<double>()), Is.EqualTo(new[] { 0.00008, 0.00011 }));
        });
    }

    private void QueueByFilter() =>
        Send(new JobQueuedV9
        {
            TenantId = Orderer, Size = null!, Asked = "cuda-24gb", Image = "img", MemoryBytes = 25769803776, ComputeApi = "cuda", Currency = "EUR", QueuedAt = T0,
            Accepted = [new AcceptedOffer { Offer = "rtx-3090", PricePerSecond = 0.00008, Model = "RTX 3090", DeviceNames = ["NVIDIA GeForce RTX 3090"] }, new AcceptedOffer { Offer = "rtx-4090", PricePerSecond = 0.00011, Model = "RTX 4090", DeviceNames = ["NVIDIA GeForce RTX 4090"] }]
        }, OrderId, Orderer);
}
