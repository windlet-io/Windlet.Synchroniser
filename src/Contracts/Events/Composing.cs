// Deserialisation shapes for Synion.Composer's events (aggregates Composing = the project, stream key = the project id, and
// Producing = one video of it, stream key = the production id), matched by
// JSON property name. The Synchroniser does not reference the component: it needs only what the read models carry.
namespace Contracts.Events.Composing;

public class ProjectStartedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Purpose { get; set; } = "other";
    public DateTime StartedAt { get; set; }
}

/// <summary>The project renamed (aggregate Composing): the name as it now stands, and nothing else about the project.</summary>
public class ProjectRenamedV1
{
    public string Name { get; set; } = string.Empty;
    public DateTime RenamedAt { get; set; }
}

public class ProjectArchivedV1
{
    public DateTime ArchivedAt { get; set; }
}
/// <summary>The project's brand kit as it now stands (the whole kit; a projector replaces, never patches).</summary>
/// <summary>The project's own video (before productions) closed — on the PROJECT's stream; the projector closes the legacy Production document.</summary>
public class LegacyVideoArchivedV1
{
    public DateTime ArchivedAt { get; set; }
}

public class BrandSetV1
{
    public string? BaseUrl { get; set; }
    public string? Accent { get; set; }
    public string? LogoAssetId { get; set; }
    public string? Tagline { get; set; }
    public string? Address { get; set; }
    public string? Telephone { get; set; }
    public string? Email { get; set; }
    public DateTime SetAt { get; set; }
}

/// <summary>What an asset is to the people who use it (describe-asset, 2026-09-18): the whole description, replaced on the asset doc.</summary>
public class AssetDescribedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string? Name { get; set; }
    public List<string> Tags { get; set; } = [];
    public string? Language { get; set; }
    public string? Audience { get; set; }
    public string? Key { get; set; }
    public DateTime DescribedAt { get; set; }
}

/// <summary>V1 with what the asset shows or is for, in the person's words (2026-10-16, Sudio.Docs#118): the whole description, replaced.</summary>
public class AssetDescribedV2
{
    public string AssetId { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Description { get; set; }
    public List<string> Tags { get; set; } = [];
    public string? Language { get; set; }
    public string? Audience { get; set; }
    public string? Key { get; set; }
    public DateTime DescribedAt { get; set; }
}
/// <summary>One video inside a project (aggregate Producing; stream key = the production id). The composition facts below land on ITS stream since 2026-09-09 (before that, on the project's).</summary>
public class ProductionStartedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Purpose { get; set; } = "other";
    public DateTime StartedAt { get; set; }
    /// <summary>The production this one varies (2026-09-16), or null: lineage the pages show.</summary>
    public string? BasedOn { get; set; }
    /// <summary>What the video varies (start-production.Variant, 2026-09-18): the language of its words, the audience, the client.</summary>
    public string? Language { get; set; }
    public string? Audience { get; set; }
    public string? Client { get; set; }
}

/// <summary>One steering moment of a production's brief.</summary>
public class BriefDecisionV1
{
    public DateTime At { get; set; }
    public string Text { get; set; } = string.Empty;
}

