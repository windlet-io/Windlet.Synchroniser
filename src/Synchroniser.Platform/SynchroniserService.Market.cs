using System.Text.Json;
using System.Text.Json.Nodes;
using KurrentDB.Client;
using Microsoft.Extensions.Logging;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Platform.Model;
using Market = Windlet.Synchroniser.Contracts.Events.Market;

namespace Windlet.Synchroniser.Platform;

/// <summary>
/// Windlet.Market's orders and nodes, folded onto their documents and TOLD: the account's events stream (<see cref="IChangeStream"/>,
/// Windlet.Ui#24) carries the fact itself as BEST's CloudEvent of its own type. A fact a node must act on (its
/// placement, a stop, the end of what it runs) is addressed to it: by the CloudEvents extension <c>windletnode</c> (the node's
/// id) on the ordering account's stream when the node is that account's own, else told a second time on the node's account,
/// kept to the node's credential (<c>windletaudience: node</c>), so the node's account never reads another account's order.
/// </summary>
public partial class SynchroniserService
{
    /// <summary>The source of every fact the platform tells itself; a node's own facts keep the node's source on its own account's stream.</summary>
    public const string EventSource = "io.windlet.platform";
    /// <summary>The source a node's fact carries on another account's stream: told by a node, not by which one.</summary>
    public const string NodeSource = "windlet-node";
    public const string NodeAttribute = "windletnode";
    public const string AudienceAttribute = "windletaudience";
    /// <summary>
    /// The tenant the admin feed is told to on the change stream: every order fact and node change once more, with the account and
    /// the node's id added and never the order's args, for the admin lane of Windlet.Api to read. Reserved: never an account's id.
    /// </summary>
    public const string AdminFeed = "admin-001";

    public const int OutputFilesTold = 100;

    /// <summary>
    /// The market's reason when the node that ran an order was lost (Windlet.Market's Ordering.NodeLostReason), alone or followed by
    /// what its last attempt says: the order's outcome is lost.
    /// </summary>
    public const string NodeLostReason = "the node that ran it was lost";

    // ── Order (Ordering, the ordering account's partition, id = the order id) ──

    private void HandleJobQueuedV1(JsonElement data, JsonElement metadata) =>
        Queued(data.ToEvent<Market.JobQueuedV1>(), null, EventContext.From(metadata), nameof(Market.JobQueuedV1));

    private void HandleJobQueuedV2(JsonElement data, JsonElement metadata)
    {
        var e = data.ToEvent<Market.JobQueuedV2>();
        Queued(e, e.HostMemoryBytes, EventContext.From(metadata), nameof(Market.JobQueuedV2));
    }

    private void HandleJobQueuedV3(JsonElement data, JsonElement metadata)
    {
        var e = data.ToEvent<Market.JobQueuedV3>();
        Queued(e, e.HostMemoryBytes, EventContext.From(metadata), nameof(Market.JobQueuedV3), e.DiskBytes, e.Inputs ?? []);
    }

    private void HandleJobQueuedV4(JsonElement data, JsonElement metadata)
    {
        var e = data.ToEvent<Market.JobQueuedV4>();
        Queued(e, e.HostMemoryBytes, EventContext.From(metadata), nameof(Market.JobQueuedV4), e.DiskBytes, e.DiskBytes is null ? null : e.Inputs ?? [], e.ImageBytes);
    }

    private void HandleJobQueuedV6(JsonElement data, JsonElement metadata)
    {
        var e = data.ToEvent<Market.JobQueuedV6>();
        Queued(e, e.HostMemoryBytes, EventContext.From(metadata), nameof(Market.JobQueuedV6), e.DiskBytes, e.Inputs ?? [], e.ImageBytes, e.Network, e.Sites ?? []);
    }

    private void HandleJobQueuedV7(JsonElement data, JsonElement metadata)
    {
        var e = data.ToEvent<Market.JobQueuedV7>();
        Queued(e, e.HostMemoryBytes, EventContext.From(metadata), nameof(Market.JobQueuedV7), e.DiskBytes, e.Inputs ?? [], e.ImageBytes, e.Network, e.Network is null ? null : e.Sites ?? [], e.Port, e.Endpoint);
    }

    private void HandleJobQueuedV8(JsonElement data, JsonElement metadata)
    {
        var e = data.ToEvent<Market.JobQueuedV8>();
        Queued(e, e.HostMemoryBytes, EventContext.From(metadata), nameof(Market.JobQueuedV8), e.DiskBytes, e.Inputs ?? [], e.ImageBytes, e.Network, e.Network is null ? null : e.Sites ?? [], e.Port, e.Endpoint, e.Land ? true : null);
    }

    /// <summary>
    /// An order by an offer or a filter (Windlet.Ui#141): what it asked for and the offers it accepts at their queued prices go on the order,
    /// and its price is the highest accepted, which the account's cap holds until its placement sets one (Windlet.Ui#142). No size.
    /// </summary>
    private void HandleJobQueuedV9(JsonElement data, JsonElement metadata) =>
        QueuedByOffer(data.ToEvent<Market.JobQueuedV9>(), metadata, nameof(Market.JobQueuedV9));

    /// <summary>As the ninth, with the floors a node must meet to be given it (Windlet.Ui#167), which market-pm reads off the board after a restart.</summary>
    private void HandleJobQueuedV11(JsonElement data, JsonElement metadata)
    {
        var e = data.ToEvent<Market.JobQueuedV11>();
        QueuedByOffer(e, metadata, nameof(Market.JobQueuedV11), e.ImageRoomFloorBytes, e.DownloadFloorBytesPerSecond);
    }

    /// <summary>As the eighth, by size, with the floors a node must meet to be given it (Windlet.Ui#167); a disk only when it has one.</summary>
    private void HandleJobQueuedV10(JsonElement data, JsonElement metadata)
    {
        var e = data.ToEvent<Market.JobQueuedV10>();
        Queued(e, e.HostMemoryBytes, EventContext.From(metadata), nameof(Market.JobQueuedV10), e.DiskBytes, e.DiskBytes is null ? null : e.Inputs ?? [], e.ImageBytes, e.Network,
            e.Network is null ? null : e.Sites ?? [], e.Port, e.Endpoint, e.Land ? true : null, imageRoomFloorBytes: e.ImageRoomFloorBytes, downloadFloorBytesPerSecond: e.DownloadFloorBytesPerSecond);
    }

    private void QueuedByOffer(Market.JobQueuedV9 e, JsonElement metadata, string eventName, long? imageRoomFloorBytes = null, long? downloadFloorBytesPerSecond = null)
    {
        var accepted = (e.Accepted ?? []).Where(a => a is not null).ToList();
        if (accepted.Count == 0 || Text(e.Asked) is not { } asked)
        {
            Logger.LogError("{Event} {Id} names no offer it accepts: not projected", eventName, EventContext.From(metadata).CorrelationId);
            return;
        }
        e.Size = null!;
        e.PricePerSecond = accepted.Max(a => a.PricePerSecond);
        Queued(e, e.HostMemoryBytes, EventContext.From(metadata), eventName, e.DiskBytes, e.DiskBytes is null ? null : e.Inputs ?? [], e.ImageBytes, e.Network,
            e.Network is null ? null : e.Sites ?? [], e.Port, e.Endpoint, e.Land ? true : null,
            asked, Flat.Json(accepted.Select(a => new JsonObject
            {
                ["offer"] = a.Offer, ["model"] = a.Model, ["price_per_second"] = a.PricePerSecond,
                ["device_names"] = new JsonArray([.. (a.DeviceNames ?? []).Select(n => (JsonNode)JsonValue.Create(n)!)])
            }).ToList()), imageRoomFloorBytes, downloadFloorBytesPerSecond);
    }

