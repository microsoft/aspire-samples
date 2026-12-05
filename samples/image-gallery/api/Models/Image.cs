namespace Api.Models;

public class Image
{
    public int Id { get; set; }
    public required string FileName { get; set; }
    public required string ContentType { get; set; }
    public long Size { get; set; }
    public required string BlobUrl { get; set; }
    public string? ThumbnailUrl { get; set; }
    public bool ThumbnailProcessed { get; set; }
    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;

    // The worker sets ThumbnailProcessed when it's done with a photo. A processed photo
    // without a thumbnail failed every attempt; "Reprocess all thumbnails" queues it again.
    public ThumbnailStatus ThumbnailStatus =>
        ThumbnailUrl is not null ? ThumbnailStatus.Ready
        : ThumbnailProcessed ? ThumbnailStatus.Failed
        : ThumbnailStatus.Processing;
}

public enum ThumbnailStatus
{
    Processing,
    Ready,
    Failed
}
