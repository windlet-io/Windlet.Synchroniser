// Synion.ScreenWriter's events: aggregate ScreenWriting (stream key = the script id).
namespace Contracts.Events.ScreenWriting;

public class Scene
{
    public int Index { get; set; }
    public string Title { get; set; } = string.Empty;
    public int InMs { get; set; }
    public int OutMs { get; set; }
    public string Narration { get; set; } = string.Empty;
    public int? EmphasisStep { get; set; }
    /// <summary>Every step the scene marks (2026-09-18), when it marks more than one; null otherwise. EmphasisStep is always the first.</summary>
    public List<int>? EmphasisSteps { get; set; }
    /// <summary>The recording this scene is cut from when it is not the script's own CaptureId (2026-09-17); null on every scene written before that.</summary>
    public string? CaptureId { get; set; }
    /// <summary>The scene's own voice (2026-09-22, the finest grain of the hierarchy): a Synion voice name, or a profile's key in Profile; null = the scene does not say.</summary>
    public string? Voice { get; set; }
    public string? Profile { get; set; }
    /// <summary>The words the render DRAWS when they differ from the words the voice READS (2026-09-22); null = the caption is the narration.</summary>
    public string? Caption { get; set; }
    /// <summary>Which half of a walkthrough MODULE this scene is (2026-09-22): "explanation" | "action"; null = a plain scene.</summary>
    public string? Role { get; set; }
    /// <summary>The module's stable key, shared by its two halves; null unless a Role says so.</summary>
    public string? Module { get; set; }
}

public class ScriptRequestedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string CaptureId { get; set; } = string.Empty;
    public string Intent { get; set; } = string.Empty;
    public string Language { get; set; } = "en";
    public string Tone { get; set; } = string.Empty;
    public DateTime RequestedAt { get; set; }
}

/// <summary>A script asked to be written from what is SAID as well (2026-10-16, Sudio.Docs#30): V1, and the transcript it was given. The read model folds it as V1 and keeps the transcript.</summary>
public class ScriptRequestedV2 : ScriptRequestedV1
{
    public string TranscriptAssetId { get; set; } = string.Empty;
}

public class ScriptDraftedV1
{
    public List<Scene> Scenes { get; set; } = [];
    public string Model { get; set; } = string.Empty;
    public DateTime DraftedAt { get; set; }
}

/// <summary>
/// A script the agent handed over finished (submit-script, 2026-09-16): everything the document needs, ready in one fact —
/// no request, no model. Scenes carry the agent's own timings.
/// </summary>
public class ScriptSubmittedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string CaptureId { get; set; } = string.Empty;
    public string Intent { get; set; } = string.Empty;
    public string Language { get; set; } = "en";
    public string Tone { get; set; } = string.Empty;
    public List<Scene> Scenes { get; set; } = [];
    public DateTime SubmittedAt { get; set; }
}

public class ScriptFailedV1
{
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
}

public class SceneRevisedV1
{
    public int SceneIndex { get; set; }
    public string? Title { get; set; }
    public string? Narration { get; set; }
    public DateTime RevisedAt { get; set; }
    /// <summary>The scene's own voice as revised (2026-09-22): one of Voice / Profile, or VoiceCleared. Both null and not cleared = unchanged.</summary>
    public string? Voice { get; set; }
    public string? Profile { get; set; }
    public bool VoiceCleared { get; set; }
    /// <summary>The words the render draws, as revised (2026-09-22); CaptionCleared = the caption is the narration again. Both null and not cleared = unchanged.</summary>
    public string? Caption { get; set; }
    public bool CaptionCleared { get; set; }
}