    /// <summary>
    /// An order taken, on any version: the second adds the host memory floor its node must give it, the third its disk and inputs,
    /// the fourth its image's size from the platform's registry, which market-pm holds a node's image bound to, the sixth its network
    /// and the sites it may reach, which its node is told when it is placed, the seventh its port, which its node is told too, and the
    /// address the gateway answers it at, which only its account is, once the job answers, and the eighth that it lands, which its node is told too;
    /// the tenth and eleventh the floors a node must meet to be given it (Windlet.Ui#167), kept on the order for market-pm and never told to the account.
    /// </summary>
    private void Queued(Market.JobQueuedV1 e, long? hostMemoryBytes, EventContext ctx, string eventName, long? diskBytes = null, List<string>? inputs = null, long? imageBytes = null, string? network = null, List<string>? sites = null, int? port = null, string? endpoint = null, bool? land = null, string? asked = null, string? acceptedJson = null, long? imageRoomFloorBytes = null, long? downloadFloorBytesPerSecond = null)
    {
        var account = ctx.TenantId ?? Account(e.TenantId);
        if (_dataReader.TryGet(ctx.CorrelationId, account, out var held) && held.DocType != DocTypes.Order)
        {
            Logger.LogError("{Event} {Id} names a {DocType} of account {Account}: not projected over it", eventName, ctx.CorrelationId, held.DocType, account);
            return;
        }
        var at = At(e.QueuedAt, ctx);
        var doc = new PlatformDoc
        {
            Id = ctx.CorrelationId, DocType = DocTypes.Order, CorrelationId = ctx.CorrelationId, TenantId = account, Applies = at, CreatedAt = at,
            Cloud = "windlet", Size = e.Size, Phase = OrderPhases.Queued, Attempt = 1, DeadlineSeconds = e.DeadlineSeconds, PricePerSecond = e.PricePerSecond,
            Currency = e.Currency, QueuedAt = at, Image = e.Image, ArgsJson = Flat.Json(e.Args ?? []), MemoryBytes = e.MemoryBytes, ComputeApi = e.ComputeApi,
            ComputeVersion = Text(e.ComputeVersion), HostMemoryBytes = hostMemoryBytes, SenderId = Text(e.SenderId), SenderKind = Text(e.SenderKind),
            SenderKey = ctx.SenderKey, SenderKeyLabel = ctx.SenderKeyLabel,
            DiskBytes = diskBytes, InputsJson = inputs is null ? null : Flat.Json(inputs), ImageBytes = imageBytes,
            Network = Text(network), SitesJson = sites is null ? null : Flat.Json(sites), Port = port, Endpoint = Text(endpoint), Land = land,
            Asked = asked, AcceptedJson = acceptedJson, ImageRoomFloorBytes = imageRoomFloorBytes, DownloadFloorBytesPerSecond = downloadFloorBytesPerSecond
        };
        Indexer.Index(doc, account);
        var operatorTold = TellOrder(doc, eventName);
        var queued = new JsonObject
        {
            ["order"] = doc.Id, ["cloud"] = doc.Cloud, ["image"] = doc.Image, ["deadline_seconds"] = doc.DeadlineSeconds,
            ["attempt"] = doc.Attempt, ["receipt"] = Receipt(doc)
        };
        Ordered(queued, doc);
        if (diskBytes is { } disk) queued["disk_bytes"] = disk;
        if (inputs is not null) queued["inputs"] = JsonNode.Parse(doc.InputsJson!);
        TellAccountStream(doc, "JobQueued", queued, at, toNode: false, operatorTold);
    }

    private void HandleJobPlacedV1(JsonElement data, JsonElement metadata) =>
        FoldOrder<Market.JobPlacedV1>(data, metadata, (doc, e, ctx) => Placed(doc, e, ctx));

    private void HandleJobPlacedV2(JsonElement data, JsonElement metadata) =>
        FoldOrder<Market.JobPlacedV2>(data, metadata, (doc, e, ctx) =>
        {
            doc.DiskBytes = e.DiskBytes;
            return Placed(doc, e, ctx);
        });

    /// <summary>
    /// An order by an offer or a filter placed as one of the offers it accepts (Windlet.Ui#142): its offer, its model and the price it is billed at
    /// from here, which its receipt tells. An earlier attempt's placement, delivered again, changes none of them.
    /// </summary>
    private void HandleJobPlacedV3(JsonElement data, JsonElement metadata) =>
        FoldOrder<Market.JobPlacedV3>(data, metadata, (doc, e, ctx) =>
        {
            if (EarlierAttempt(doc, e.NodeId)) return null;
            if (e.DiskBytes is { } disk) doc.DiskBytes = disk;
            doc.Offer = Text(e.Offer);
            doc.Model = Text(e.Model);
            doc.PricePerSecond = e.PricePerSecond;
            return Placed(doc, e, ctx);
        });

    /// <summary>
    /// An order by an offer or a filter queued again is on no card: it names no offer or model, and is priced at the highest offer it
    /// accepts again, as when it was queued, until its next placement sets one (Windlet.Ui#142).
    /// </summary>
    private static void Unplaced(PlatformDoc doc)
    {
        if (doc.Asked is null) return;
        doc.Offer = null;
        doc.Model = null;
        if (HighestAccepted(doc) is { } highest) doc.PricePerSecond = highest;
    }

    private static double? HighestAccepted(PlatformDoc doc) =>
        (JsonNode.Parse(doc.AcceptedJson ?? "[]") as JsonArray ?? []).OfType<JsonObject>().Select(a => a["price_per_second"]?.GetValue<double>()).OfType<double>().DefaultIfEmpty().Max() is var max && max > 0 ? max : null;

    /// <summary>
    /// The receipt a requeue's JobQueued tells: the order on no card, whatever placement the document holds since, so a requeue delivered
    /// again after the next placement is told as it was first told.
    /// </summary>
    private static JsonObject QueuedReceipt(PlatformDoc doc)
    {
        var receipt = Receipt(doc, placed: false);
        if (doc.Asked is null) return receipt;
        receipt.Remove("offer");
        receipt.Remove("model");
        if (HighestAccepted(doc) is { } highest) receipt["price_per_second"] = highest;
        return receipt;
    }

    private static bool EarlierAttempt(PlatformDoc doc, string nodeId) =>
        doc.AttemptsJson is { } kept && JsonNode.Parse(kept)!.AsArray().OfType<JsonObject>().Any(a => a["node_id"]?.GetValue<string>() == nodeId);

    /// <summary>A placement on a node that failed the order since is an earlier attempt's, delivered again: not folded, nor told.</summary>
    /// <summary>What an order named, on every fact told of it: its size, or for an order by an offer or a filter (Windlet.Ui#141) what it asked for, never a null size.</summary>
    private static void Ordered(JsonObject data, PlatformDoc doc)
    {
        if (doc.Asked is { } asked) data["asked"] = asked;
        else data["size"] = doc.Size;
    }

