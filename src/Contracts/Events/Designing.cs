// Synion.Designer's events: aggregate Designing (stream key = the card uuid; the asset is asset://clip/{uuid}).
namespace Contracts.Events.Designing;

public class CardRequestedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string AssetId { get; set; } = string.Empty;
    public string Look { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string Kicker { get; set; } = string.Empty;
    public string Brand { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    public DateTime RequestedAt { get; set; }
    public string? Accent { get; set; }
    public string? LogoAssetId { get; set; }
    // The adjustments (2026-09-11): null on every card recorded before them, and null means "the look's own".
    public string? LogoPosition { get; set; }
    public double? LogoScale { get; set; }
    public string? TextAlign { get; set; }
    public double? TextScale { get; set; }
    public int? DurationSeconds { get; set; }
}

public class CardDesignedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public int DurationMs { get; set; }
    public DateTime DesignedAt { get; set; }
}

public class CardDesignFailedV1
{
    public string AssetId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
}

// A LOOK of a platform's own: aggregate Styling (stream key = the look uuid), written from a brief by a model and
// proved by the engine before anything may be designed with it (design-look, 2026-09-12).
public class LookRequestedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Brief { get; set; } = string.Empty;
    public string StorageKey { get; set; } = string.Empty;
    public string PreviewKey { get; set; } = string.Empty;
    public DateTime RequestedAt { get; set; }
    public string? Accent { get; set; }
    public string? BasedOn { get; set; }
}

public class LookDesignedV1
{
    public string Headline { get; set; } = string.Empty;
    public string Own { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public long PreviewBytes { get; set; }
    public string Model { get; set; } = string.Empty;
    public DateTime DesignedAt { get; set; }
}

public class LookDesignFailedV1
{
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
}
