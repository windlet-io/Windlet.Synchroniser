using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using KurrentDB.Client;
using Windlet.Synchroniser.Contracts.Events.Accounting;
using Windlet.Synchroniser.Contracts.Events.Market;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform;
using Windlet.Synchroniser.Platform.Model;
using Windlet.Synchroniser.Tests.Fakes;

namespace Windlet.Synchroniser.Tests;

public class StorageTests
{
    private const string Orderer = "acct-ada";
    private const string Host = "acct-host";
    private const string OrderId = "5b0c6a7e-1f2d-4c3b-9a8e-7d6c5b4a3f21";
    private const string NodeId = "1d2c3b4a-5f6e-4d7c-8b9a-0f1e2d3c4b5a";
    private static readonly DateTime T0 = new(2026, 10, 29, 9, 0, 0, DateTimeKind.Utc);

    private FakePlatformStore _store = null!;
    private FakeChangeStream _stream = null!;
    private SynchroniserService _sut = null!;

    [SetUp]
    public void Setup()
    {
        _store = new FakePlatformStore();
        _stream = new FakeChangeStream();
        _sut = new SynchroniserService(_store, Events.Params(_store, "Windlet.Synchroniser.Platform"), new RecordingLogger(), _stream);
        _sut.StartLiveProcessing();
    }

    private void Send(object evt, string correlationId, string tenant, DateTime? at = null)
    {
        var (data, meta) = Events.Of(evt, correlationId, tenant, at ?? T0);
        _sut.ProcessEventAppeared(evt.GetType().Name, data, meta);
    }