    private static (string Type, JsonObject Data, DateTime At)? Placed(PlatformDoc doc, Market.JobPlacedV1 e, EventContext ctx)
    {
        if (EarlierAttempt(doc, e.NodeId)) return null;
        var at = At(e.PlacedAt, ctx);
        doc.NodeId = e.NodeId; doc.NodeName = e.Node; doc.NodeTenantId = Account(e.NodeTenantId); doc.Device = e.Device; doc.PlacedAt = at;
        var placed = new JsonObject
        {
            ["job"] = doc.Id, ["order"] = doc.Id, ["peer"] = doc.NodeName, ["device"] = doc.Device, ["image"] = doc.Image,
            ["args"] = JsonNode.Parse(doc.ArgsJson ?? "[]"), ["memory_bytes"] = doc.MemoryBytes,
            ["deadline_seconds"] = doc.DeadlineSeconds, ["receipt"] = Receipt(doc)
        };
        Ordered(placed, doc);
        if (doc.HostMemoryBytes is { } floor) placed["host_memory_bytes"] = floor;
        if (doc.DiskBytes is { } disk) placed["disk_bytes"] = disk;
        if (doc.Network is { } network) placed["network"] = network;
        if (doc.SitesJson is { } sites) placed["sites"] = JsonNode.Parse(sites);
        if (doc.Port is { } port) placed["port"] = port;
        if (doc.Land == true) placed["land"] = true;
        return ("JobPlaced", placed, at);
    }

    /// <summary>
    /// The order's job answers on its port: its account is told the address, with its key the one way in, and its node hears nothing, since
    /// it told this itself. Once ended, the fact is late and the order no longer listens, so it stays silent.
    /// </summary>
    private void HandleJobListeningV1(JsonElement data, JsonElement metadata) =>
        FoldOrder<Market.JobListeningV1>(data, metadata, (doc, e, ctx) =>
        {
            if (doc.Phase == OrderPhases.Ended) return null;
            var at = At(e.ListeningAt, ctx);
            doc.ListeningAt = at;
            return ("JobListening", new JsonObject { ["job"] = doc.Id, ["order"] = doc.Id, ["port"] = e.Port, ["endpoint"] = doc.Endpoint }, at);
        }, toNode: false);

    /// <summary>
    /// A file of /land is stored: its account hears which and what the order has landed so far, and its node's host hears nothing, as nothing of
    /// a result is theirs. It stands whatever the order's phase. The order keeps the store's position of the last file it added, so one delivered
    /// again adds nothing, as a Cash document does. One in the account's own store (V2) keeps the store on the order, and is told with it in
    /// place of a key of the platform's storage.
    /// </summary>
    private void HandleResultLandedV1(JsonElement data, JsonElement metadata) => FoldResultLanded<Market.ResultLandedV1>(data, metadata);

    private void HandleResultLandedV2(JsonElement data, JsonElement metadata) => FoldResultLanded<Market.ResultLandedV2>(data, metadata);

    private void FoldResultLanded<T>(JsonElement data, JsonElement metadata) where T : Market.ResultLandedV1 =>
        FoldOrder<T>(data, metadata, (doc, e, ctx) =>
        {
            var store = (e as Market.ResultLandedV2)?.Store;
            var position = Recorded;
            if (position is not { } here || doc is not { LandedPosition: { } commit, LandedPreparePosition: { } prepare } || new Position((ulong)commit, (ulong)prepare) < here)
            {
                doc.LandedCount = (doc.LandedCount ?? 0) + 1;
                doc.LandedBytes = (doc.LandedBytes ?? 0) + e.Bytes;
                doc.LandedPosition = (long?)position?.CommitPosition ?? doc.LandedPosition;
                doc.LandedPreparePosition = (long?)position?.PreparePosition ?? doc.LandedPreparePosition;
                doc.LandedStore ??= store;
            }
            return ("ResultLanded", new JsonObject
            {
                ["job"] = doc.Id, ["order"] = doc.Id, ["name"] = e.Name, ["bytes"] = e.Bytes, ["sha256"] = e.Sha256,
                ["key"] = store is null ? $"landed/{doc.Id}/{e.Name}" : null, ["store"] = store,
                ["landed_count"] = doc.LandedCount, ["landed_bytes"] = doc.LandedBytes
            }, At(e.LandedAt, ctx));
        }, toNode: false);

    private void HandleJobStoppingV1(JsonElement data, JsonElement metadata) =>
        FoldOrder<Market.JobStoppingV1>(data, metadata, (doc, e, ctx) =>
        {
            var at = At(e.AskedAt, ctx);
            doc.StoppingSince = at;
            return ("JobStopping", new JsonObject { ["job"] = doc.Job ?? doc.Id, ["order"] = doc.Id, ["peer"] = doc.NodeName, ["reason"] = e.Reason }, at);
        });

    private void HandleJobFailedV1(JsonElement data, JsonElement metadata) =>
        FoldOrder<Market.JobFailedV1>(data, metadata, (doc, e, ctx) =>
        {
            var at = At(e.EndedAt, ctx);
            End(doc, e.Reason.StartsWith(NodeLostReason, StringComparison.Ordinal) ? OrderOutcomes.Lost : OrderOutcomes.Failed, e.Reason, at);
            return ("JobFailed", Ended(doc), at);
        });

