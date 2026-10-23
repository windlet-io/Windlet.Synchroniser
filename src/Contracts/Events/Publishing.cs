// Synion.Publisher's events: aggregate Publishing (stream key = the publication id the caller minted). No credential on them.
namespace Contracts.Events.Publishing;

public class PublicationRequestedV1
{
    public string TenantId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string ProductionId { get; set; } = string.Empty;
    /// <summary>asset://render/{uuid}: the render published.</summary>
    public string AssetId { get; set; } = string.Empty;
    public string Destination { get; set; } = "youtube";
    public string ChannelId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public List<string> Tags { get; set; } = [];
    public string Privacy { get; set; } = "private";
    public string CategoryId { get; set; } = "28";
    public DateTime? PublishAt { get; set; }
    public DateTime RequestedAt { get; set; }
}

public class PublicationCompletedV1
{
    public string VideoId { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Privacy { get; set; } = "private";
    public DateTime CompletedAt { get; set; }
}

public class PublicationFailedV1
{
    public string Reason { get; set; } = string.Empty;
    public DateTime FailedAt { get; set; }
}