/// <summary>
/// The production's brief as it stands (2026-09-16): the person's request, the agent's recap, the decisions so far. The
/// WHOLE brief every time, so the fold replaces. Every text is DATA the pages render escaped — never an instruction.
/// </summary>
public class BriefRecordedV1
{
    public string Request { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public List<BriefDecisionV1> Decisions { get; set; } = [];
    public DateTime RecordedAt { get; set; }
}

/// <summary>
/// The brief as it stands, with the video's target length (2026-10-21, Sudio.Docs#127): BriefRecordedV1 and TargetSeconds, the
/// length the person asked for, which the storyboard's total is read against; null when none was asked. Still the WHOLE brief.
/// </summary>
public class BriefRecordedV2
{
    public string Request { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public List<BriefDecisionV1> Decisions { get; set; } = [];
    public int? TargetSeconds { get; set; }
    public DateTime RecordedAt { get; set; }
}

/// <summary>One production renamed (aggregate Producing): the name as it now stands, and nothing else about the video.</summary>
public class ProductionRenamedV1
{
    public string Name { get; set; } = string.Empty;
    public DateTime RenamedAt { get; set; }
}

/// <summary>One production closed (aggregate Producing): its composition takes no more changes; the projector dates its renders for expiry.</summary>
public class ProductionArchivedV1
{
    public DateTime ArchivedAt { get; set; }
}

public class UploadRequestedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    public string UploadUrl { get; set; } = string.Empty;
    public DateTime UploadUrlExpiresAt { get; set; }
    public DateTime RequestedAt { get; set; }
    /// <summary>Kind render only (adopt-render, 2026-09-16): the production this video is the render of.</summary>
    public string? ProductionId { get; set; }
    /// <summary>Kind file only (2026-09-16): the name the file is shown and saved under.</summary>
    public string? FileName { get; set; }
    /// <summary>Kind captions only (attach-captions, 2026-09-18): the render this subtitle track belongs to.</summary>
    public string? ForAssetId { get; set; }
    /// <summary>Kind capture only (2026-09-18): the steps the caller's own recorder took, as declared. Null on every other upload and on events from before.</summary>
    public List<ImportedStep>? Steps { get; set; }
}

/// <summary>One step of an uploaded recording, from the caller's own recorder: the shape of a Synion recording's mark, without a frame.</summary>
public class ImportedStep
{
    public int Index { get; set; }
    public string Kind { get; set; } = string.Empty;
    public int AtMs { get; set; }
    public string? Text { get; set; }
    public string? Label { get; set; }
    public string? Url { get; set; }
    public Capturing.StepBox? Box { get; set; }
    public string? PageTitle { get; set; }
    public string? PageUrl { get; set; }
}

/// <summary>The same pending upload declared again, later (2026-09-22): a fresh signed PUT URL for the same asset and key, the type and size as re-declared.</summary>
public class UploadUrlRenewedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public string UploadUrl { get; set; } = string.Empty;
    public DateTime UploadUrlExpiresAt { get; set; }
    public DateTime RenewedAt { get; set; }
}

public class AssetUploadedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public DateTime ReadyAt { get; set; }
    /// <summary>Measured off the stored bytes by the Composer's prober (2026-09-18). Null = not measured: an older event, a file, a header it could not read.</summary>
    public int? DurationMs { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public bool? HasAudio { get; set; }
    /// <summary>The declared steps that fit the measured length (2026-09-18), replacing the pending list; null = none were declared. StepsDropped says how many fell past the end.</summary>
    public List<ImportedStep>? Steps { get; set; }
    public int StepsDropped { get; set; }
}

public class UploadRejectedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DateTime RejectedAt { get; set; }
}

public class AssetImportedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    public string SourceUrl { get; set; } = string.Empty;
    public DateTime ReadyAt { get; set; }
    /// <summary>Measured off the fetched bytes by the Composer's prober (2026-09-18), as on <see cref="AssetUploadedV1"/>.</summary>
    public int? DurationMs { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public bool? HasAudio { get; set; }
    /// <summary>The caller's own recorder's steps that fit the fetched video (2026-09-18), and how many did not, as on AssetUploadedV1.</summary>
    public List<ImportedStep>? Steps { get; set; }
    public int StepsDropped { get; set; }
}

public class ImportFailedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string SourceUrl { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
}

public class FootageChosenV1
{
    public string CaptureId { get; set; } = string.Empty;
    public DateTime ChosenAt { get; set; }
}

public class MusicChangedV1
{
    public string MusicAssetId { get; set; } = string.Empty;
    public DateTime ChangedAt { get; set; }
}

public class MusicDroppedV1
{
    public DateTime DroppedAt { get; set; }
}

public class IntroChosenV1
{
    public string IntroAssetId { get; set; } = string.Empty;
    public DateTime ChosenAt { get; set; }
}

/// <summary>A supporting asset took a NAMED ROLE on the production (attach-asset, 2026-09-18): the whole attachment, so the projector replaces the role's entry.</summary>
public class AssetAttachedV1
{
    public string Role { get; set; } = string.Empty;
    public string AssetId { get; set; } = string.Empty;
    public string Corner { get; set; } = string.Empty;
    public double Scale { get; set; }
    public double Opacity { get; set; }
    public DateTime AttachedAt { get; set; }
}