    /// <summary>
    /// Its node failed the order before its job started: that node is told to stop it, in a copy kept to it, and the order is queued
    /// again as its next attempt, off the node, the attempt kept with its reason and the node. The account is told JobQueued once more,
    /// with the attempt and why, so a page shows it waiting for another node; the admin feed's copy names the node that failed it; the
    /// node's operator hears it left. Told again from the kept attempt when it is delivered again: a document already at this attempt
    /// (or past it, placed on another node since) is left as it is.
    /// </summary>
    private void HandleJobRequeuedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var account = AccountOf(ctx);
        if (!Load(ctx.CorrelationId, account, DocTypes.Order, nameof(Market.JobRequeuedV1), out var doc)) return;
        var e = data.ToEvent<Market.JobRequeuedV1>();
        var at = At(e.RequeuedAt, ctx);
        var failed = e.Attempt - 1;
        var attempts = doc.AttemptsJson is { } kept ? JsonNode.Parse(kept)!.AsArray() : [];
        var attempt = attempts.OfType<JsonObject>().FirstOrDefault(a => a["attempt"]?.GetValue<int>() == failed);
        if ((doc.Attempt ?? 1) < e.Attempt)
        {
            attempt = new JsonObject
            {
                ["attempt"] = failed, ["reason"] = e.Reason, ["ended_at"] = at, ["node_id"] = e.NodeId, ["node"] = doc.NodeName, ["node_tenant_id"] = doc.NodeTenantId
            };
            attempts.Add(attempt);
            doc.AttemptsJson = attempts.ToJsonString();
            doc.Phase = OrderPhases.Queued; doc.Attempt = e.Attempt; doc.RequeuedAt = at; doc.Applies = at;
            doc.NodeId = null; doc.NodeName = null; doc.NodeTenantId = null; doc.Device = null; doc.PlacedAt = null; doc.StoppingSince = null;
            Unplaced(doc);
            Indexer.Index(doc, account);
            TellOrder(doc, nameof(Market.JobRequeuedV1));
        }
        else if (attempt is null)
        {
            Logger.LogError("{Event} {Id} names attempt {Attempt}, which its document holds no record of: not told", nameof(Market.JobRequeuedV1), doc.Id, e.Attempt);
            return;
        }
        List<AccountEvent> told = [];
        // The operator whose node the order left re-reads get-node, which no longer lists it; told from the attempt kept, a replay too.
        if (attempt["node_tenant_id"]?.GetValue<string>() is { Length: > 0 } leftAccount && leftAccount != account && attempt["node_id"]?.GetValue<string>() is { Length: > 0 } leftNode)
            told.Add(OperatorNodeChangedOn(leftAccount, leftNode, attempt["node"]?.GetValue<string>(), nameof(Market.JobRequeuedV1), at));
        if (attempt["node_tenant_id"]?.GetValue<string>() is { Length: > 0 } operatorAccount)
            told.Add(new(operatorAccount, Envelope("JobStopping", new JsonObject { ["job"] = doc.Id, ["order"] = doc.Id, ["peer"] = attempt["node"]?.GetValue<string>(), ["reason"] = e.Reason }, doc.Id, at, e.NodeId, nodeOnly: true)));
        var queued = new JsonObject
        {
            ["order"] = doc.Id, ["cloud"] = doc.Cloud, ["image"] = doc.Image, ["deadline_seconds"] = doc.DeadlineSeconds,
            ["attempt"] = e.Attempt, ["reason"] = e.Reason, ["receipt"] = QueuedReceipt(doc)
        };
        Ordered(queued, doc);
        if (doc.DiskBytes is { } disk) queued["disk_bytes"] = disk;
        var admin = AdminCopy(doc, "JobQueued", queued, at);
        admin.Envelope["data"]!["node_id"] = e.NodeId;
        told.Add(new(account, Envelope("JobQueued", queued, doc.Id, at, node: null, nodeOnly: false)));
        told.Add(admin);
        _changes.Append(Recorded, told);
    }

    /// <summary>
    /// The order's end, metered: kept on its document for the bill, told to the ordering account with what it was billed and why and
    /// never the node, and to the admin feed with the account and the node as every order's fact is; never to the node's operator.
    /// </summary>
    private void HandleRunMeteredV1(JsonElement data, JsonElement metadata) =>
        FoldOrder<Market.RunMeteredV1>(data, metadata, (doc, e, ctx) =>
        {
            var at = At(e.EndedAt, ctx);
            doc.MeteredSeconds = e.Seconds;
            doc.BilledSeconds = e.BilledSeconds;
            doc.BilledMillionths = e.AmountMillionths;
            doc.MeteredCause = e.Cause;
            return ("RunMetered", new JsonObject
            {
                ["order"] = doc.Id, ["seconds"] = e.Seconds, ["billed_seconds"] = e.BilledSeconds, ["cost"] = e.AmountMillionths / 1_000_000m,
                ["currency"] = e.Currency, ["cause"] = e.Cause
            }, at);
        }, toNode: false);

    private void HandleJobStoppedV1(JsonElement data, JsonElement metadata) =>
        FoldOrder<Market.JobStoppedV1>(data, metadata, (doc, e, ctx) =>
        {
            var at = At(e.EndedAt, ctx);
            var wasEnded = doc.Phase == OrderPhases.Ended;
            End(doc, OrderOutcomes.Stopped, e.Reason, at);
            ExpectOutput(doc, wasEnded);
            return ("JobStopped", Ended(doc), at);
        });

    /// <summary>
    /// A fact the node told, re-told on the ordering account's stream under the order's correlation (its id becomes the stream's):
    /// verbatim and addressed to the node when it is that account's own, else with the node opaque (source windlet-node, no peer, no
    /// device). What it says of the order is timed by the platform's clock.
    /// </summary>
    private void HandleNodeFactReportedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var account = AccountOf(ctx);
        if (!Load(ctx.CorrelationId, account, DocTypes.Order, nameof(Market.NodeFactReportedV1), out var doc)) return;
        var e = data.ToEvent<Market.NodeFactReportedV1>();
        var at = At(e.ReportedAt, ctx);
        JsonObject? fact = null;
        try { fact = JsonNode.Parse(e.Fact) as JsonObject; } catch (JsonException) { }
        if (fact is null) Logger.LogError("{Event} {FactId} on order {Order} is not a CloudEvent object: the order is folded, nothing is re-told", nameof(Market.NodeFactReportedV1), e.FactId, doc.Id);
        var factData = fact?["data"] as JsonObject;
        var wasEnded = doc.Phase == OrderPhases.Ended;
        if (doc.Phase != OrderPhases.Ended)
            switch (e.FactType)
            {
                case "ImagePulling" when doc.Phase == OrderPhases.Queued:
                    doc.Phase = OrderPhases.Pulling;
                    break;
                case "JobStarted":
                    doc.Phase = OrderPhases.Running;
                    doc.StartedAt ??= at;
                    doc.Job = Text(factData, "job") ?? doc.Id;
                    break;
                case "InputsFetched":
                    doc.FetchedObjects = (int?)Number(factData, "objects");
                    doc.FetchedBytes = Number(factData, "bytes");
                    doc.FetchedSeconds = (int?)Number(factData, "seconds");
                    break;
                case "JobFinished":
                    End(doc, OrderOutcomes.Finished, null, at);
                    doc.ExitCode = factData?["exit_code"] is JsonValue exit && exit.TryGetValue<int>(out var code) ? code : null;
                    break;
                case "JobFailed":
                    End(doc, OrderOutcomes.Failed, Text(factData, "reason"), at);
                    break;
                case "JobStopped":
                    End(doc, OrderOutcomes.Stopped, Text(factData, "reason") ?? "stopped by its client", at);
                    break;
            }
        ExpectOutput(doc, wasEnded, factData?["output_follows"] is JsonValue follows && follows.TryGetValue<bool>(out var says) && says);
        doc.Applies = at;
        Indexer.Index(doc, account);
        var operatorTold = TellOrder(doc, nameof(Market.NodeFactReportedV1));
        if (fact is null)
        {
            _changes.Append(Recorded, [OrderChangedOn(doc, nameof(Market.NodeFactReportedV1)), .. operatorTold]);
            return;
        }
        var envelope = (JsonObject)fact.DeepClone();
        envelope.Remove("id");
        envelope.Remove(AudienceAttribute);
        envelope.Remove(NodeAttribute);
        envelope["specversion"] = "1.0";
        envelope["correlationid"] = doc.Id;
        envelope["time"] ??= at.ToString("O");
        var admin = (JsonObject)envelope.DeepClone();
        admin["source"] = EventSource;
        admin["data"] = AdminOrderData(doc, admin["data"] as JsonObject ?? new JsonObject());
        if (doc.NodeId is { } node && doc.NodeTenantId == doc.TenantId) envelope[NodeAttribute] = node;
        else if (doc.NodeTenantId is { Length: > 0 })
        {
            envelope["source"] = NodeSource;
            if (envelope["data"] is JsonObject told) Opaque(told);
        }
        _changes.Append(Recorded, [new AccountEvent(account, envelope), .. operatorTold, new AccountEvent(AdminFeed, admin)]);
    }

    /// <summary>A fact the market decided about an order, folded onto it; the fact it tells is addressed to the node it is placed on.</summary>
    private void FoldOrder<TEvent>(JsonElement data, JsonElement metadata, Func<PlatformDoc, TEvent, EventContext, (string Type, JsonObject Data, DateTime At)?> apply, bool toNode = true)
    {
        var ctx = EventContext.From(metadata);
        var account = AccountOf(ctx);
        if (!Load(ctx.CorrelationId, account, DocTypes.Order, typeof(TEvent).Name, out var doc)) return;
        if (apply(doc, data.ToEvent<TEvent>(), ctx) is not var (type, told, at)) return;
        doc.Applies = at;
        Indexer.Index(doc, account);
        TellAccountStream(doc, type, told, at, toNode, TellOrder(doc, typeof(TEvent).Name));
    }

    private static void ExpectOutput(PlatformDoc doc, bool wasEnded, bool followsAFailure = false)
    {
        if (!wasEnded && doc.Phase == OrderPhases.Ended && doc.StartedAt is not null && doc.DiskBytes is not null && (doc.Outcome is OrderOutcomes.Finished or OrderOutcomes.Stopped || followsAFailure))
            doc.OutputState = OutputStates.Pending;
    }

    private void HandleInputsResolvedV1(JsonElement data, JsonElement metadata) => FoldInputsResolved<Market.InputsResolvedV1>(data, metadata);

    private void HandleInputsResolvedV2(JsonElement data, JsonElement metadata) => FoldInputsResolved<Market.InputsResolvedV2>(data, metadata);

    private void FoldInputsResolved<T>(JsonElement data, JsonElement metadata) where T : Market.InputsResolvedV1
    {
        var ctx = EventContext.From(metadata);
        var account = AccountOf(ctx);
        if (!Load(ctx.CorrelationId, account, DocTypes.Order, typeof(T).Name, out var doc)) return;
        var e = data.ToEvent<T>();
        doc.ResolvedInputsJson = Flat.Json(e.Inputs ?? []);
        doc.Applies = At(e.ResolvedAt, ctx);
        Indexer.Index(doc, account);
        _changes.Append(Recorded, [OrderChangedOn(doc, typeof(T).Name), .. TellOrder(doc, typeof(T).Name)]);
    }

    private void HandleOutputsStoredV1(JsonElement data, JsonElement metadata) => FoldOutputsStored<Market.OutputsStoredV1>(data, metadata, _ => null);

    private void HandleOutputsStoredV2(JsonElement data, JsonElement metadata) => FoldOutputsStored<Market.OutputsStoredV2>(data, metadata, e => e.Archive);

    private void HandleOutputsStoredV3(JsonElement data, JsonElement metadata) => FoldOutputsStored<Market.OutputsStoredV3>(data, metadata, e => e.Archive);

    private void FoldOutputsStored<TEvent>(JsonElement data, JsonElement metadata, Func<TEvent, string?> archive) where TEvent : Market.OutputsStoredV1 =>
        FoldOrder<TEvent>(data, metadata, (doc, e, ctx) =>
        {
            var at = At(e.StoredAt, ctx);
            doc.OutputState = OutputStates.Stored;
            doc.OutputArchive = archive(e);
            doc.OutputStore = (e as Market.OutputsStoredV3)?.Store;
            doc.OutputSha256 = (e as Market.OutputsStoredV3)?.Sha256;
            doc.OutputBytes = e.Bytes;
            doc.OutputFileCount = e.FileCount;
            doc.OutputFilesJson = Flat.Json(e.Files ?? []);
            doc.OutputFilesTruncated = e.FilesTruncated;
            doc.OutputSeconds = e.Seconds;
            doc.OutputReason = null;
            doc.OutputAt = at;
            return ("OutputsStored", new JsonObject
            {
                ["order"] = doc.Id, ["bytes"] = e.Bytes, ["files"] = new JsonArray((e.Files ?? []).Take(OutputFilesTold).Select(f => (JsonNode)new JsonObject { ["path"] = f.Path, ["bytes"] = f.Bytes }).ToArray()),
                ["files_truncated"] = e.FilesTruncated || e.FileCount > (e.Files ?? []).Count, ["seconds"] = e.Seconds
            }, at);
        }, toNode: false);

    private void HandleOutputListedV1(JsonElement data, JsonElement metadata) => FoldOutputListed<Market.OutputListedV1>(data, metadata);

    private void HandleOutputListedV2(JsonElement data, JsonElement metadata) => FoldOutputListed<Market.OutputListedV2>(data, metadata);

    private void FoldOutputListed<TEvent>(JsonElement data, JsonElement metadata) where TEvent : Market.OutputListedV1
    {
        var ctx = EventContext.From(metadata);
        var account = AccountOf(ctx);
        var name = typeof(TEvent).Name;
        if (!Load(ctx.CorrelationId, account, DocTypes.Order, name, out var doc)) return;
        var e = data.ToEvent<TEvent>();
        var held = Flat.Parse<List<Market.OutputFile>>(doc.OutputFilesJson) ?? [];
        doc.OutputFilesJson = Flat.Json(held.Take(e.From).Concat(e.Files ?? []).ToList());
        doc.Applies = At(e.ListedAt, ctx);
        Indexer.Index(doc, account);
        _changes.Append(Recorded, [OrderChangedOn(doc, name), .. TellOrder(doc, name)]);
    }

    private void HandleOutputFailedV1(JsonElement data, JsonElement metadata) =>
        FoldOrder<Market.OutputFailedV1>(data, metadata, (doc, e, ctx) =>
        {
            var at = At(e.FailedAt, ctx);
            doc.OutputState = OutputStates.Failed;
            doc.OutputReason = e.Reason;
            doc.OutputAt = at;
            return ("OutputFailed", new JsonObject { ["order"] = doc.Id, ["reason"] = e.Reason }, at);
        }, toNode: false);

    private void HandleOutputForgottenV1(JsonElement data, JsonElement metadata) =>
        FoldOrder<Market.OutputForgottenV1>(data, metadata, (doc, e, ctx) =>
        {
            var at = At(e.ForgottenAt, ctx);
            doc.OutputState = OutputStates.Forgotten;
            doc.OutputAt = at;
            return ("OutputForgotten", new JsonObject { ["order"] = doc.Id }, at);
        }, toNode: false);

    /// <summary>The order's own value of how long its output is kept: an order with no fact of its own, told as OrderChanged, and as StorageChanged, since get-storage lists the outputs.</summary>
    private void HandleOutputKeepSetV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var account = AccountOf(ctx);
        if (!Load(ctx.CorrelationId, account, DocTypes.Order, nameof(Market.OutputKeepSetV1), out var doc)) return;
        var e = data.ToEvent<Market.OutputKeepSetV1>();
        (doc.KeepDays, doc.KeepUntil, doc.Applies) = (e.Days, e.Until, At(e.SetAt, ctx));
        Indexer.Index(doc, account);
        if (LiveProcessingStarted) Indexer.WaitForIndex(account);
        _changes.Append(Recorded, [OrderChangedOn(doc, nameof(Market.OutputKeepSetV1)), StorageChangedOn(account, nameof(Market.OutputKeepSetV1), doc.Applies), .. TellOrder(doc, nameof(Market.OutputKeepSetV1))]);
    }

    /// <summary>What the order is for, in its sender's words (Windlet.Ui#281): kept on its document and told as OrderChanged.</summary>
    private void HandleOrderNamedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var account = AccountOf(ctx);
        if (!Load(ctx.CorrelationId, account, DocTypes.Order, nameof(Market.OrderNamedV1), out var doc)) return;
        var e = data.ToEvent<Market.OrderNamedV1>();
        (doc.OrderName, doc.Applies) = (Text(e.Name), At(e.NamedAt, ctx));
        Indexer.Index(doc, account);
        if (LiveProcessingStarted) Indexer.WaitForIndex(account);
        _changes.Append(Recorded, [OrderChangedOn(doc, nameof(Market.OrderNamedV1)), .. TellOrder(doc, nameof(Market.OrderNamedV1))]);
    }

    /// <summary>The one node the order runs on (Windlet.Ui#288), which get-orders serves as held_to: an order with no fact of its own, told as OrderChanged.</summary>
    private void HandleJobHeldToNodeV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var account = AccountOf(ctx);
        if (!Load(ctx.CorrelationId, account, DocTypes.Order, nameof(Market.JobHeldToNodeV1), out var doc)) return;
        var e = data.ToEvent<Market.JobHeldToNodeV1>();
        (doc.HeldToNode, doc.Applies) = (Text(e.Node), At(e.HeldAt, ctx));
        Indexer.Index(doc, account);
        if (LiveProcessingStarted) Indexer.WaitForIndex(account);
        _changes.Append(Recorded, [OrderChangedOn(doc, nameof(Market.JobHeldToNodeV1)), .. TellOrder(doc, nameof(Market.JobHeldToNodeV1))]);
    }

    private sealed record OutputName(string Path, string Name);

    /// <summary>The name a person gave one file of the output, set, replaced or (no name) removed: an order with no fact of its own, told as OrderChanged, and as StorageChanged, since get-storage lists the outputs.</summary>
    private void HandleOutputFileNamedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var account = AccountOf(ctx);
        if (!Load(ctx.CorrelationId, account, DocTypes.Order, nameof(Market.OutputFileNamedV1), out var doc)) return;
        var e = data.ToEvent<Market.OutputFileNamedV1>();
        var names = (Flat.Parse<List<OutputName>>(doc.OutputNamesJson) ?? []).Where(n => n.Path != e.Path).ToList();
        if (!string.IsNullOrEmpty(e.Name)) names.Add(new OutputName(e.Path, e.Name));
        doc.OutputNamesJson = names.Count == 0 ? null : Flat.Json(names.OrderBy(n => n.Path, StringComparer.Ordinal).ToList());
        doc.Applies = At(e.NamedAt, ctx);
        Indexer.Index(doc, account);
        if (LiveProcessingStarted) Indexer.WaitForIndex(account);
        _changes.Append(Recorded, [OrderChangedOn(doc, nameof(Market.OutputFileNamedV1)), StorageChangedOn(account, nameof(Market.OutputFileNamedV1), doc.Applies), .. TellOrder(doc, nameof(Market.OutputFileNamedV1))]);
    }

    /// <summary>Results set on the order or (0 bytes) cleared (Windlet.Ui#271): their size and when, told as OrderChanged, so its page reads them again, and as StorageChanged, since they count in the account's storage.</summary>
    private void HandleOrderResultsSetV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var account = AccountOf(ctx);
        if (!Load(ctx.CorrelationId, account, DocTypes.Order, nameof(Market.OrderResultsSetV1), out var doc)) return;
        var e = data.ToEvent<Market.OrderResultsSetV1>();
        var at = At(e.SetAt, ctx);
        doc.ResultsBytes = e.Bytes > 0 ? e.Bytes : null;
        doc.ResultsSetAt = e.Bytes > 0 ? at : null;
        doc.Applies = at;
        Indexer.Index(doc, account);
        if (LiveProcessingStarted) Indexer.WaitForIndex(account);
        _changes.Append(Recorded, [OrderChangedOn(doc, nameof(Market.OrderResultsSetV1)), StorageChangedOn(account, nameof(Market.OrderResultsSetV1), doc.Applies), .. TellOrder(doc, nameof(Market.OrderResultsSetV1))]);
    }

    private void HandleOutputExpiredV1(JsonElement data, JsonElement metadata) =>
        FoldOrder<Market.OutputExpiredV1>(data, metadata, (doc, e, ctx) =>
        {
            var at = At(e.ExpiredAt, ctx);
            doc.OutputState = OutputStates.Forgotten;
            doc.OutputReason = e.Reason;
            doc.OutputAt = at;
            return ("OutputExpired", new JsonObject { ["order"] = doc.Id, ["reason"] = e.Reason }, at);
        }, toNode: false);

    private static long? Number(JsonObject? o, string name) => o?[name] is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;

    private static void End(PlatformDoc doc, string outcome, string? reason, DateTime at)
    {
        if (doc.Phase == OrderPhases.Ended) return;
        doc.Phase = OrderPhases.Ended;
        doc.Outcome = outcome;
        doc.Reason = Text(reason);
        doc.EndedAt = at;
    }

    private static JsonObject Ended(PlatformDoc doc)
    {
        var told = new JsonObject { ["job"] = doc.Job ?? doc.Id, ["order"] = doc.Id, ["peer"] = doc.NodeName };
        if (doc.Reason is { } reason) told["reason"] = reason;
        return told;
    }

    /// <summary>
    /// The order's receipt: an order by size names its size, price and currency; one by an offer or a filter (Windlet.Ui#141) names what it
    /// asked for and the offers it accepts at their queued prices (never the device names its cards are matched by), with the highest as its
    /// price until its placement (Windlet.Ui#142) names the offer and model it was placed as and sets that offer's price. Placed on a node of its
    /// own account's, every price on it is 0, however it was ordered (Windlet.Ui#173).
    /// </summary>
    private static JsonObject Receipt(PlatformDoc doc, bool placed = true)
    {
        var own = placed && doc.NodeTenantId is { } nodeTenant && string.Equals(nodeTenant, doc.TenantId, StringComparison.Ordinal);
        if (doc.Asked is not { } asked) return new() { ["size"] = doc.Size, ["price_per_second"] = own ? 0d : doc.PricePerSecond, ["currency"] = doc.Currency };
        var accepted = new JsonArray([.. (JsonNode.Parse(doc.AcceptedJson ?? "[]") as JsonArray ?? []).OfType<JsonObject>().Select(a => (JsonNode)new JsonObject
        {
            ["offer"] = a["offer"]?.DeepClone(), ["model"] = a["model"]?.DeepClone(), ["price_per_second"] = own ? 0d : a["price_per_second"]?.DeepClone()
        })]);
        var receipt = new JsonObject { ["asked"] = asked, ["accepted"] = accepted };
        if (doc.Offer is { } offer)
        {
            receipt["offer"] = offer;
            receipt["model"] = doc.Model;
        }
        receipt["price_per_second"] = own ? 0d : doc.PricePerSecond;
        receipt["currency"] = doc.Currency;
        return receipt;
    }

    /// <summary>
    /// The order made searchable before its fold is told. Returned: what the change stream tells the node's operator, whose get-node
    /// lists the order, for the caller's one append, when the node is another account's (a node of the orderer's own account is told
    /// the order's facts themselves) and the fold moves what get-node lists of it (<see cref="OperatorHears"/>): never its metering,
    /// its landings, its port or its output, which are the renter's.
    /// </summary>
    private AccountEvent[] TellOrder(PlatformDoc doc, string eventName)
    {
        var account = doc.TenantId!;
        // The API reads an order by a search, which lags a write by a refresh: searchable before anyone is told, so a node that
        // hears JobPlaced and reports at once finds its order placed, and a reader told it ended reads it ended.
        if (LiveProcessingStarted) Indexer.WaitForIndex(account);
        if (doc.NodeTenantId is not { Length: > 0 } operatorAccount || operatorAccount == account) return [];
        return doc.NodeId is { Length: > 0 } node && OperatorHears.Contains(Unversioned(eventName)) ? [OperatorNodeChangedOn(operatorAccount, node, doc.NodeName, eventName, doc.Applies)] : [];
    }

    /// <summary>The folds of another account's order that move what its node's get-node lists: placed, a node fact, a stop asked, an end (its requeue off the node is told apart).</summary>
    private static readonly HashSet<string> OperatorHears = ["JobPlaced", "NodeFactReported", "JobStopping", "JobFailed", "JobStopped"];

    /// <summary>
    /// <c>OrderChanged</c> on the ordering account's stream (Windlet.Ui#136) for a fold that tells no fact of its own (its inputs resolved,
    /// its output's list grown): the order's id and the event's name, never its data; the page and the agent re-read get-order.
    /// </summary>
    public static AccountEvent OrderChangedOn(PlatformDoc order, string eventName) =>
        new(order.TenantId!, Envelope("OrderChanged", new JsonObject { ["order"] = order.Id, ["event"] = Unversioned(eventName) }, order.Id, order.Applies, node: null, nodeOnly: false));

    /// <summary>
    /// <c>NodeChanged</c> on the stream of the account whose node another account's order moved on (Windlet.Ui#136): the node's name and
    /// the event's name, correlated by the node's id, never the order nor its account; the operator's page re-reads get-node.
    /// </summary>
    public static AccountEvent OperatorNodeChangedOn(string operatorAccount, string node, string? name, string eventName, DateTime at) =>
        new(operatorAccount, Envelope("NodeChanged", new JsonObject { ["node"] = name, ["event"] = Unversioned(eventName) }, node, at, node: null, nodeOnly: false));

    /// <summary>
    /// One of the platform's own facts on the ordering account's stream; with <paramref name="toNode"/>, addressed to the node the
    /// order is placed on: by its id there when the node is that account's own, else in a copy on the node's account kept to it,
    /// and the orderer's copy names neither that node nor its device.
    /// </summary>
    private void TellAccountStream(PlatformDoc order, string type, JsonObject data, DateTime at, bool toNode, AccountEvent[] operatorTold)
    {
        var admin = AdminCopy(order, type, data, at);
        var node = toNode ? order.NodeId : null;
        var sameAccount = node is not null && order.NodeTenantId == order.TenantId;
        var foreign = order.NodeTenantId is { Length: > 0 } && order.NodeTenantId != order.TenantId;
        var nodeCopy = foreign && node is not null ? (JsonObject)data.DeepClone() : null;
        // Another account's node is told the offer its card was placed as, never the others the order accepts nor their prices.
        if (nodeCopy?["receipt"] is JsonObject receipt) receipt.Remove("accepted");
        if (foreign) Opaque(data);
        // Both copies in one append: the checkpoint moves past the event only once the broker holds both.
        List<AccountEvent> told = [new(order.TenantId!, Envelope(type, data, order.Id, at, sameAccount ? node : null, nodeOnly: false))];
        if (nodeCopy is not null)
            told.Add(new(order.NodeTenantId!, Envelope(type, nodeCopy, order.Id, at, node, nodeOnly: true)));
        told.AddRange(operatorTold);
        told.Add(admin);
        _changes.Append(Recorded, told);
    }

    /// <summary>
    /// An order's fact as the admin feed tells it: the data as it was before another account's node was made opaque, with the
    /// ordering account and the node's id (once placed) added and the args left out.
    /// </summary>
    private static AccountEvent AdminCopy(PlatformDoc order, string type, JsonObject data, DateTime at) =>
        new(AdminFeed, Envelope(type, AdminOrderData(order, (JsonObject)data.DeepClone()), order.Id, at, node: null, nodeOnly: false));

    private static JsonObject AdminOrderData(PlatformDoc order, JsonObject data)
    {
        data.Remove("args");
        data.Remove("inputs");
        data.Remove("files");
        data.Remove("name");
        data.Remove("key");
        data.Remove("sha256");
        data.Remove("store");
        data["account"] = order.TenantId;
        if (order.NodeId is { Length: > 0 } nodeId) data["node_id"] = nodeId;
        return data;
    }

    /// <summary>Another account's node is opaque to the orderer: what it is told carries neither the node's name nor its device.</summary>
    private static void Opaque(JsonObject told)
    {
        told.Remove("peer");
        told.Remove("device");
    }

    private static JsonObject Envelope(string type, JsonObject data, string correlationId, DateTime at, string? node, bool nodeOnly)
    {
        var envelope = new JsonObject
        {
            ["specversion"] = "1.0", ["source"] = EventSource, ["type"] = type, ["datacontenttype"] = "application/json", ["time"] = at.ToString("O"),
            ["correlationid"] = correlationId, ["data"] = data
        };
        if (node is not null) envelope[NodeAttribute] = node;
        if (nodeOnly) envelope[AudienceAttribute] = "node";
        return envelope;
    }

    // ── Node (Hosting, the operator's partition, id = the node's id) ──

    private void HandleNodeRegisteredV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<Market.NodeRegisteredV1>();
        var account = ctx.TenantId ?? Account(e.TenantId);
        if (_dataReader.TryGet(ctx.CorrelationId, account, out var held) && held.DocType != DocTypes.Node)
        {
            Logger.LogError("{Event} {Id} names a {DocType} of account {Account}: not projected over it", nameof(Market.NodeRegisteredV1), ctx.CorrelationId, held.DocType, account);
            return;
        }
        var at = At(e.RegisteredAt, ctx);
        var doc = new PlatformDoc
        {
            Id = ctx.CorrelationId, DocType = DocTypes.Node, CorrelationId = ctx.CorrelationId, TenantId = account, Applies = at, CreatedAt = at,
            Name = e.Name, State = NodeStates.Registered, KeyHash = e.KeyHash, KeyLabel = e.Name, KeyCreatedAt = at, RegisteredAt = at
        };
        Indexer.Index(doc, account);
        var owner = account == _fleetTenantId ? new JsonObject { ["kind"] = "fleet" } : new JsonObject { ["kind"] = "hosted", ["account"] = account };
        TellNode(doc, nameof(Market.NodeRegisteredV1),
            [NodeChangedOn(doc, nameof(Market.NodeRegisteredV1)), new AccountEvent(AdminFeed, Envelope("NodeRegistered", new JsonObject { ["node_id"] = doc.Id, ["node"] = doc.Name, ["owner"] = owner }, doc.Id, at, node: null, nodeOnly: false))]);
    }

    private void HandleNodeKeyReplacedV1(JsonElement data, JsonElement metadata) =>
        FoldNode<Market.NodeKeyReplacedV1>(data, metadata, (doc, e, ctx) =>
        {
            doc.KeyHash = e.KeyHash; doc.KeyCreatedAt = At(e.ReplacedAt, ctx); doc.KeyRevokedAt = null;
            return doc.KeyCreatedAt.Value;
        });

    private void HandleNodeSettingSetV1(JsonElement data, JsonElement metadata) =>
        FoldNode<Market.NodeSettingSetV1>(data, metadata, (doc, e, ctx) =>
        {
            var settings = string.IsNullOrEmpty(doc.NodeSettingsJson)
                ? new SortedDictionary<string, long>(StringComparer.Ordinal)
                : new SortedDictionary<string, long>(JsonSerializer.Deserialize<Dictionary<string, long>>(doc.NodeSettingsJson)!, StringComparer.Ordinal);
            if (e.Value is { } value) settings[e.Name] = value;
            else settings.Remove(e.Name);
            doc.NodeSettingsJson = settings.Count == 0 ? null : JsonSerializer.Serialize(settings);
            return At(e.SetAt, ctx);
        });

    private void HandleNodeKeyRevokedV1(JsonElement data, JsonElement metadata) =>
        FoldNode<Market.NodeKeyRevokedV1>(data, metadata, (doc, e, ctx) =>
        {
            doc.KeyHash = null; doc.KeyRevokedAt = At(e.RevokedAt, ctx);
            return doc.KeyRevokedAt.Value;
        });

    /// <summary>
    /// A node of the fleet starts onboarding: its document, with the token's hash and expiry and no key, or the token replaced on
    /// the one still onboarding.
    /// </summary>
    private void HandleNodeOnboardingStartedV1(JsonElement data, JsonElement metadata)
    {
        var ctx = EventContext.From(metadata);
        var e = data.ToEvent<Market.NodeOnboardingStartedV1>();
        var account = ctx.TenantId ?? Account(e.TenantId);
        var at = At(e.StartedAt, ctx);
        if (_dataReader.TryGet(ctx.CorrelationId, account, out var held))
        {
            if (held.DocType != DocTypes.Node)
            {
                Logger.LogError("{Event} {Id} names a {DocType} of account {Account}: not projected over it", nameof(Market.NodeOnboardingStartedV1), ctx.CorrelationId, held.DocType, account);
                return;
            }
            held.TokenHash = e.TokenHash; held.ExpiresAt = e.ExpiresAt; held.Applies = at;
            held.BroughtOnBy ??= PersonOf(ctx);
            Indexer.Index(held, account);
            TellNode(held, nameof(Market.NodeOnboardingStartedV1), [NodeChangedOn(held, nameof(Market.NodeOnboardingStartedV1)), .. AdminStatus(held, NodeStatuses.Onboarding, at)]);
            return;
        }
        var doc = new PlatformDoc
        {
            Id = ctx.CorrelationId, DocType = DocTypes.Node, CorrelationId = ctx.CorrelationId, TenantId = account, Applies = at, CreatedAt = at,
            Name = e.Name, State = NodeStates.Registered, Status = NodeStatuses.Onboarding, TokenHash = e.TokenHash, ExpiresAt = e.ExpiresAt, RegisteredAt = at,
            BroughtOnBy = PersonOf(ctx)
        };
        Indexer.Index(doc, account);
        TellNode(doc, nameof(Market.NodeOnboardingStartedV1), [NodeChangedOn(doc, nameof(Market.NodeOnboardingStartedV1)), .. AdminStatus(doc, NodeStatuses.Onboarding, at)]);
    }

    /// <summary>The person a command came from, their session's or their agent's (sender-kind person or agent); null for an administrator's, a node's or the platform's.</summary>
    private static string? PersonOf(EventContext ctx) => ctx.SenderKind is "person" or "agent" && !string.IsNullOrWhiteSpace(ctx.SenderId) ? ctx.SenderId : null;

    private void HandleNodeOnboardedV1(JsonElement data, JsonElement metadata) =>
        FoldNode<Market.NodeOnboardedV1>(data, metadata, (doc, e, ctx) =>
        {
            var at = At(e.OnboardedAt, ctx);
            doc.Status = NodeStatuses.Onboarded; doc.TokenHash = null; doc.ExpiresAt = null; doc.OnboardedAt = at;
            doc.KeyHash = e.KeyHash; doc.KeyLabel = doc.Name; doc.KeyCreatedAt = at; doc.KeyRevokedAt = null;
            return at;
        }, WithStatus);

    private void HandleNodeRetiredV1(JsonElement data, JsonElement metadata) =>
        FoldNode<Market.NodeRetiredV1>(data, metadata, (doc, e, ctx) =>
        {
            var at = At(e.RetiredAt, ctx);
            doc.Status = NodeStatuses.Retired; doc.RetiredAt = at; doc.TokenHash = null; doc.ExpiresAt = null; doc.IdleSince = null;
            if (doc.KeyHash is not null) doc.KeyRevokedAt = at;
            doc.KeyHash = null;
            return at;
        }, WithStatus);

    /// <summary>
    /// A node's lifecycle status changed (onboarding, onboarded, open, closed, retired): told on the admin feed alone, as
    /// <c>NodeStatusChanged</c> with the node's id, name and status, since only the administrators act on it. Told for every
    /// fold of the fact, a replay over the last index included, so the feed never misses a status the checkpoint has not passed.
    /// Told in the fold's one append, after the account's own <c>NodeChanged</c>.
    /// </summary>
    private static AccountEvent[] WithStatus(PlatformDoc doc, string eventName) => [NodeChangedOn(doc, eventName), .. AdminStatus(doc, doc.Status, doc.Applies)];

    private static AccountEvent[] AdminStatus(PlatformDoc doc, string? status, DateTime at) =>
        status is null ? [] : [new AccountEvent(AdminFeed, Envelope("NodeStatusChanged", new JsonObject { ["node_id"] = doc.Id, ["node"] = doc.Name, ["status"] = status }, doc.Id, at, node: null, nodeOnly: false))];

    /// <summary>
    /// Up or lost: the operator's stream hears it, correlated by the node's id, which is how the node reads its own state. A node
    /// in any state but up is not idle (Windlet.Ui#204): its <c>IdleSince</c> goes with the state, in the same write and the same telling.
    /// </summary>
    private void HandleNodeStateChangedV1(JsonElement data, JsonElement metadata)
    {
        FoldNode<Market.NodeStateChangedV1>(data, metadata, (doc, e, ctx) =>
        {
            var at = At(e.ChangedAt, ctx);
            doc.State = e.State;
            if (e.State != NodeStates.Up) doc.IdleSince = null;
            return at;
        }, (doc, _) =>
        [
            new AccountEvent(doc.TenantId!, Envelope("NodeStateChanged", new JsonObject { ["node"] = doc.Name, ["state"] = doc.State }, doc.Id, doc.Applies, node: null, nodeOnly: false)),
            new AccountEvent(AdminFeed, Envelope("NodeStateChanged", new JsonObject { ["node_id"] = doc.Id, ["node"] = doc.Name, ["state"] = doc.State }, doc.Id, doc.Applies, node: null, nodeOnly: false))
        ]);
    }

    /// <summary>
    /// The node's document with the fact folded on, landed and told; null when there is none to fold onto. What the change stream
    /// is told is <paramref name="told"/>, in one append: by default the account's <c>NodeChanged</c> alone.
    /// </summary>
    private PlatformDoc? FoldNode<TEvent>(JsonElement data, JsonElement metadata, Func<PlatformDoc, TEvent, EventContext, DateTime> apply, Func<PlatformDoc, string, AccountEvent[]>? told = null)
    {
        var ctx = EventContext.From(metadata);
        var account = AccountOf(ctx);
        if (!Load(ctx.CorrelationId, account, DocTypes.Node, typeof(TEvent).Name, out var doc)) return null;
        doc.Applies = apply(doc, data.ToEvent<TEvent>(), ctx);
        Indexer.Index(doc, account);
        var name = typeof(TEvent).Name;
        TellNode(doc, name, told?.Invoke(doc, name) ?? [NodeChangedOn(doc, name)]);
        return doc;
    }

    private void TellNode(PlatformDoc doc, string eventName, AccountEvent[] told)
    {
        // A node's key and its state are read by a search too: searchable before the key is answered or the state told.
        if (LiveProcessingStarted) Indexer.WaitForIndex(doc.TenantId);
        _changes.Append(Recorded, told);
    }

    /// <summary>
    /// <c>NodeChanged</c> on the node's account's stream (Windlet.Ui#136): its name, the event's name without its version, and when; never
    /// its key's hash or label. Correlated by the node's id, as NodeStateChanged is; not addressed to the node itself.
    /// </summary>
    public static AccountEvent NodeChangedOn(PlatformDoc doc, string eventName) =>
        new(doc.TenantId!, Envelope("NodeChanged", new JsonObject { ["node"] = doc.Name, ["event"] = Unversioned(eventName) }, doc.Id, doc.Applies, node: null, nodeOnly: false));

    private static string? Text(JsonObject? o, string name) => o?[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length > 0 ? s.Trim() : null;
}

/// <summary>The phases an order goes through, as Windlet.Market's Ordering names them and the API serves them.</summary>
public static class OrderPhases
{
    public const string Queued = "queued";
    public const string Pulling = "pulling";
    public const string Running = "running";
    public const string Ended = "ended";
}

public static class OutputStates
{
    public const string Pending = "pending";
    public const string Stored = "stored";
    public const string Failed = "failed";
    public const string Forgotten = "forgotten";
}

public static class OrderOutcomes
{
    public const string Finished = "finished";
    public const string Failed = "failed";
    public const string Stopped = "stopped";
    public const string Lost = "lost";
}

public static class NodeStates
{
    public const string Registered = "registered";
    public const string Up = "up";
    public const string Lost = "lost";
}

/// <summary>Where a node is on the market, as Windlet.Market's Hosting names it: a node of the fleet's lifecycle.</summary>
public static class NodeStatuses
{
    public const string Onboarding = "onboarding";
    public const string Onboarded = "onboarded";
    public const string Open = "open";
    public const string Closed = "closed";
    public const string Retired = "retired";
}
