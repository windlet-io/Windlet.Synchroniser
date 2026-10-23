// Synion.Generator's events: aggregate Transcribing (stream key = the transcript id; the transcript asset is asset://transcript/{id}), 2026-09-16.
namespace Contracts.Events.Transcribing;

/// <summary>A transcript of one asset is on its way: one asset document, kind transcript, pending, naming its parent (SourceAssetId).</summary>
public class TranscriptionRequestedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string SourceAssetId { get; set; } = string.Empty;
    public string TranscriptAssetId { get; set; } = string.Empty;
    public string StorageKey { get; set; } = string.Empty;
    public string? Language { get; set; }
    public DateTime RequestedAt { get; set; }
}

/// <summary>The transcript is in storage: ready. DurationMs is the audio transcribed (the billing unit, spent); the words are in the object, never here.</summary>
public class AssetTranscribedV1
{
    public string TranscriptAssetId { get; set; } = string.Empty;
    public string SourceAssetId { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public string Language { get; set; } = "und";
    public int DurationMs { get; set; }
    public int Segments { get; set; }
    public int Characters { get; set; }
    public DateTime TranscribedAt { get; set; }
}

/// <summary>
/// AssetTranscribedV1 and the transcript's subtitle track (2026-10-07, Synion.Docs#29): the Generator writes the words as SubRip
/// beside the document, under the transcript's own key plus .srt. CaptionsBytes is that file's size, 0 when the transcript has no
/// timed segments to write. V1 stays as it was: the transcripts made before carry no track.
/// </summary>
public class AssetTranscribedV2
{
    public string TranscriptAssetId { get; set; } = string.Empty;
    public string SourceAssetId { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public string Language { get; set; } = "und";
    public int DurationMs { get; set; }
    public int Segments { get; set; }
    public int Characters { get; set; }
    public DateTime TranscribedAt { get; set; }
    public long CaptionsBytes { get; set; }
}

/// <summary>A transcript ready, and what the provider HEARD (2026-10-16, Sudio.Docs#30): its silences are not sent, so HeardMs - the audio paid for - is under DurationMs; 0 = read from a track, nothing heard.</summary>
public class AssetTranscribedV3 : AssetTranscribedV2
{
    public int HeardMs { get; set; }
}

public class TranscriptionFailedV1
{
    public string TranscriptAssetId { get; set; } = string.Empty;
    public string SourceAssetId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
}
