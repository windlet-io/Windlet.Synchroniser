// Synion.Generator's events: aggregate Storyboarding (stream SynionGenerator-Storyboarding-{id}, stream key = the storyboard id =
// the CorrelationId the agent minted for design-storyboard), 2026-10-04. One storyboard is ONE asset document,
// asset://storyboard/{id}, its panels in StoryboardJson. Only what the projection reads is here.
namespace Contracts.Events.Storyboarding;

/// <summary>
/// The board is planned and every panel's job is at the provider: Synion's supervisor drives it from here by checking the jobs.
/// Every panel starts pending; a panel whose submit failed is followed, in the same commit, by its StoryboardPanelFailedV1.
/// </summary>
public class StoryboardDesignToBeSupervisedStartedV1
{
    public string ProjectId { get; set; } = string.Empty;
    public string ProductionId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public StyleFacts Style { get; set; } = new();
    public List<PlannedPanel> Panels { get; set; } = [];
    public DateTime StartedAt { get; set; }
    /// <summary>True only when the person asked for a board of an idea with nothing to look at: then no panel names a frame. An event from before it reads false.</summary>
    public bool Imagined { get; set; }
}

/// <summary>How the board is drawn: exactly one of a preset, the person's directions, or their sample images (counted here; the images are the person's assets).</summary>
public class StyleFacts
{
    public string? Preset { get; set; }
    public string? Directions { get; set; }
    public int Samples { get; set; }
}

