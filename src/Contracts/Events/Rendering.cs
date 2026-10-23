// Synion.Renderer's events: aggregate Rendering (stream key = the render id; the asset is asset://render/{id}).
namespace Contracts.Events.Rendering;

public class ScenePlan
{
    public int Index { get; set; }
    public int InMs { get; set; }
    public int OutMs { get; set; }
    public string? NarrationAssetId { get; set; }
    public int? NarrationDurationMs { get; set; }
}

public class RenderRequestedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string AssetId { get; set; } = string.Empty;
    public string FootageAssetId { get; set; } = string.Empty;
    public string? MusicAssetId { get; set; }
    public string Preset { get; set; } = "clean";
    public string StorageKey { get; set; } = string.Empty;
    public DateTime RequestedAt { get; set; }
    public string? ScriptId { get; set; }
    public string? NarrationId { get; set; }
    public List<ScenePlan>? Scenes { get; set; }
    /// <summary>The production the render is of (null on renders made before productions existed).</summary>
    public string? ProductionId { get; set; }
}

/// <summary>
/// The cut as requested, and the production's revision the edge read when it copied the composition (2026-09-25): what the
/// render is a cut OF. Raised instead of V1 from then on; V1 keeps folding for every render requested before.
/// </summary>
public class RenderRequestedV2 : RenderRequestedV1
{
    public int? Revision { get; set; }
}

/// <summary>
/// The cut as requested, and the KIND of each step a scene marks (2026-10-15, Sudio.Docs#17): a typed step ticks twice in the
/// sound, a click once. The kinds are the Renderer's to play; the read model folds V3 as it folds V2. Raised instead of V2 from then on.
/// </summary>
public class RenderRequestedV3 : RenderRequestedV2
{
}

/// <summary>
/// The cut as requested, and each scene's LOOK beside the scenes (2026-10-16, Sudio.Docs#120): whether it is a picture, the
/// transition it arrives on, how a picture moves. The looks are the Renderer's to draw; the read model folds V4 as it folds V3.
/// Raised instead of V3 from then on.
/// </summary>
public class RenderRequestedV4 : RenderRequestedV3
{
}

/// <summary>
/// A production's FILM asked to be cut (cut-film, 2026-10-08, Synion.Docs#61): a render request whose footage is the film
/// (asset://film/{FilmId}) and whose scenes are its clips, plus which clip each scene is. After it the cut lives a render's life.
/// </summary>
public class FilmCutRequestedV1 : RenderRequestedV2
{
    public string FilmId { get; set; } = string.Empty;
    /// <summary>The clip each scene is, by its index in the film.</summary>
    public List<int> Clips { get; set; } = [];
}

/// <summary>
/// A film cut WITH A VOICE (2026-10-19, Synion.Docs#61 slice 2): the same request, its ScriptId and NarrationId the production's chosen
/// script of the film and its take, and each scene's narration beside its clip. Raised instead of V1 from then on; V1 stays as it was
/// (a silent cut: no script, no take).
/// </summary>
public class FilmCutRequestedV2 : FilmCutRequestedV1
{
}

public class RenderSubmittedV1
{
    public string JobId { get; set; } = string.Empty;
    public DateTime SubmittedAt { get; set; }
}

public class RenderCompletedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public DateTime CompletedAt { get; set; }
    public int? DurationSeconds { get; set; }
    /// <summary>The subtitle track stored beside the video (bytes); 0 when the cut had no words (2026-09-11).</summary>
    public long CaptionsBytes { get; set; }
}

public class RenderFailedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
}

/// <summary>A proof sheet of a recording's marks was asked for (proof-marks, 2026-09-18): an image of the project made FROM the capture.</summary>
public class ProofRequestedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string AssetId { get; set; } = string.Empty;
    public string CaptureId { get; set; } = string.Empty;
    public string StorageKey { get; set; } = string.Empty;
    public DateTime RequestedAt { get; set; }
}

public class ProofMadeV1
{
    public string AssetId { get; set; } = string.Empty;
    public string CaptureId { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Marks { get; set; }
    public DateTime MadeAt { get; set; }
}

public class ProofFailedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string CaptureId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
}

/// <summary>
/// A render's poster (aggregate Postering, stream key = the render's uuid, 2026-10-01): one JPEG still, an image asset
/// asset://image/{render uuid} made FROM the render, so it goes when the render goes. Made once; a failure records nothing.
/// Width and Height are the still's (a Renderer cut's frame is the video's own size).
/// </summary>
public class PosterMadeV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string? ProductionId { get; set; }
    public string AssetId { get; set; } = string.Empty;
    public string RenderAssetId { get; set; } = string.Empty;
    public string StorageKey { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int AtMs { get; set; }
    public DateTime MadeAt { get; set; }
}

/// <summary>
/// The person chose the moment of a render's poster (choose-poster, 2026-10-16, Sudio.Docs#9): the still was cut again there and
/// REPLACES the one in storage, same asset and key, with its new size and moment. A render with no poster yet gets it this way.
/// </summary>
public class PosterChosenV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string? ProductionId { get; set; }
    public string AssetId { get; set; } = string.Empty;
    public string RenderAssetId { get; set; } = string.Empty;
    public string StorageKey { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int AtMs { get; set; }
    public DateTime ChosenAt { get; set; }
}
