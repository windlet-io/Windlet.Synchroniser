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

/// <summary>The market's clock placed the order on a device of a node, possibly another account's.</summary>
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

/// <summary>A fact the node that runs the order told (best-peer's CloudEvent, verbatim as JSON), once per fact id.</summary>
public class NodeFactReportedV1
{
    public string NodeId { get; set; } = string.Empty;
    public string FactId { get; set; } = string.Empty;
    public string FactType { get; set; } = string.Empty;
    public string Fact { get; set; } = string.Empty;
    public DateTime ReportedAt { get; set; }
}

/// <summary>The market ended the order as failed: no node in time, or the node that ran it was lost.</summary>
public class JobFailedV1
{
    public string Reason { get; set; } = string.Empty;
    public DateTime EndedAt { get; set; }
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

/// <summary>What the node reported of its devices, recorded on a change of what placement reads or once a bound.</summary>
public class NodeReadingsReportedV1
{
    public string? Driver { get; set; }
    /// <summary>best-peer's get-hardware-state devices, a JSON array.</summary>
    public string Devices { get; set; } = "[]";
    public DateTime ObservedAt { get; set; }
}

/// <summary>The node came up (its first readings) or was lost (silent past the market's bound).</summary>
public class NodeStateChangedV1
{
    public string State { get; set; } = string.Empty;
    public DateTime ChangedAt { get; set; }
}
