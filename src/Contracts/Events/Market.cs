namespace Windlet.Synchroniser.Contracts.Events.Market;

// The events of Windlet.Market (category WindletMarket), in the component's shape: what a projection reads, nothing else.
// An order's are on its own stream (`WindletMarket-Ordering-<order id>`, `$correlationId` the order, `tenant-id` the ordering
// account); a node's on its own (`WindletMarket-Hosting-<node id>`, `$correlationId` the node, `tenant-id` its operator).

/// <summary>An order taken: what it runs, its floors, the receipt it is billed at.</summary>
public class JobQueuedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string Size { get; set; } = string.Empty;
    public string Image { get; set; } = string.Empty;
    public List<string>? Args { get; set; }
    public int? DeadlineSeconds { get; set; }
    public long MemoryBytes { get; set; }
    public string ComputeApi { get; set; } = string.Empty;
    public string? ComputeVersion { get; set; }
    public double PricePerSecond { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? SenderId { get; set; }
    public string? SenderKind { get; set; }
    public DateTime QueuedAt { get; set; }
}

/// <summary>An order taken whose size has a host memory floor: the first version's fields, and the host memory its node must give it.</summary>
public class JobQueuedV2 : JobQueuedV1
{
    public long? HostMemoryBytes { get; set; }
}

/// <summary>The market placed the order on a device of a node, possibly another account's (market-pm's place-job).</summary>
public class JobPlacedV1
{
    public string NodeId { get; set; } = string.Empty;
    public string Node { get; set; } = string.Empty;
    public string NodeTenantId { get; set; } = string.Empty;
    public string Device { get; set; } = string.Empty;
    public DateTime PlacedAt { get; set; }
}

/// <summary>The node is asked to stop the job: by its client, or past its deadline.</summary>
public class JobStoppingV1
{
    public string Reason { get; set; } = string.Empty;
    public DateTime AskedAt { get; set; }
}

/// <summary>A fact the node that runs the order told (windlet-node's CloudEvent, verbatim as JSON), once per fact id.</summary>
public class NodeFactReportedV1
{
    public string NodeId { get; set; } = string.Empty;
    public string FactId { get; set; } = string.Empty;
    public string FactType { get; set; } = string.Empty;
    public string Fact { get; set; } = string.Empty;
    public DateTime ReportedAt { get; set; }
}