    private PlatformDoc Order => _store[OrderId, Orderer];
    private List<(string TenantId, JsonObject Envelope)> Told(string type) => _stream.Appended.Where(a => a.TenantId != SynchroniserService.AdminFeed && a.Envelope["type"]!.GetValue<string>() == type).ToList();
    private static string IdOf(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

    private void Queue(long? disk = 107374182400, List<string>? inputs = null) => Send(new JobQueuedV3
    {
        TenantId = Orderer, Size = "gpu-24g", Image = "ghcr.io/example/train:1.2", MemoryBytes = 25769803776, ComputeApi = "cuda", PricePerSecond = 0.0004,
        Currency = "EUR", QueuedAt = T0, DiskBytes = disk ?? 0, Inputs = inputs
    }, OrderId, Orderer);

    private void Place() => Send(new JobPlacedV2 { NodeId = NodeId, Node = "lab-a", NodeTenantId = Host, Device = "gpu-0", DiskBytes = 107374182400, PlacedAt = T0.AddSeconds(2) }, OrderId, Orderer, T0.AddSeconds(2));

    private void Fact(string type, string id, JsonObject? data = null, int seconds = 5)
    {
        var fact = new JsonObject { ["specversion"] = "1.0", ["id"] = id, ["source"] = "windlet-node/lab-a", ["type"] = type, ["data"] = data ?? new JsonObject { ["job"] = "job-7", ["peer"] = "lab-a" } };
        Send(new NodeFactReportedV1 { NodeId = NodeId, FactId = id, FactType = type, Fact = fact.ToJsonString(), ReportedAt = T0.AddSeconds(seconds) }, OrderId, Orderer, T0.AddSeconds(seconds));
    }

    private void Run(string end = "JobFinished")
    {
        Queue(inputs: ["data/"]);
        Place();
        Fact("JobStarted", "f-start", seconds: 10);
        Fact(end, "f-end", seconds: 20);
    }

    [Test]
    public void Inputs_read_from_the_accounts_own_store_are_held_with_their_store()
    {
        const string store = "azure-blob:https://teamacct.blob.core.windows.net/runs/windlet";
        Queue(inputs: ["store:data/train.csv"]);
        Send(new InputsResolvedV2 { Inputs = [new ResolvedInput { Key = "data/train.csv", Bytes = 0, Store = store }], ResolvedAt = T0 }, OrderId, Orderer);

        var input = JsonNode.Parse(Order.ResolvedInputsJson!)!.AsArray().Single()!;
        Assert.That((input["Key"]!.GetValue<string>(), input["Store"]!.GetValue<string>()), Is.EqualTo(("data/train.csv", store)));
    }

    [Test]
    public void An_order_holds_its_disk_its_inputs_as_named_and_as_resolved_and_the_resolution_is_never_told_on_the_account_stream()
    {
        Queue(inputs: ["data/", "orders/6c1d7b8f-2e3a-4f4b-8c9d-8e7f6a5b4c3d/"]);
        Send(new InputsResolvedV1 { Inputs = [new ResolvedInput { Key = "data/a.csv", Bytes = 10 }], ResolvedAt = T0 }, OrderId, Orderer);
        Place();

        Assert.Multiple(() =>
        {
            Assert.That(Order.DiskBytes, Is.EqualTo(107374182400L));
            Assert.That(Order.InputsJson, Is.EqualTo("[\"data/\",\"orders/6c1d7b8f-2e3a-4f4b-8c9d-8e7f6a5b4c3d/\"]"));
            Assert.That(JsonNode.Parse(Order.ResolvedInputsJson!)!.AsArray().Single()!["Key"]!.GetValue<string>(), Is.EqualTo("data/a.csv"));
            Assert.That(Told("JobQueued").Single().Envelope["data"]!["disk_bytes"]!.GetValue<long>(), Is.EqualTo(107374182400L));
            Assert.That(Told("JobQueued").Single().Envelope["data"]!["inputs"]!.AsArray(), Has.Count.EqualTo(2));
            Assert.That(Told("JobPlaced").Select(p => p.Envelope["data"]!["disk_bytes"]!.GetValue<long>()), Is.All.EqualTo(107374182400L));
            Assert.That(_stream.Appended.Select(a => a.Envelope["type"]!.GetValue<string>()), Does.Not.Contain("InputsResolved"));
            Assert.That(Told("OrderChanged").Single().Envelope["data"]!.AsObject().Select(p => (p.Key, p.Value!.GetValue<string>())), Is.EqualTo(new[] { ("order", OrderId), ("event", "InputsResolved") }),
                "the page re-reads get-order: the order and the event's name, never what resolved");
        });
    }

    [Test]
    public void An_order_taken_with_a_network_holds_it_and_its_node_is_told_it_when_it_is_placed()
    {
        Send(new JobQueuedV6
        {
            TenantId = Orderer, Size = "gpu-24g", Image = "ollama/ollama:0.5", MemoryBytes = 25769803776, ComputeApi = "cuda", PricePerSecond = 0.0004,
            Currency = "EUR", QueuedAt = T0, DiskBytes = 107374182400, Network = "sites", Sites = ["pypi.org", "huggingface.co"]
        }, OrderId, Orderer);
        Assert.That((Order.Network, Order.SitesJson, Order.DiskBytes, Order.ImageBytes), Is.EqualTo(("sites", "[\"pypi.org\",\"huggingface.co\"]", (long?)107374182400, (long?)null)));

        Send(new JobPlacedV2 { NodeId = "n-1", Node = "lab-a", NodeTenantId = Orderer, Device = "gpu-0", DiskBytes = 107374182400, PlacedAt = T0 }, OrderId, Orderer);
        var told = Told("JobPlaced").Single().Envelope["data"]!;
        Assert.That(told["network"]!.GetValue<string>(), Is.EqualTo("sites"));
        Assert.That(told["sites"]!.AsArray().Select(s => s!.GetValue<string>()), Is.EqualTo(new[] { "pypi.org", "huggingface.co" }));
    }

    [Test]
    public void An_order_taken_with_a_port_tells_its_node_the_port_and_never_the_address_and_its_account_the_address_once_it_answers()
    {
        Send(new JobQueuedV7
        {
            TenantId = Orderer, Size = "gpu-24g", Image = "ollama/ollama:0.5", MemoryBytes = 25769803776, ComputeApi = "cuda", PricePerSecond = 0.0004,
            Currency = "EUR", QueuedAt = T0, DiskBytes = 1000, Port = 11434, Endpoint = "https://order.run.synion.io"
        }, OrderId, Orderer);
        Assert.That((Order.Port, Order.Endpoint, Order.Network, Order.SitesJson, Order.ListeningAt), Is.EqualTo(((int?)11434, "https://order.run.synion.io", (string?)null, (string?)null, (DateTime?)null)));

        Send(new JobPlacedV2 { NodeId = NodeId, Node = "lab-a", NodeTenantId = Host, Device = "gpu-0", DiskBytes = 1000, PlacedAt = T0 }, OrderId, Orderer);
        Assert.That(Told("JobPlaced").Select(t => t.Envelope["data"]!["port"]!.GetValue<int>()), Has.All.EqualTo(11434));
        Assert.That(Told("JobPlaced").Select(t => t.Envelope.ToJsonString()), Has.None.Contain("run.synion.io"), "the host of a node has no use for the address");
        Fact("JobStarted", "f-start", seconds: 10);

        Send(new JobListeningV1 { NodeId = NodeId, FactId = "f-listening", Port = 11434, ListeningAt = T0.AddSeconds(30) }, OrderId, Orderer, T0.AddSeconds(30));
        Assert.That(Order.ListeningAt, Is.EqualTo(T0.AddSeconds(30)));
        var told = Told("JobListening");
        Assert.That(told.Select(t => t.TenantId), Is.EqualTo(new[] { Orderer }), "its account, and not its node's host");
        var data = told.Single().Envelope["data"]!;
        Assert.That((data["order"]!.GetValue<string>(), data["port"]!.GetValue<int>(), data["endpoint"]!.GetValue<string>()), Is.EqualTo((OrderId, 11434, "https://order.run.synion.io")));
    }

    [Test]
    public void An_order_that_lands_tells_its_node_on_placement_and_its_account_alone_hears_each_file()
    {
        Send(new JobQueuedV8
        {
            TenantId = Orderer, Size = "small", Image = "img", DiskBytes = 1000, MemoryBytes = 1, ComputeApi = "cuda", PricePerSecond = 0.1, Currency = "EUR", QueuedAt = T0, Land = true
        }, OrderId, Orderer);
        Assert.That(Order.Land, Is.True);

        Send(new JobPlacedV2 { NodeId = NodeId, Node = "lab-a", NodeTenantId = Host, Device = "gpu-0", DiskBytes = 1000, PlacedAt = T0 }, OrderId, Orderer);
        Assert.That(Told("JobPlaced").Select(t => t.Envelope["data"]!["land"]!.GetValue<bool>()), Has.All.True);

        Send(new ResultLandedV1 { Name = "clip-1.mp4", Bytes = 10, Sha256 = "ab", LandedAt = T0.AddSeconds(5) }, OrderId, Orderer, T0.AddSeconds(5));
        Send(new ResultLandedV1 { Name = "clip-2.mp4", Bytes = 5, Sha256 = "cd", LandedAt = T0.AddSeconds(6) }, OrderId, Orderer, T0.AddSeconds(6));
        Assert.That((Order.LandedCount, Order.LandedBytes), Is.EqualTo(((int?)2, (long?)15)));
        var told = Told("ResultLanded");
        Assert.That(told.Select(t => t.TenantId), Is.EqualTo(new[] { Orderer, Orderer }), "its account, and not its node's host");
        var data = told[0].Envelope["data"]!;
        Assert.That((data["name"]!.GetValue<string>(), data["key"]!.GetValue<string>()), Is.EqualTo(("clip-1.mp4", $"landed/{OrderId}/clip-1.mp4")));
        var second = told[1].Envelope["data"]!;
        Assert.That((second["landed_count"]!.GetValue<int>(), second["landed_bytes"]!.GetValue<long>()), Is.EqualTo((2, 15L)), "what the order has landed so far, so a page need read nothing");

        var admin = _stream.Appended.Where(a => a.TenantId == SynchroniserService.AdminFeed && a.Envelope["type"]!.GetValue<string>() == "ResultLanded").Select(a => a.Envelope["data"]!.AsObject()).ToList();
        Assert.That(admin, Has.Count.EqualTo(2));
        Assert.That(admin.SelectMany(d => d.Select(p => p.Key)).Intersect(["name", "key", "sha256"]), Is.Empty, "an administrator hears that a file landed, and nothing of which");
    }

    [Test]
    public void A_file_landed_in_the_accounts_own_store_keeps_the_store_on_the_order_and_is_told_with_it_and_no_key()
    {
        Send(new JobQueuedV8
        {
            TenantId = Orderer, Size = "small", Image = "img", DiskBytes = 1000, MemoryBytes = 1, ComputeApi = "cuda", PricePerSecond = 0.1, Currency = "EUR", QueuedAt = T0, Land = true
        }, OrderId, Orderer);
        const string store = "azure-blob:https://teamacct.blob.core.windows.net/runs";
        Send(new ResultLandedV2 { Name = "model.bin", Bytes = 10, Sha256 = "ab", Store = store, LandedAt = T0.AddSeconds(5) }, OrderId, Orderer, T0.AddSeconds(5));
        Assert.That((Order.LandedCount, Order.LandedBytes, Order.LandedStore), Is.EqualTo(((int?)1, (long?)10, store)));
        var data = Told("ResultLanded").Single().Envelope["data"]!;
        Assert.That((data["store"]!.GetValue<string>(), data["key"]), Is.EqualTo((store, (JsonNode?)null)), "the team's store, and no key of the platform's storage");
        var admin = _stream.Appended.Single(a => a.TenantId == SynchroniserService.AdminFeed && a.Envelope["type"]!.GetValue<string>() == "ResultLanded").Envelope["data"]!.AsObject();
        Assert.That(admin.Select(p => p.Key).Intersect(["name", "key", "sha256", "store"]), Is.Empty, "an administrator hears that a file landed, and nothing of which or where");
    }

    [Test]
    public void A_file_delivered_again_adds_nothing_and_a_start_that_replays_the_order_counts_each_once()
    {
        void Queued() => Send(new JobQueuedV8
        {
            TenantId = Orderer, Size = "small", Image = "img", DiskBytes = 1000, MemoryBytes = 1, ComputeApi = "cuda", PricePerSecond = 0.1, Currency = "EUR", QueuedAt = T0, Land = true
        }, OrderId, Orderer);
        void Landed(string name, ulong position)
        {
            var (data, meta) = Events.Of(new ResultLandedV1 { Name = name, Bytes = 10, Sha256 = "ab", LandedAt = T0 }, OrderId, Orderer, T0);
            _sut.FoldAsync(nameof(ResultLandedV1), T0, data.GetRawText(), meta.GetRawText(), default, new Position(position, position)).GetAwaiter().GetResult();
        }

        Queued();
        Landed("a.bin", 100);
        Landed("b.bin", 200);
        Landed("a.bin", 100);
        Landed("b.bin", 200);
        Assert.That((Order.LandedCount, Order.LandedBytes), Is.EqualTo(((int?)2, (long?)20)), "delivered again from its checkpoint");

        Queued();
        Landed("a.bin", 100);
        Landed("b.bin", 200);
        Assert.That((Order.LandedCount, Order.LandedBytes), Is.EqualTo(((int?)2, (long?)20)), "a start replays the order from its queued fact");
    }

    [Test]
    public void An_order_that_did_not_ask_tells_its_node_nothing_of_landing()
    {
        Send(new JobQueuedV3
        {
            TenantId = Orderer, Size = "small", Image = "img", DiskBytes = 1000, MemoryBytes = 1, ComputeApi = "cuda", PricePerSecond = 0.1, Currency = "EUR", QueuedAt = T0
        }, OrderId, Orderer);
        Send(new JobPlacedV2 { NodeId = NodeId, Node = "lab-a", NodeTenantId = Host, Device = "gpu-0", DiskBytes = 1000, PlacedAt = T0 }, OrderId, Orderer);

        Assert.That(Told("JobPlaced").Select(t => t.Envelope["data"]!["land"]), Has.All.Null);
    }

    [Test]
    public void A_job_that_answers_after_its_order_ended_is_late_and_nobody_is_told()
    {
        Send(new JobQueuedV7
        {
            TenantId = Orderer, Size = "gpu-24g", Image = "i", MemoryBytes = 1, ComputeApi = "cuda", PricePerSecond = 0.0004, Currency = "EUR", QueuedAt = T0, DiskBytes = 1000, Port = 8080, Endpoint = "https://order.run.synion.io"
        }, OrderId, Orderer);
        Send(new JobPlacedV2 { NodeId = NodeId, Node = "lab-a", NodeTenantId = Host, Device = "gpu-0", DiskBytes = 1000, PlacedAt = T0 }, OrderId, Orderer);
        Fact("JobStarted", "f-start", seconds: 10);
        Fact("JobFinished", "f-end", seconds: 20);

        Send(new JobListeningV1 { NodeId = NodeId, FactId = "f-listening", Port = 8080, ListeningAt = T0.AddSeconds(30) }, OrderId, Orderer, T0.AddSeconds(30));
        Assert.That((Order.ListeningAt, Told("JobListening").Count), Is.EqualTo(((DateTime?)null, 0)));
    }

    [Test]
    public void An_order_taken_with_no_network_tells_its_node_none()
    {
        Send(new JobQueuedV3
        {
            TenantId = Orderer, Size = "gpu-24g", Image = "i", MemoryBytes = 1, ComputeApi = "cuda", PricePerSecond = 0.0004, Currency = "EUR", QueuedAt = T0, DiskBytes = 1000
        }, OrderId, Orderer);
        Send(new JobPlacedV2 { NodeId = "n-1", Node = "lab-a", NodeTenantId = Orderer, Device = "gpu-0", DiskBytes = 1000, PlacedAt = T0 }, OrderId, Orderer);
        var told = Told("JobPlaced").Single().Envelope["data"]!;
        Assert.That((told["network"], told["sites"]), Is.EqualTo(((System.Text.Json.Nodes.JsonNode?)null, (System.Text.Json.Nodes.JsonNode?)null)));
    }

    [Test]
    public void An_order_taken_with_its_images_size_holds_it_with_or_without_a_disk()
    {
        Send(new JobQueuedV4
        {
            TenantId = Orderer, Size = "gpu-24g", Image = "registry.windlet.io/o/train:1", MemoryBytes = 25769803776, ComputeApi = "cuda", PricePerSecond = 0.0004,
            Currency = "EUR", QueuedAt = T0, DiskBytes = 107374182400, ImageBytes = 9_050_000_000, Inputs = ["data/"]
        }, OrderId, Orderer);
        Assert.That((Order.ImageBytes, Order.DiskBytes, Order.InputsJson, Order.Phase), Is.EqualTo(((long?)9_050_000_000, (long?)107374182400, "[\"data/\"]", "queued")));
        Assert.That(Told("JobQueued").Single().Envelope["data"]!["disk_bytes"]!.GetValue<long>(), Is.EqualTo(107374182400L));

        const string other = "7d2e8c9f-3b4a-4e5d-9c0a-9f8e7d6c5b43";
        Send(new JobQueuedV4 { TenantId = Orderer, Size = "gpu-24g", Image = "i", MemoryBytes = 1, ComputeApi = "cuda", PricePerSecond = 0.0004, Currency = "EUR", QueuedAt = T0, ImageBytes = 1_000_000 }, other, Orderer);
        var withoutDisk = _store[other, Orderer];
        Assert.That((withoutDisk.ImageBytes, withoutDisk.DiskBytes, withoutDisk.InputsJson), Is.EqualTo(((long?)1_000_000, (long?)null, (string?)null)));
    }

    [Test]
    public void An_admin_copy_of_a_queued_order_names_no_inputs_and_a_fetch_of_more_than_2_GiB_is_read()
    {
        Queue(inputs: ["data/"]);
        Place();
        Fact("InputsFetched", "f-big", new JsonObject { ["job"] = "j", ["objects"] = 1, ["bytes"] = 5_000_000_000L, ["seconds"] = 3 });
        var admin = _stream.Appended.Single(a => a.TenantId == SynchroniserService.AdminFeed && a.Envelope["type"]!.GetValue<string>() == "JobQueued").Envelope["data"]!.AsObject();
        Assert.That(admin.ContainsKey("inputs"), Is.False);
        Assert.That(Order.FetchedBytes, Is.EqualTo(5_000_000_000L));
    }

    [Test]
    public void An_order_taken_before_disks_expects_no_output()
    {
        Send(new JobQueuedV1 { TenantId = Orderer, Size = "s", Image = "i", MemoryBytes = 1, ComputeApi = "cuda", PricePerSecond = 0.1, Currency = "EUR", QueuedAt = T0 }, OrderId, Orderer);
        Send(new JobPlacedV1 { NodeId = NodeId, Node = "lab-a", NodeTenantId = Host, Device = "gpu-0", PlacedAt = T0.AddSeconds(2) }, OrderId, Orderer, T0.AddSeconds(2));
        Fact("JobStarted", "f-start", seconds: 10);
        Fact("JobFinished", "f-end", seconds: 20);
        Assert.That(Order.OutputState, Is.Null);
    }

    [Test]
    public void The_nodes_fetch_is_folded_onto_the_order_and_told_as_the_fact_it_is()
    {
        Queue();
        Place();
        Fact("InputsFetched", "f-fetch", new JsonObject { ["job"] = "job-7", ["objects"] = 3, ["bytes"] = 300, ["seconds"] = 4 });

        Assert.That((Order.FetchedObjects, Order.FetchedBytes, Order.FetchedSeconds), Is.EqualTo(((int?)3, (long?)300, (int?)4)));
        Assert.That(Order.Phase, Is.EqualTo("queued"));
        Assert.That(Told("InputsFetched"), Has.Count.EqualTo(1));
    }

    [Test]
    public void A_failure_leaves_an_output_pending_only_when_the_node_says_it_follows()
    {
        Queue(inputs: ["data/"]);
        Place();
        Fact("JobStarted", "f-start", seconds: 10);
        Fact("JobFailed", "f-end", new JsonObject { ["job"] = "job-7", ["reason"] = "the container engine says its container failed", ["output_follows"] = true }, seconds: 20);
        Assert.That((Order.Outcome, Order.OutputState), Is.EqualTo(("failed", "pending")));
    }

    [Test]
    public void A_failure_that_says_nothing_of_its_output_leaves_none_pending()
    {
        Run("JobFailed");
        Assert.That((Order.Outcome, Order.OutputState), Is.EqualTo(("failed", (string?)null)));
    }

    [Test]
    public void An_output_is_pending_from_the_end_of_a_run_that_started_and_stored_with_its_listing_and_the_rest_of_it_in_the_document()
    {
        Run();
        Assert.That(Order.OutputState, Is.EqualTo("pending"));

        Send(new OutputsStoredV1 { Bytes = 4096, Files = [new OutputFile { Path = "a", Bytes = 1 }], FileCount = 2, FilesTruncated = false, Seconds = 12, StoredAt = T0.AddSeconds(30) }, OrderId, Orderer, T0.AddSeconds(30));
        Send(new OutputListedV1 { From = 1, Files = [new OutputFile { Path = "b", Bytes = 2 }], ListedAt = T0.AddSeconds(30) }, OrderId, Orderer, T0.AddSeconds(30));

        Assert.Multiple(() =>
        {
            Assert.That((Order.OutputState, Order.OutputBytes, Order.OutputFileCount, Order.OutputSeconds, Order.OutputFilesTruncated), Is.EqualTo(("stored", (long?)4096, (int?)2, (int?)12, (bool?)false)));
            Assert.That(JsonNode.Parse(Order.OutputFilesJson!)!.AsArray().Select(f => f!["Path"]!.GetValue<string>()), Is.EqualTo(new[] { "a", "b" }));
            var told = Told("OutputsStored").Single().Envelope["data"]!;
            Assert.That((told["order"]!.GetValue<string>(), told["bytes"]!.GetValue<long>(), told["files"]!.AsArray().Count, told["files_truncated"]!.GetValue<bool>(), told["seconds"]!.GetValue<int>()), Is.EqualTo((OrderId, 4096L, 1, true, 12)), "the told list is cut: one of two");
            Assert.That(_stream.Appended.Select(a => a.Envelope["type"]!.GetValue<string>()), Does.Not.Contain("OutputListed"));
            Assert.That(Told("OrderChanged").Select(t => t.Envelope["data"]!["event"]!.GetValue<string>()), Does.Contain("OutputListed"), "the page re-reads the grown list");
            Assert.That(told["files"]![0]!.AsObject().Select(p => p.Key), Is.EqualTo(new[] { "path", "bytes" }));
            var admin = _stream.Appended.Single(a => a.TenantId == SynchroniserService.AdminFeed && a.Envelope["type"]!.GetValue<string>() == "OutputsStored").Envelope["data"]!.AsObject();
            Assert.That(admin.ContainsKey("files"), Is.False, "an admin copy names no renter's path");
        });
    }

    [Test]
    public void An_output_stored_as_a_plain_tar_keeps_its_name_and_where_each_file_begins()
    {
        Run();
        Send(new OutputsStoredV2 { Bytes = 4096, Files = [new OutputFile { Path = "a", Bytes = 1, Offset = 512 }], FileCount = 2, Seconds = 12, StoredAt = T0.AddSeconds(30), Archive = "output.tar" }, OrderId, Orderer, T0.AddSeconds(30));
        Send(new OutputListedV2 { From = 1, Files = [new OutputFile { Path = "b", Bytes = 2, Offset = 1536 }], ListedAt = T0.AddSeconds(30) }, OrderId, Orderer, T0.AddSeconds(30));

        Assert.Multiple(() =>
        {
            Assert.That((Order.OutputState, Order.OutputArchive, Order.OutputBytes), Is.EqualTo(("stored", "output.tar", (long?)4096)));
            Assert.That((Order.OutputStore, Order.OutputSha256), Is.EqualTo(((string?)null, (string?)null)), "an output in the platform's storage names no store");
            Assert.That(JsonNode.Parse(Order.OutputFilesJson!)!.AsArray().Select(f => (f!["Path"]!.GetValue<string>(), f["Offset"]!.GetValue<long>())), Is.EqualTo(new[] { ("a", 512L), ("b", 1536L) }));
            Assert.That(Told("OrderChanged").Select(t => t.Envelope["data"]!["event"]!.GetValue<string>()), Does.Contain("OutputListed"));
        });
    }

    [Test]
    public void An_output_in_the_accounts_own_store_keeps_the_store_and_its_hash()
    {
        Run();
        Send(new OutputsStoredV3 { Bytes = 4096, Files = [new OutputFile { Path = "a", Bytes = 1, Offset = 512 }], FileCount = 1, Seconds = 12, StoredAt = T0.AddSeconds(30), Archive = "output.tar", Store = "azure-blob:https://teamacct.blob.core.windows.net/models", Sha256 = new string('a', 64) }, OrderId, Orderer, T0.AddSeconds(30));
        Assert.That((Order.OutputState, Order.OutputArchive, Order.OutputStore, Order.OutputSha256), Is.EqualTo(("stored", "output.tar", "azure-blob:https://teamacct.blob.core.windows.net/models", new string('a', 64))));
        Assert.That(Told("OutputsStored").Single().Envelope["data"]!["bytes"]!.GetValue<long>(), Is.EqualTo(4096L));
    }

    [Test]
    public void An_output_stored_before_its_name_was_told_has_none()
    {
        Run();
        Send(new OutputsStoredV1 { Bytes = 4096, Files = [new OutputFile { Path = "a", Bytes = 1 }], FileCount = 1, Seconds = 12, StoredAt = T0.AddSeconds(30) }, OrderId, Orderer, T0.AddSeconds(30));
        Assert.That((Order.OutputState, Order.OutputArchive), Is.EqualTo(("stored", (string?)null)));
    }

    [Test]
    public void An_output_that_failed_or_was_forgotten_says_so_and_a_run_that_never_started_has_none()
    {
        Run("JobStopped");
        Send(new OutputFailedV1 { Reason = "the store refused its output", FailedAt = T0.AddSeconds(40) }, OrderId, Orderer, T0.AddSeconds(40));
        Assert.That((Order.OutputState, Order.OutputReason), Is.EqualTo(("failed", "the store refused its output")));
        Assert.That(Told("OutputFailed").Single().Envelope["data"]!["reason"]!.GetValue<string>(), Is.EqualTo("the store refused its output"));

        Send(new OutputForgottenV1 { ForgottenAt = T0.AddSeconds(50) }, OrderId, Orderer, T0.AddSeconds(50));
        Assert.That(Order.OutputState, Is.EqualTo("forgotten"));
        Assert.That(Told("OutputForgotten"), Has.Count.EqualTo(1));

        var other = "7d2e8c9a-3f4b-4a5c-9dae-9f8a7b6c5d4e";
        Send(new JobQueuedV3 { TenantId = Orderer, Size = "gpu-24g", Image = "i", MemoryBytes = 1, ComputeApi = "cuda", PricePerSecond = 0.0004, Currency = "EUR", QueuedAt = T0, DiskBytes = 1 }, other, Orderer);
        Send(new JobFailedV1 { Reason = "no node could take it before its deadline", EndedAt = T0.AddSeconds(5) }, other, Orderer, T0.AddSeconds(5));
        Assert.That(_store[other, Orderer].OutputState, Is.Null);
    }

    [Test]
    public void An_outputs_own_keep_is_on_the_order_and_an_expired_output_reads_forgotten_with_its_reason()
    {
        Run();
        Send(new OutputKeepSetV1 { Days = 7, SetAt = T0.AddSeconds(25) }, OrderId, Orderer, T0.AddSeconds(25));
        Assert.That((Order.KeepDays, Order.KeepUntil), Is.EqualTo(((int?)7, (DateTime?)null)));
        Assert.That(Told("OrderChanged").Select(t => t.Envelope["data"]!["event"]!.GetValue<string>()), Does.Contain("OutputKeepSet"));
        Assert.That(Told("StorageChanged").Select(t => t.Envelope["data"]!["event"]!.GetValue<string>()), Does.Contain("OutputKeepSet"));

        Send(new OutputsStoredV1 { Bytes = 4096, Files = [], Seconds = 12, StoredAt = T0.AddSeconds(30) }, OrderId, Orderer, T0.AddSeconds(30));
        Send(new OutputExpiredV1 { Reason = "it expired after 7 days, as its order asked", ExpiredAt = T0.AddDays(7) }, OrderId, Orderer, T0.AddDays(7));
        Assert.That((Order.OutputState, Order.OutputReason, Order.OutputAt), Is.EqualTo(("forgotten", "it expired after 7 days, as its order asked", (DateTime?)T0.AddDays(7))));
        Assert.That(Told("OutputExpired").Single().Envelope["data"]!["reason"]!.GetValue<string>(), Is.EqualTo("it expired after 7 days, as its order asked"));
    }

    [Test]
    public void A_file_of_the_output_named_is_on_the_order_in_path_order_renamed_replaces_and_no_name_gives_it_back()
    {
        Run();
        Send(new OutputsStoredV1 { Bytes = 4096, Files = [new OutputFile { Path = "model.safetensors", Bytes = 4000 }, new OutputFile { Path = "config.json", Bytes = 96 }], Seconds = 12, StoredAt = T0.AddSeconds(30) }, OrderId, Orderer, T0.AddSeconds(30));
        string[] Names() => JsonNode.Parse(Order.OutputNamesJson!)!.AsArray().Select(n => $"{n!["Path"]!.GetValue<string>()}={n["Name"]!.GetValue<string>()}").ToArray();

        Send(new OutputFileNamedV1 { Path = "model.safetensors", Name = "llama-ft", NamedAt = T0.AddSeconds(40) }, OrderId, Orderer, T0.AddSeconds(40));
        Assert.That(Names(), Is.EqualTo(new[] { "model.safetensors=llama-ft" }));
        Assert.That(Told("OrderChanged").Select(t => t.Envelope["data"]!["event"]!.GetValue<string>()), Does.Contain("OutputFileNamed"));
        Assert.That(Told("StorageChanged").Select(t => t.Envelope["data"]!["event"]!.GetValue<string>()), Does.Contain("OutputFileNamed"));

        Send(new OutputFileNamedV1 { Path = "config.json", Name = "llama-ft config", NamedAt = T0.AddSeconds(41) }, OrderId, Orderer, T0.AddSeconds(41));
        Send(new OutputFileNamedV1 { Path = "model.safetensors", Name = "llama-ft v2", NamedAt = T0.AddSeconds(42) }, OrderId, Orderer, T0.AddSeconds(42));
        Assert.That(Names(), Is.EqualTo(new[] { "config.json=llama-ft config", "model.safetensors=llama-ft v2" }));

        Send(new OutputFileNamedV1 { Path = "config.json", Name = null, NamedAt = T0.AddSeconds(43) }, OrderId, Orderer, T0.AddSeconds(43));
        Assert.That(Names(), Is.EqualTo(new[] { "model.safetensors=llama-ft v2" }));
        Send(new OutputFileNamedV1 { Path = "model.safetensors", Name = "", NamedAt = T0.AddSeconds(44) }, OrderId, Orderer, T0.AddSeconds(44));
        Assert.That(Order.OutputNamesJson, Is.Null);
    }

    [Test]
    public void Results_set_on_an_order_are_its_bytes_and_when_told_as_OrderChanged_and_StorageChanged_and_cleared_to_none()
    {
        Run();
        Send(new OrderResultsSetV1 { Bytes = 2048, SetAt = T0.AddSeconds(40) }, OrderId, Orderer, T0.AddSeconds(40));
        Assert.That((Order.ResultsBytes, Order.ResultsSetAt), Is.EqualTo(((long?)2048, (DateTime?)T0.AddSeconds(40))));
        Assert.That(Told("OrderChanged").Select(t => t.Envelope["data"]!["event"]!.GetValue<string>()), Does.Contain("OrderResultsSet"));
        Assert.That(Told("StorageChanged").Select(t => t.Envelope["data"]!["event"]!.GetValue<string>()), Does.Contain("OrderResultsSet"));

        Send(new OrderResultsSetV1 { Bytes = 0, SetAt = T0.AddSeconds(41) }, OrderId, Orderer, T0.AddSeconds(41));
        Assert.That((Order.ResultsBytes, Order.ResultsSetAt), Is.EqualTo(((long?)null, (DateTime?)null)));
    }

    [Test]
    public void Results_set_for_an_order_never_declared_make_no_order_and_tell_nothing()
    {
        Send(new OrderResultsSetV1 { Bytes = 2048, SetAt = T0 }, OrderId, Orderer);
        Assert.That(_store.OfType(DocTypes.Order), Is.Empty);
        Assert.That(_stream.Appended, Is.Empty);
    }

    [Test]
    public void A_file_named_for_an_order_never_declared_makes_no_order_and_tells_nothing()
    {
        Send(new OutputFileNamedV1 { Path = "model.safetensors", Name = "llama-ft", NamedAt = T0 }, OrderId, Orderer);
        Assert.That(_store.OfType(DocTypes.Order), Is.Empty);
        Assert.That(_stream.Appended, Is.Empty);
    }

    [Test]
    public void A_stop_the_market_ended_after_the_start_leaves_an_output_pending()
    {
        Queue();
        Place();
        Fact("JobStarted", "f-start", seconds: 10);
        Send(new JobStoppedV1 { Reason = "past its deadline_seconds; the node did not confirm in time", EndedAt = T0.AddSeconds(900) }, OrderId, Orderer, T0.AddSeconds(900));
        Assert.That(Order.OutputState, Is.EqualTo("pending"));
    }

    [Test]
    public void An_object_stored_is_a_document_of_the_account_a_replaced_key_is_one_document_and_a_deleted_one_is_gone()
    {
        Send(new ObjectStoredV1 { Key = "data/a.csv", Bytes = 1000, StoredAt = T0 }, Orderer, Orderer);
        Send(new ObjectStoredV1 { Key = "data/a.csv", Bytes = 400, ReplacedBytes = 1000, Upload = "up2", StoredAt = T0.AddSeconds(1) }, Orderer, Orderer, T0.AddSeconds(1));

        var doc = _store[IdOf("data/a.csv"), Orderer];
        Assert.That((doc.DocType, doc.Name, doc.ObjectBytes, doc.StoredAt, doc.ObjectUpload), Is.EqualTo((DocTypes.StorageObject, "data/a.csv", (long?)400, (DateTime?)T0.AddSeconds(1), (string?)"up2")), "the upload that stored it, which a delete names");
        Assert.That(Told("StorageChanged"), Is.Not.Empty);

        Send(new ObjectDeletedV1 { Key = "data/a.csv", Bytes = 400, DeletedAt = T0.AddSeconds(2) }, Orderer, Orderer, T0.AddSeconds(2));
        Assert.That(_store.OfType(DocTypes.StorageObject), Is.Empty);
        var told = Told("StorageChanged");
        Assert.That(told.Select(t => (t.TenantId, t.Envelope["correlationid"]!.GetValue<string>(), t.Envelope["data"]!["event"]!.GetValue<string>())),
            Is.EqualTo(new[] { (Orderer, Orderer, "ObjectStored"), (Orderer, Orderer, "ObjectStored"), (Orderer, Orderer, "ObjectDeleted") }), "the agent re-reads get-storage");
        Assert.That(told.Select(t => t.Envelope.ToJsonString()), Is.All.Not.Contain("data/a.csv"), "never the object's key");
    }

    [Test]
    public void An_objects_own_keep_is_on_its_document_and_one_stored_again_starts_with_none()
    {
        Send(new ObjectStoredV1 { Key = "data/a.csv", Bytes = 10, Upload = "up1", StoredAt = T0 }, Orderer, Orderer);
        Send(new ObjectKeepSetV1 { Key = "data/a.csv", Until = T0.AddDays(30), SetAt = T0.AddSeconds(1) }, Orderer, Orderer, T0.AddSeconds(1));
        var doc = _store[IdOf("data/a.csv"), Orderer];
        Assert.That((doc.KeepDays, doc.KeepUntil), Is.EqualTo(((int?)null, (DateTime?)T0.AddDays(30))));
        Assert.That(Told("StorageChanged").Last().Envelope["data"]!["event"]!.GetValue<string>(), Is.EqualTo("ObjectKeepSet"));

        Send(new ObjectStoredV1 { Key = "data/a.csv", Bytes = 20, ReplacedBytes = 10, Upload = "up2", StoredAt = T0.AddSeconds(2) }, Orderer, Orderer, T0.AddSeconds(2));
        doc = _store[IdOf("data/a.csv"), Orderer];
        Assert.That((doc.KeepDays, doc.KeepUntil), Is.EqualTo(((int?)null, (DateTime?)null)));

        Send(new ObjectKeepSetV1 { Key = "data/none.csv", Days = 3, SetAt = T0.AddSeconds(3) }, Orderer, Orderer, T0.AddSeconds(3));
        Assert.That(_store.OfType(DocTypes.StorageObject).ToList(), Has.Count.EqualTo(1), "never a document for an object it never stored");
    }

    private PlatformDoc? ModelDoc(string model) => _store.OfType(DocTypes.Model).SingleOrDefault(d => d.Name == model);

    [Test]
    public void A_models_tags_and_name_are_on_its_document_and_a_fact_for_another_anchor_starts_it_again()
    {
        const string model = "models/synion/x/";
        Send(new ModelTagAddedV1 { Model = model, Anchor = "up1", Tag = "v5", AddedAt = T0 }, Orderer, Orderer);
        Send(new ModelTagAddedV1 { Model = model, Anchor = "up1", Tag = "synion", AddedAt = T0.AddSeconds(1) }, Orderer, Orderer, T0.AddSeconds(1));
        Send(new ModelNameSetV1 { Model = model, Anchor = "up1", Name = "Full 154", SetAt = T0.AddSeconds(2) }, Orderer, Orderer, T0.AddSeconds(2));
        var doc = ModelDoc(model)!;
        Assert.That((doc.Id, doc.ModelAnchor, doc.ModelTagsJson, doc.ModelName, doc.ModelNamed), Is.EqualTo(("model:" + IdOf(model), "up1", "[\"synion\",\"v5\"]", "Full 154", (bool?)true)));
        Assert.That(Told("StorageChanged").Select(t => t.Envelope["data"]!["event"]!.GetValue<string>()), Is.EqualTo(new[] { "ModelTagAdded", "ModelTagAdded", "ModelNameSet" }));

        Send(new ModelTagRemovedV1 { Model = model, Anchor = "up1", Tag = "v5", RemovedAt = T0.AddSeconds(3) }, Orderer, Orderer, T0.AddSeconds(3));
        Send(new ModelNameSetV1 { Model = model, Anchor = "up1", Name = null, SetAt = T0.AddSeconds(4) }, Orderer, Orderer, T0.AddSeconds(4));
        doc = ModelDoc(model)!;
        Assert.That((doc.ModelTagsJson, doc.ModelName, doc.ModelNamed), Is.EqualTo(("[\"synion\"]", (string?)null, (bool?)true)), "given back, the name stands over one the market held");

        Send(new ModelTagAddedV1 { Model = model, Anchor = "up2", Tag = "fresh", AddedAt = T0.AddSeconds(5) }, Orderer, Orderer, T0.AddSeconds(5));
        doc = ModelDoc(model)!;
        Assert.That((doc.ModelAnchor, doc.ModelTagsJson, doc.ModelName, doc.ModelNamed), Is.EqualTo(("up2", "[\"fresh\"]", (string?)null, (bool?)null)), "stored again, the folder is another model");

        Send(new ModelTagRemovedV1 { Model = model, Anchor = "up2", Tag = "fresh", RemovedAt = T0.AddSeconds(6) }, Orderer, Orderer, T0.AddSeconds(6));
        Assert.That(ModelDoc(model)!.ModelTagsJson, Is.Null);
        Assert.That(_store.OfType(DocTypes.StorageObject), Is.Empty, "a model's document is never an object's");
    }
}
