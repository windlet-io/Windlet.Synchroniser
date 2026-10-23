// Synion.Capturer's events: aggregate Capturing (stream key = the capture uuid; the asset is asset://capture/{uuid}),
// aggregate Rehearsing (stream SynionCapturer-Rehearsing-{id}; the asset is asset://rehearsal/{id}, 2026-10-04)
// and aggregate SessionHolding (stream key = the session id).
namespace Contracts.Events.Capturing;

public class WalkthroughStep
{
    public int Index { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string? Url { get; set; }
    public string? Text { get; set; }
    public string? Label { get; set; }
    public double Seconds { get; set; }
    public int Pixels { get; set; }
    /// <summary>upload (2026-09-16): the library file (asset://file/{uuid}) the step hands to the site's chooser.</summary>
    public string? FileAssetId { get; set; }
}

public class StepBox
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

public class StepMark
{
    public int Index { get; set; }
    public string Kind { get; set; } = string.Empty;
    public int AtMs { get; set; }
    public StepBox? Box { get; set; }
    public string? PageTitle { get; set; }
    public string? PageUrl { get; set; }
    public List<string>? Headings { get; set; }
    /// <summary>The texts of the page's visible links and buttons after the step (2026-10-04); null on a mark from before.</summary>
    public List<string>? Clickable { get; set; }
    public string? FrameAssetId { get; set; }
    public long FrameBytes { get; set; }
}

public class WalkthroughRequestedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string AssetId { get; set; } = string.Empty;
    public string StartUrl { get; set; } = string.Empty;
    public string Viewport { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public List<WalkthroughStep> Steps { get; set; } = [];
    public string StorageKey { get; set; } = string.Empty;
    public DateTime RequestedAt { get; set; }
    public string? SessionId { get; set; }
}

public class WalkthroughRecordedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public int DurationMs { get; set; }
    public List<StepMark> Marks { get; set; } = [];
    public DateTime RecordedAt { get; set; }
}

/// <summary>
/// A walkthrough accepted FOR A PRODUCTION (2026-10-22, Sudio.Docs#140): WalkthroughRequestedV1 and ProductionId, the production the
/// recording was asked for (null when it was asked for the project's library alone). The capture stays the project's.
/// </summary>
public class WalkthroughRequestedV2
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string? ProductionId { get; set; }
    public string AssetId { get; set; } = string.Empty;
    public string StartUrl { get; set; } = string.Empty;
    public string Viewport { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public List<WalkthroughStep> Steps { get; set; } = [];
    public string StorageKey { get; set; } = string.Empty;
    public DateTime RequestedAt { get; set; }
    public string? SessionId { get; set; }
}

/// <summary>A recording finished (2026-10-22, Sudio.Docs#140): WalkthroughRecordedV1 and the project and production it was asked for.</summary>
public class WalkthroughRecordedV2
{
    public string AssetId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string? ProductionId { get; set; }
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public int DurationMs { get; set; }
    public List<StepMark> Marks { get; set; } = [];
    public DateTime RecordedAt { get; set; }
}

public class WalkthroughFailedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public int? FailedStep { get; set; }
    public DateTime FailedAt { get; set; }
    /// <summary>What the recorder saw before it gave up (2026-09-16): the steps that ran, with their frames.</summary>
    public List<StepMark> Marks { get; set; } = [];
}

/// <summary>
/// A rehearsal (2026-10-04): the recorder walks a recording's own steps with NO video and keeps what a recording keeps per
/// step. The same <see cref="WalkthroughStep"/> and <see cref="StepMark"/>; no storage key, no content type, no bytes: it has no file.
/// </summary>
public class WalkthroughRehearsalRequestedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string AssetId { get; set; } = string.Empty;
    public string StartUrl { get; set; } = string.Empty;
    public string Viewport { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public List<WalkthroughStep> Steps { get; set; } = [];
    public DateTime RequestedAt { get; set; }
    public string? SessionId { get; set; }
}

/// <summary>
/// A rehearsal for a production's board (2026-10-22, Sudio.Docs#51): WalkthroughRehearsalRequestedV1, the production and the board drawn
/// from the walk once it is rehearsed.
/// </summary>
public class WalkthroughRehearsalRequestedV2
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string ProductionId { get; set; } = string.Empty;
    public RehearsalBoard Board { get; set; } = new();
    public string AssetId { get; set; } = string.Empty;
    public string StartUrl { get; set; } = string.Empty;
    public string Viewport { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public List<WalkthroughStep> Steps { get; set; } = [];
    public DateTime RequestedAt { get; set; }
    public string? SessionId { get; set; }
}

public class RehearsalBoard
{
    public string Title { get; set; } = string.Empty;
    public RehearsalBoardStyle? Style { get; set; }
    public string? Cast { get; set; }
    public string? Request { get; set; }
    public List<RehearsalBoardPanel> Panels { get; set; } = [];
}

public class RehearsalBoardStyle
{
    public string? Preset { get; set; }
    public string? Directions { get; set; }
    public List<string>? SampleAssetIds { get; set; }
}

/// <summary>One panel: the step it shows (1 = the first) and the words it says.</summary>
public class RehearsalBoardPanel
{
    public int Step { get; set; }
    public string? Words { get; set; }
    public string? Camera { get; set; }
}

public class WalkthroughRehearsedV1
{
    public string AssetId { get; set; } = string.Empty;
    public int DurationMs { get; set; }
    public List<StepMark> Marks { get; set; } = [];
    public DateTime RehearsedAt { get; set; }
}

/// <summary>The walk stopped at a step: the marks so far, the failed step and the recorder's reason, as a failed recording keeps them.</summary>
public class WalkthroughRehearsalFailedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public int? FailedStep { get; set; }
    public List<StepMark> Marks { get; set; } = [];
    public DateTime FailedAt { get; set; }
}

public class SessionRequestedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string? ProjectId { get; set; }
    public string Origin { get; set; } = string.Empty;
    public DateTime RequestedAt { get; set; }
    public DateTime RoomExpiresAt { get; set; }
    /// <summary>The human's room link (added 2026-09-08 so the projection can serve it; older events carry none).</summary>
    public string? RoomUrl { get; set; }
}

public class SessionHandedOverV1
{
    public string StorageKey { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public DateTime HandedOverAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

public class SessionDroppedV1
{
    public DateTime DroppedAt { get; set; }
}

/// <summary>A walk found the site had signed the session out (Sudio.Docs#123): nothing can use it again. PageUrl = where the site sent the walk (no query).</summary>
public class SessionSignedOutV1
{
    public DateTime SignedOutAt { get; set; }
    public string? PageUrl { get; set; }
}
