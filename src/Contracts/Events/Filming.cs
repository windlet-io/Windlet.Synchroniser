// Synion.Generator's events: aggregate Filming (stream SynionGenerator-Filming-{id}, stream key = the film id = the CorrelationId the
// agent minted for shoot-film), 2026-10-08, Synion.Docs#60. One film is ONE asset document, asset://film/{id}, its clips in FilmJson;
// each clip shot is a CLIP asset made from the film. Only what the projection reads is here.
namespace Contracts.Events.Filming;

/// <summary>The film is planned from a ready keyframe board and its one job is at the studio: storyboard-pm checks it from here.</summary>
public class FilmToBeShotStartedV1
{
    public string ProjectId { get; set; } = string.Empty;
    public string ProductionId { get; set; } = string.Empty;
    /// <summary>The keyframe board the clips start from.</summary>
    public string FromKeyframesId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string Quality { get; set; } = string.Empty;
    public List<PlannedClip> Clips { get; set; } = [];
    public DateTime StartedAt { get; set; }
    /// <summary>The earlier film this one shoots the missing clips of (2026-10-08); null = a film of its own.</summary>
    public string? BasedOnFilmId { get; set; }
}

/// <summary>One clip as planned: its keyframe's words, how long it lasts, and where it lands.</summary>
public class PlannedClip
{
    public int Index { get; set; }
    public string Shows { get; set; } = string.Empty;
    public string? Words { get; set; }
    public string? Camera { get; set; }
    public double Seconds { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    /// <summary>Copied from the earlier film and shot at the start, never sent to the studio (2026-10-08).</summary>
    public bool Kept { get; set; }
}

/// <summary>One clip is in storage: the MP4's measured size, length and bytes.</summary>
public class FilmClipShotV1
{
    public int Index { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public long DurationMs { get; set; }
    public DateTime ShotAt { get; set; }
}

/// <summary>One clip will not be shot, with the studio's reason.</summary>
public class FilmClipFailedV1
{
    public int Index { get; set; }
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
}

/// <summary>Every clip settled, at least one shot.</summary>
public class FilmCompletedV1
{
    public int Shot { get; set; }
    public int Failed { get; set; }
    public DateTime CompletedAt { get; set; }
}

/// <summary>No clip could be shot.</summary>
public class FilmFailedV1
{
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
}

/// <summary>The studio's job waits for a free GPU (Synion.Docs#83).</summary>
public class FilmWaitingForGpuV1 { public DateTime At { get; set; } }

/// <summary>A GPU sets the studio up: the image is pulled, minutes the first time on a machine.</summary>
public class FilmStudioSettingUpV1 { public DateTime At { get; set; } }

/// <summary>A check read the job still waiting for a GPU, after a quiet while.</summary>
public class FilmStillWaitingForGpuV1 { public DateTime At { get; set; } }

/// <summary>A check read the studio still setting up, after a quiet while.</summary>
public class FilmStudioStillSettingUpV1 { public DateTime At { get; set; } }

/// <summary>A check read the clips still being shot, after a quiet while.</summary>
public class FilmStillShootingV1 { public DateTime At { get; set; } }