/// <summary>
/// The order's end, metered (Windlet.Ui#94, decision 16): the whole seconds it ran, those billed (none when its node ended it after its
/// start), what ended it (job, client or node), its receipt's price and the amount billed in whole millionths of its currency.
/// </summary>
public class RunMeteredV1
{
    public long Seconds { get; set; }
    public long BilledSeconds { get; set; }
    public string Cause { get; set; } = string.Empty;
    public decimal PricePerSecond { get; set; }
    public long AmountMillionths { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? NodeId { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime EndedAt { get; set; }
}

/// <summary>The market ended the order as failed: no node in time, or the node that ran it was lost.</summary>
public class JobFailedV1
{
    public string Reason { get; set; } = string.Empty;
    public DateTime EndedAt { get; set; }
}

/// <summary>
/// The order's node failed it before its job started, for the node's reason: the market queued it again as its next attempt,
/// never to be placed on that node again.
/// </summary>
public class JobRequeuedV1
{
    public string NodeId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public int Attempt { get; set; }
    public DateTime RequeuedAt { get; set; }
}

/// <summary>The market ended the order as stopped: before placement, or a stop its node never confirmed.</summary>
public class JobStoppedV1
{
    public string Reason { get; set; } = string.Empty;
    public DateTime EndedAt { get; set; }
}

/// <summary>A node registered by its operator, with its key's hash.</summary>
public class NodeRegisteredV1
{
    public string TenantId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string KeyHash { get; set; } = string.Empty;
    public DateTime RegisteredAt { get; set; }
}

/// <summary>The node's name registered again: a fresh key replaces the one it held.</summary>
public class NodeKeyReplacedV1
{
    public string KeyHash { get; set; } = string.Empty;
    public DateTime ReplacedAt { get; set; }
}

/// <summary>The node's key is revoked: it opens nothing until the name is registered again.</summary>
public class NodeKeyRevokedV1
{
    public DateTime RevokedAt { get; set; }
}

/// <summary>An administrator started onboarding a node on the fleet, or replaced the token of one still onboarding: the token's hash.</summary>
public class NodeOnboardingStartedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;
    public DateTime ExpiresAt { get; set; }
    public DateTime StartedAt { get; set; }
}

/// <summary>The machine claimed its onboarding with the hash of the key it made itself.</summary>
public class NodeOnboardedV1
{
    public string KeyHash { get; set; } = string.Empty;
    public DateTime OnboardedAt { get; set; }
}

/// <summary>An administrator opened the node to the market.</summary>
public class NodeOpenedV1
{
    public DateTime OpenedAt { get; set; }
}

/// <summary>An administrator closed the node to the market: the orders running on it run to their end.</summary>
public class NodeClosedV1
{
    public DateTime ClosedAt { get; set; }
}

/// <summary>The node is open and up with nothing to run, since when (Windlet.Ui#204).</summary>
public class NodeIdledV1
{
    public DateTime Since { get; set; }
    public DateTime IdledAt { get; set; }
}

/// <summary>The node is idle no longer: it was given something to run, or is no longer open and up (Windlet.Ui#204).</summary>
public class NodeIdleEndedV1
{
    public DateTime EndedAt { get; set; }
}

/// <summary>One of the node's settings was set by its account; a null value put it back to the machine's own.</summary>
public class NodeSettingSetV1
{
    public string Name { get; set; } = string.Empty;
    public long? Value { get; set; }
    public DateTime SetAt { get; set; }
}

/// <summary>An administrator retired the node: its key opens nothing, for good.</summary>
public class NodeRetiredV1
{
    public DateTime RetiredAt { get; set; }
}

/// <summary>The node came up (heard while holding a key) or was lost (silent past the market's bound), as the market's process
/// manager decided. Its readings are telemetry, never an event here: an older NodeReadingsReportedV1 in history folds nothing.</summary>
public class NodeStateChangedV1
{
    public string State { get; set; } = string.Empty;
    public DateTime ChangedAt { get; set; }
}

/// <summary>An order taken with its size's disk and the inputs as the renter named them.</summary>
public class JobQueuedV3 : JobQueuedV2
{
    public long DiskBytes { get; set; }
    public List<string>? Inputs { get; set; }
}

/// <summary>An order taken with its image's size from the platform's registry, and its size's disk when it has one.</summary>
public class JobQueuedV4 : JobQueuedV2
{
    public long? DiskBytes { get; set; }
    public long ImageBytes { get; set; }
    public List<string>? Inputs { get; set; }
}

/// <summary>An order taken with a network and the sites the edge read for it (Windlet.Ui#104); it always has a disk. V5 is held for Windlet.Ui#94.</summary>
public class JobQueuedV6 : JobQueuedV2
{
    public long DiskBytes { get; set; }
    public long? ImageBytes { get; set; }
    public List<string>? Inputs { get; set; }
    public string Network { get; set; } = string.Empty;
    public List<string>? Sites { get; set; }
}

/// <summary>An order taken with a port and the address the gateway answers it at, as the edge wrote it (Windlet.Ui#104), with a network when it also asks for one; it always has a disk.</summary>
public class JobQueuedV7 : JobQueuedV2
{
    public long DiskBytes { get; set; }
    public long? ImageBytes { get; set; }
    public List<string>? Inputs { get; set; }
    public string? Network { get; set; }
    public List<string>? Sites { get; set; }
    public int Port { get; set; }
    public string Endpoint { get; set; } = string.Empty;
}

/// <summary>The order's job first answered on its port, as its node told, once (Windlet.Ui#104).</summary>
public class JobListeningV1
{
    public string NodeId { get; set; } = string.Empty;
    public string FactId { get; set; } = string.Empty;
    public int Port { get; set; }
    public DateTime ListeningAt { get; set; }
}

/// <summary>An order taken that asked that what its job moves into /land reaches the account's storage as it runs (Windlet.Ui#108), with a port and a network when it asked for those.</summary>
public class JobQueuedV8 : JobQueuedV2
{
    public long DiskBytes { get; set; }
    public long? ImageBytes { get; set; }
    public List<string>? Inputs { get; set; }
    public string? Network { get; set; }
    public List<string>? Sites { get; set; }
    public int? Port { get; set; }
    public string? Endpoint { get; set; }
    public bool Land { get; set; }
}

/// <summary>
/// An order taken by an offer or a filter (Windlet.Ui#141): what it asked for, the offers it accepts at their prices when it was
/// queued, and every field it has of the earlier versions. It names no size and carries no one price: the receipt's is the highest
/// accepted, the one its account's cap holds until its placement sets one (Windlet.Ui#142).
/// </summary>
public class JobQueuedV9 : JobQueuedV2
{
    public string Asked { get; set; } = string.Empty;
    public List<AcceptedOffer>? Accepted { get; set; }
    public long? DiskBytes { get; set; }
    public long? ImageBytes { get; set; }
    public List<string>? Inputs { get; set; }
    public string? Network { get; set; }
    public List<string>? Sites { get; set; }
    public int? Port { get; set; }
    public string? Endpoint { get; set; }
    public bool Land { get; set; }
}

/// <summary>
/// An order by size taken with the floors a node must meet to be given it (Windlet.Ui#167): the least image it can pull and the least speed its
/// link measured, with every field the eighth version carries when the order has it, its disk among them when it has one.
/// </summary>
public class JobQueuedV10 : JobQueuedV2
{
    public long? DiskBytes { get; set; }
    public long? ImageBytes { get; set; }
    public long? ImageRoomFloorBytes { get; set; }
    public long? DownloadFloorBytesPerSecond { get; set; }
    public List<string>? Inputs { get; set; }
    public string? Network { get; set; }
    public List<string>? Sites { get; set; }
    public int? Port { get; set; }
    public string? Endpoint { get; set; }
    public bool Land { get; set; }
}

/// <summary>An order by an offer or a filter taken with the floors a node must meet to be given it (Windlet.Ui#167), and every field of the ninth version.</summary>
public class JobQueuedV11 : JobQueuedV9
{
    public long? ImageRoomFloorBytes { get; set; }
    public long? DownloadFloorBytesPerSecond { get; set; }
}

/// <summary>One offer an order by an offer or a filter accepts, at its price per second when the order was queued.</summary>
public class AcceptedOffer
{
    public string Offer { get; set; } = string.Empty;
    public double PricePerSecond { get; set; }
    public string? Model { get; set; }
    public List<string>? DeviceNames { get; set; }
}

/// <summary>One file the order's job moved into /land is stored on the account's storage (Windlet.Ui#108).</summary>
public class ResultLandedV1
{
    public string Name { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public DateTime LandedAt { get; set; }
}

/// <summary>A file of /land written by its node to the account's own store (Windlet.Ui#288): the store's URL; its size and SHA-256 are the node's word.</summary>
public class ResultLandedV2 : ResultLandedV1
{
    public string Store { get; set; } = string.Empty;
}

/// <summary>The market placed the order, with the disk the order keeps on the node.</summary>
public class JobPlacedV2 : JobPlacedV1
{
    public long DiskBytes { get; set; }
}

/// <summary>An order by an offer or a filter placed as one of the offers it accepts (Windlet.Ui#142): the offer, its model and the price it is billed at from here.</summary>
public class JobPlacedV3 : JobPlacedV1
{
    public long? DiskBytes { get; set; }
    public string Offer { get; set; } = string.Empty;
    public string? Model { get; set; }
    public double PricePerSecond { get; set; }
}

public class ResolvedInput
{
    public string Key { get; set; } = string.Empty;
    public long Bytes { get; set; }
    /// <summary>On InputsResolvedV2: the account's own store the input is read from (Windlet.Ui#288), null for the platform's storage.</summary>
    public string? Store { get; set; }
}

public class OutputFile
{
    public string Path { get; set; } = string.Empty;
    public long Bytes { get; set; }
    /// <summary>Where its bytes begin in a plain output.tar (Windlet.Ui#247), so a byte range reads it alone; null in an output.tar.gz.</summary>
    public long? Offset { get; set; }
}

/// <summary>The objects the order's inputs expanded to, fixed at ingest.</summary>
public class InputsResolvedV1
{
    public List<ResolvedInput>? Inputs { get; set; }
    public DateTime ResolvedAt { get; set; }
}

/// <summary>The same, each input naming the account's own store it is read from, if any (Windlet.Ui#288).</summary>
public class InputsResolvedV2 : InputsResolvedV1;

/// <summary>The order's output archive is stored: its size and its first files.</summary>
public class OutputsStoredV1
{
    public long Bytes { get; set; }
    public List<OutputFile>? Files { get; set; }
    public int FileCount { get; set; }
    public bool FilesTruncated { get; set; }
    public int Seconds { get; set; }
    public DateTime StoredAt { get; set; }
}

/// <summary>Further files of the stored output, a hundred at a time, from the index the first listing stopped at.</summary>
public class OutputListedV1
{
    public int From { get; set; }
    public List<OutputFile>? Files { get; set; }
    public DateTime ListedAt { get; set; }
}

/// <summary>The order's output archive is stored under its name, output.tar or output.tar.gz, its files with where each begins in an output.tar (Windlet.Ui#247).</summary>
public class OutputsStoredV2 : OutputsStoredV1
{
    public string Archive { get; set; } = string.Empty;
}

/// <summary>The order's output archive written by its node to the account's own store (Windlet.Ui#288): the store's URL and the archive's SHA-256, the node's word.</summary>
public class OutputsStoredV3 : OutputsStoredV2
{
    public string Store { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
}

/// <summary>Further files of an output stored as OutputsStoredV2, with where each begins.</summary>
public class OutputListedV2 : OutputListedV1
{
}

public class OutputFailedV1
{
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
}

public class OutputForgottenV1
{
    public DateTime ForgottenAt { get; set; }
}

/// <summary>The order's own value of how long its output and what it lands are kept (Windlet.Ui#248): Days from the store (0 until deleted) or Until a moment; neither gives it back to the account's.</summary>
public class OutputKeepSetV1
{
    public int? Days { get; set; }
    public DateTime? Until { get; set; }
    public DateTime SetAt { get; set; }
}

/// <summary>The order runs on one node of its account only, the node whose own disk is the account's store (Windlet.Ui#288).</summary>
public class JobHeldToNodeV1
{
    public string Node { get; set; } = string.Empty;
    public string Store { get; set; } = string.Empty;
    public DateTime HeldAt { get; set; }
}

/// <summary>What the order is for, in its sender's words, from run-job's Name (Windlet.Ui#281).</summary>
public class OrderNamedV1
{
    public string Name { get; set; } = string.Empty;
    public DateTime NamedAt { get; set; }
}

/// <summary>The name a person gave one file of the order's stored output (Windlet.Ui#252); a null Name gives the file back its made name.</summary>
public class OutputFileNamedV1
{
    public string Path { get; set; } = string.Empty;
    public string? Name { get; set; }
    public DateTime NamedAt { get; set; }
}

/// <summary>Results a person or their agent set on an ended order (Windlet.Ui#271), a results.md of Bytes stored beside its output; Bytes 0 clears them.</summary>
public class OrderResultsSetV1
{
    public long Bytes { get; set; }
    public DateTime SetAt { get; set; }
}

/// <summary>The platform deleted the stored output once it was kept as long as it was to be (Windlet.Ui#248): forgotten, with the reason.</summary>
public class OutputExpiredV1
{
    public string Reason { get; set; } = string.Empty;
    public DateTime ExpiredAt { get; set; }
}
