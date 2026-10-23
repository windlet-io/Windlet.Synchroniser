// Synion.Generator's events: aggregate Narrating (stream key = the narration id = one take of a script).
namespace Contracts.Events.Narrating;

public class PlannedScene
{
    public int Index { get; set; }
    public string Text { get; set; } = string.Empty;
    public string AssetId { get; set; } = string.Empty;
    public string StorageKey { get; set; } = string.Empty;
    /// <summary>The speech's identity (2026-09-22): the same hash = the same audio. Recorded FLAT so a later take can look for it.</summary>
    public string? AudioHash { get; set; }
    /// <summary>
    /// This scene's own Synion voice and voice profile, the hierarchy as the edge resolved it (2026-09-22); null = the take's. Always in
    /// the V1 payload; this mirror learnt them on 2026-10-07 (Synion.Docs#10): defaulted members, replay-safe.
    /// </summary>
    public string? Voice { get; set; }
    public ProviderVoice? Profile { get; set; }
}

/// <summary>One scene's audio is a COPY of the same speech already in the project (2026-09-22): ready at once, nothing billed.</summary>
public class SceneNarrationReusedV1
{
    public int SceneIndex { get; set; }
    public string AssetId { get; set; } = string.Empty;
    public string SourceAssetId { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public int DurationMs { get; set; }
    public DateTime ReusedAt { get; set; }
}

/// <summary>The organisation's voice profile a take speaks with (2026-09-22), as the Generator recorded it: provider, the provider's voice and model, its knobs.</summary>
public class ProviderVoice
{
    public string Provider { get; set; } = string.Empty;
    public string VoiceId { get; set; } = string.Empty;
    public string? ModelId { get; set; }
    public string? OutputFormat { get; set; }
    public Dictionary<string, string> Settings { get; set; } = new();
    public string? ProfileKey { get; set; }
}

public class NarrationRequestedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string ScriptId { get; set; } = string.Empty;
    public string Voice { get; set; } = string.Empty;
    public string Language { get; set; } = "en";
    public string? Tone { get; set; }
    public List<PlannedScene> Scenes { get; set; } = [];
    public DateTime RequestedAt { get; set; }
    /// <summary>Null = a Synion voice on the platform's provider.</summary>
    public ProviderVoice? Profile { get; set; }
}

public class SceneNarratedV1
{
    public int SceneIndex { get; set; }
    public string AssetId { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public int DurationMs { get; set; }
    public DateTime NarratedAt { get; set; }
    /// <summary>Who spoke (2026-09-22): openai | elevenlabs; null on events from before.</summary>
    public string? Provider { get; set; }
    /// <summary>With the ACCOUNT's own key: only then is the outcome the credential's state on the account document.</summary>
    public bool OwnKey { get; set; }
}

public class SceneNarrationFailedV1
{
    public int SceneIndex { get; set; }
    public string AssetId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
    public string? Provider { get; set; }
    public bool OwnKey { get; set; }
}

// ── Previewing (Synion.Generator, 2026-09-22): one sentence in one voice, heard before a whole script is bought ──

/// <summary>One sentence asked of a voice: it becomes a NARRATION asset like any other, with the same identity, so a take that later speaks those words copies it.</summary>
public class VoicePreviewRequestedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string Voice { get; set; } = string.Empty;
    public string Language { get; set; } = "en";
    public string? Tone { get; set; }
    public string AssetId { get; set; } = string.Empty;
    public string StorageKey { get; set; } = string.Empty;
    public string? AudioHash { get; set; }
    /// <summary>Null = a Synion voice on the platform's provider. A DRAFT profile is allowed here: hearing it is how it gets approved.</summary>
    public ProviderVoice? Profile { get; set; }
    public DateTime RequestedAt { get; set; }
}

public class VoicePreviewedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public int DurationMs { get; set; }
    public DateTime PreviewedAt { get; set; }
    public string? Provider { get; set; }
    public bool OwnKey { get; set; }
}

/// <summary>The tenant already held these words in this voice: a COPY under the preview's own key, nothing bought.</summary>
public class VoicePreviewReusedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string SourceAssetId { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public int DurationMs { get; set; }
    public DateTime ReusedAt { get; set; }
}

public class VoicePreviewFailedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
    public string? Provider { get; set; }
    public bool OwnKey { get; set; }
}
