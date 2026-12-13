namespace Windlet.Synchroniser.Contracts.Events.Memorising;

// POCO copies of Windlet.Memorising's events (crates/memorising/src/domain/events.rs), as evento-kurrent writes them: PascalCase
// data, the stream's $correlationId (the issue's key), the command's $applies and the workspace's tenant-id in the metadata, and who
// sent it as sender-id, sender-kind and sender-key-label. Stream WindletMemorising-Memorising-{key}, one per workspace and issue
// (Windlet.Ui#277). No event carries a time: $applies is when.

/// <summary>A memory of an issue, immutable once recorded; Supersedes names the live memory of the same issue it corrects.</summary>
public class MemoryRememberedV1
{
    public string MemoryId { get; set; } = string.Empty;
    public string Project { get; set; } = string.Empty;
    public string Issue { get; set; } = string.Empty;
    public List<string> Change { get; set; } = [];
    public string Kind { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = [];
    public string? Supersedes { get; set; }
}

/// <summary>A memory retired: never live again, and its MemoryId never used again.</summary>
public class MemoryForgottenV1
{
    public string MemoryId { get; set; } = string.Empty;
    public string Issue { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string? Supersedes { get; set; }
    public string? SupersededBy { get; set; }
}

/// <summary>A remember the issue's memories could not take, told back to its sender: Subject is the MemoryId it named, Attempt a hash of what was sent.</summary>
public class MemoryRefusedV1
{
    public string Subject { get; set; } = string.Empty;
    public string Issue { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public string Field { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string Attempt { get; set; } = string.Empty;
}