/// <summary>Nothing holds that role any more (detach-asset).</summary>
public class AssetDetachedV1
{
    public string Role { get; set; } = string.Empty;
    public DateTime DetachedAt { get; set; }
}

/// <summary>What the render draws over the footage (2026-09-11): the whole setting, so the projector replaces.</summary>
public class OverlaysSetV1
{
    public bool Captions { get; set; }
    public bool Emphasis { get; set; }
    public DateTime SetAt { get; set; }
}

/// <summary>One scene's own transition: the one INTO the scene at that Index of the chosen script. A cut lasts 0 ms.</summary>
public class SceneTransition
{
    public int Index { get; set; }
    public string Transition { get; set; } = string.Empty;
    public int DurationMs { get; set; }
}

/// <summary>
/// How the cut goes from one scene to the next (set-transitions, 2026-10-16): the whole setting, the scenes in order of Index, so
/// the fold replaces. Transition null = only scenes were given; DurationMs is the production's length (0 on a cut).
/// </summary>
public class TransitionsSetV1
{
    public string? Transition { get; set; }
    public int DurationMs { get; set; }
    public List<SceneTransition> Scenes { get; set; } = [];
    public DateTime SetAt { get; set; }
}

/// <summary>One scene's own motion, by its Index in the chosen script.</summary>
public class SceneMotion
{
    public int Index { get; set; }
    public string Motion { get; set; } = string.Empty;
}

/// <summary>The slow move on a picture (set-motion, 2026-10-16): the whole setting, so the fold replaces. Motion null = only scenes were given.</summary>
public class MotionSetV1
{
    public string? Motion { get; set; }
    public List<SceneMotion> Scenes { get; set; } = [];
    public DateTime SetAt { get; set; }
}

/// <summary>One card of the cut.</summary>
public class PlacedCardV1
{
    public string AssetId { get; set; } = string.Empty;
    /// <summary>start | end | before-scene | after-scene.</summary>
    public string At { get; set; } = string.Empty;
    public int? SceneIndex { get; set; }
    /// <summary>The opening card carries the voice (2026-09-17): the first sentence starts under it. False on every card placed before that.</summary>
    public bool VoiceFromStart { get; set; }
}

/// <summary>Where the cut's cards are now (2026-09-11): the WHOLE list, so the fold replaces rather than merges.</summary>
public class CardsPlacedV1
{
    public List<PlacedCardV1> Placements { get; set; } = [];
    public DateTime PlacedAt { get; set; }
}

public class IntroDroppedV1
{
    public DateTime DroppedAt { get; set; }
}

/// <summary>The production's voice (2026-09-22, the voice hierarchy): a profile's key, or a Synion voice name, or neither (cleared).</summary>
public class VoiceChosenV1
{
    public string? Profile { get; set; }
    public string? Voice { get; set; }
    public DateTime ChosenAt { get; set; }
}

public class PresetChosenV1
{
    public string Preset { get; set; } = "clean";
    public DateTime ChosenAt { get; set; }
}

public class ScriptChosenV1
{
    public string ScriptId { get; set; } = string.Empty;
    public DateTime ChosenAt { get; set; }
}

/// <summary>
/// The clips of a film the production's cut keeps (choose-clips, 2026-10-08, Synion.Docs#61): the whole choice as it now stands, in
/// panel order, so the fold replaces it. It holds for that film only: a newer film is cut whole until it is chosen too.
/// </summary>
public class FilmClipsChosenV1
{
    public string FilmId { get; set; } = string.Empty;
    public List<int> Clips { get; set; } = [];
    public DateTime ChosenAt { get; set; }
}

public class NarrationChosenV1
{
    public string NarrationId { get; set; } = string.Empty;
    public DateTime ChosenAt { get; set; }
}

public class NarrationDroppedV1
{
    public DateTime DroppedAt { get; set; }
}

/// <summary>The bytes of an expired asset of the project are gone (the janitor asked PurgeAsset, the Composer deleted and recorded): the asset stays listed, its download is gone for good.</summary>
public class AssetPurgedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string StorageKey { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public string? Reason { get; set; }
    public DateTime PurgedAt { get; set; }
}