/// <summary>
/// One panel as planned, 0-based by its position: what it shows, the words Synion prints under it (never drawn), and where its
/// picture will be stored. Drawn from a frame, it names the still (FrameAssetId) and, when that still is a step's of a rehearsal or
/// a recording, the page it was taken on; each is null on an imagined board and on an event from before them.
/// </summary>
public class PlannedPanel
{
    public int Index { get; set; }
    public string Shows { get; set; } = string.Empty;
    public string? Words { get; set; }
    public string? Camera { get; set; }
    public string? Timing { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    public string? FrameAssetId { get; set; }
    public string? PageUrl { get; set; }
    public string? PageTitle { get; set; }
}

/// <summary>One panel's picture is in storage under its key.</summary>
public class StoryboardPanelDrawnV1
{
    public int Index { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public DateTime DrawnAt { get; set; }
    public string? Provider { get; set; }
    /// <summary>With the ACCOUNT's own key: only then is the outcome the credential's state on the account document.</summary>
    public bool OwnKey { get; set; }
}

/// <summary>One panel will not be drawn. Reason is `CODE: detail`; a key-level code fails every still-pending panel at once.</summary>
public class StoryboardPanelFailedV1
{
    public int Index { get; set; }
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
    public string? Provider { get; set; }
    public bool OwnKey { get; set; }
}

/// <summary>No panel is pending and at least one was drawn.</summary>
public class StoryboardDesignCompletedV1
{
    public DateTime CompletedAt { get; set; }
}

/// <summary>No panel is pending and none was drawn (NO_PANEL_DRAWN: the first panel's reason), or the design could not start at all.</summary>
public class StoryboardDesignFailedV1
{
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
}

/// <summary>
/// The cast is drawn ONCE as a sheet before the panels (2026-10-05, #52): its job is at the provider and every panel drawn from its
/// words waits for it. What the Generator needs to submit them later (the samples, the frames) rides on this event too and is not read here.
/// </summary>
public class StoryboardCastSheetToBeDrawnV1
{
    public string StorageKey { get; set; } = string.Empty;
    public string Cast { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; }
}

/// <summary>The cast sheet's picture is in storage under its key: the panels follow it from here.</summary>
public class StoryboardCastSheetDrawnV1
{
    public string StorageKey { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public DateTime DrawnAt { get; set; }
    public string? Provider { get; set; }
    public bool OwnKey { get; set; }
}

/// <summary>The cast sheet will not be had (Reason is `CODE: detail`): the panels are drawn from the cast's words — unless the code is the key's, when they fail with it.</summary>
public class StoryboardCastSheetFailedV1
{
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
    public string? Provider { get; set; }
    public bool OwnKey { get; set; }
}

/// <summary>
/// The panels that waited for the cast sheet went to the provider with it (2026-10-05, #52): their job handles are not read here; the
/// moment is a step of the design's handling (2026-10-08, Synion.Docs#83).
/// </summary>
public class StoryboardPanelsSubmittedV1
{
    public DateTime SubmittedAt { get; set; }
}

/// <summary>The studio's own job waits for a free GPU at the platform (2026-10-08, Synion.Docs#83): told once.</summary>
public class StoryboardWaitingForGpuV1
{
    public DateTime At { get; set; }
}

/// <summary>A GPU took the studio's job and is setting the studio up (2026-10-08, Synion.Docs#83): told once.</summary>
public class StoryboardStudioSettingUpV1
{
    public DateTime At { get; set; }
}

/// <summary>
/// A check READ the design still going after a quiet while (2026-10-08, Synion.Docs#83): still waiting for a GPU, the studio still setting
/// up, or still drawing. Told at most every 30 s, while nothing else is: the board's handling says when it was last checked.
/// </summary>
public class StoryboardStillWaitingForGpuV1
{
    public DateTime At { get; set; }
}

/// <inheritdoc cref="StoryboardStillWaitingForGpuV1"/>
public class StoryboardStudioStillSettingUpV1
{
    public DateTime At { get; set; }
}

/// <inheritdoc cref="StoryboardStillWaitingForGpuV1"/>
public class StoryboardStillDrawingV1
{
    public DateTime At { get; set; }
}

/// <summary>
/// The board is a film's keyframes made from a ready pencil board of the same production (2026-10-08, Synion.Docs#59): raised beside the V1
/// start, in the same commit. Its panels are the pencil board's, redrawn as photographs with the same composition.
/// </summary>
public class StoryboardKeyframesDerivedV1
{
    public string FromStoryboardId { get; set; } = string.Empty;
    public DateTime DerivedAt { get; set; }
}

/// <summary>
/// The board is a change of panels of an earlier one (2026-10-09, the owner): raised beside the start by write-panels, draw-panels, move-panel,
/// remove-panel or add-panel (Kind). Draws = how many panels it draws: none for words, a move or a removal, whose pictures are all copied.
/// What the person changed panel by panel is on the event as well; the read model keeps the kind, the board changed and the draws.
/// </summary>
public class StoryboardPanelsChangedV1
{
    public string Kind { get; set; } = string.Empty;
    public string FromStoryboardId { get; set; } = string.Empty;
    public int Draws { get; set; }
    public DateTime ChangedAt { get; set; }
}

/// <summary>The person brought the cast sheet (a photo, an earlier board's sheet): AssetId names the image asset it is; the panels follow it from the start.</summary>
public class StoryboardCastSheetGivenV1
{
    public string StorageKey { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public string? AssetId { get; set; }
    public string? Cast { get; set; }
    public DateTime GivenAt { get; set; }
}

/// <summary>
/// The person asked for the board in the realistic preset (2026-10-18, Synion.Docs#59): it is drawn in pencil, and once it is ready
/// its keyframes are made from it. Raised beside the start; the keyframes' own board says when they are made.
/// </summary>
public class StoryboardKeyframesWantedV1
{
    public DateTime At { get; set; }
}

/// <summary>
/// The person wants the film of this imagined board (2026-10-22, Sudio.Docs#92): its keyframes, the film and its cut, carried on by the
/// film lane. Raised beside the start of a design asked with Film, or on a ready board by make-film; once per board.
/// </summary>
public class StoryboardFilmWantedV1
{
    public DateTime At { get; set; }
}

/// <summary>What each panel is to the viewer (2026-10-22, Sudio.Docs#128): explain or act, and its module, beside the start for the panels that say them.</summary>
public class StoryboardModulesV1
{
    public List<PanelModuleFacts> Panels { get; set; } = [];
    public DateTime At { get; set; }
}

public class PanelModuleFacts
{
    public int Index { get; set; }
    public string? Role { get; set; }
    public string? Module { get; set; }
}

/// <summary>What holds from one panel to the next (2026-10-09): each panel that says it, by its index on the board.</summary>
public class StoryboardContinuityV1
{
    public List<PanelContinuity> Panels { get; set; } = [];
    public DateTime At { get; set; }
}

public class PanelContinuity
{
    public int Index { get; set; }
    public string Continuity { get; set; } = string.Empty;
}

/// <summary>
/// The person steered the board (2026-10-09): the production, the command and their words. Not folded: storyboard-pm notes it on the
/// production's brief with note-decision, and the brief's decision is the Composer's event.
/// </summary>
public class StoryboardSteeredV1
{
    public string ProductionId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Request { get; set; } = string.Empty;
    public DateTime SteeredAt { get; set; }
}

/// <summary>Panels of a finished board approved by the person, or approvals taken back (2026-10-21, Sudio.Docs#127): by index; who, from the metadata's sender.</summary>
public class StoryboardPanelsApprovedV1
{
    public List<int> Indexes { get; set; } = [];
    public bool Approved { get; set; }
    public DateTime At { get; set; }
}

/// <summary>The finished board approved as a whole, or the approval taken back (2026-10-21, Sudio.Docs#127).</summary>
public class StoryboardApprovedV1
{
    public bool Approved { get; set; }
    public DateTime At { get; set; }
}

/// <summary>A comment on one panel (2026-10-21, Sudio.Docs#127): DATA in the person's words, by index.</summary>
public class StoryboardPanelCommentedV1
{
    public int Index { get; set; }
    public string Text { get; set; } = string.Empty;
    public DateTime At { get; set; }
}

/// <summary>The panels a new version left as they were (2026-10-21, Sudio.Docs#127): they carry the earlier board's approvals and open comments.</summary>
public class StoryboardPanelsCarriedV1
{
    public string FromStoryboardId { get; set; } = string.Empty;
    public List<CarriedPanelV1> Panels { get; set; } = [];
    public DateTime At { get; set; }
}

public class CarriedPanelV1
{
    public int Index { get; set; }
    public int FromIndex { get; set; }
}

// ── A change of panels on the board's own stream (2026-10-23, Sudio.Docs#144) ──
// A panel is named by its PLACE on the board (Index): where it stood at the start, or the next place never used for a panel added. A
// place is never used again, so the drawing events name a redrawn or added panel as they name any. The read model's panels keep their
// place (Slot) beside their position on the page (Index).

/// <summary>A panel's words after a change: its place, and each part sent (null = unchanged; an empty string clears it).</summary>
public class PanelWordsV1
{
    public int Index { get; set; }
    public string? Shows { get; set; }
    public string? Words { get; set; }
    public string? Camera { get; set; }
    public string? Timing { get; set; }
    public string? Continuity { get; set; }
    public string? Role { get; set; }
    public string? Module { get; set; }
}

/// <summary>write-panels: the words of panels changed; every picture stays.</summary>
public class StoryboardPanelsWrittenV1
{
    public List<PanelWordsV1> Panels { get; set; } = [];
    public DateTime At { get; set; }
}

/// <summary>A panel drawn again: its place, its revision, the key its picture lands under, and its words as drawn.</summary>
public class RedrawnPanelV1
{
    public int Index { get; set; }
    public int Revision { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    public string Shows { get; set; } = string.Empty;
    public string? Words { get; set; }
    public string? Camera { get; set; }
    public string? Timing { get; set; }
    public string? Continuity { get; set; }
    public string? Role { get; set; }
    public string? Module { get; set; }
}

/// <summary>draw-panels: panels drawn again, each pending under its own new key; the round ends with StoryboardDesignCompletedV1.</summary>
public class StoryboardPanelsRedrawnV1
{
    public string Provider { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public List<RedrawnPanelV1> Panels { get; set; } = [];
    public DateTime At { get; set; }
}

/// <summary>move-panel: the panels moved (by place, in their order), the first taking position To (0-based) among the panels left.</summary>
public class StoryboardPanelsMovedV1
{
    public List<int> Indexes { get; set; } = [];
    public int To { get; set; }
    public DateTime At { get; set; }
}

/// <summary>remove-panel: panels taken off the board, by place.</summary>
public class StoryboardPanelsRemovedV1
{
    public List<int> Indexes { get; set; } = [];
    public DateTime At { get; set; }
}

/// <summary>add-panel: a new panel at Position (0-based), at the next place never used (Index), pending under its key.</summary>
public class StoryboardPanelAddedV1
{
    public string Provider { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public int Index { get; set; }
    public int Position { get; set; }
    public string Shows { get; set; } = string.Empty;
    public string? Words { get; set; }
    public string? Camera { get; set; }
    public string? Timing { get; set; }
    public string? Continuity { get; set; }
    public string? Role { get; set; }
    public string? Module { get; set; }
    public string? FrameAssetId { get; set; }
    public string? PageUrl { get; set; }
    public string? PageTitle { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    public DateTime At { get; set; }
}
