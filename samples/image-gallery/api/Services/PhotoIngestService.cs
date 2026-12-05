using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Api.Data;
using Api.Models;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Queues;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using SkiaSharp;

namespace Api.Services;

// The upload pipeline shared by the upload endpoint and the "Upload sample photos" command:
// validate -> store the original in Blob Storage -> record it in SQL -> publish a thumbnail request.
public sealed class PhotoIngestService(
    ImageDbContext db,
    BlobContainerClient containerClient,
    QueueServiceClient queueService,
    GalleryTelemetry telemetry,
    ILogger<PhotoIngestService> logger)
{
    public const string QueueName = "thumbnails";
    public const long MaxFileSizeBytes = 10 * 1024 * 1024;

    // A small, highly compressed file can declare dimensions that need far more memory to decode,
    // so photos are also limited by pixel count. 40 MP (for example 8000×5000) is about 160 MB as RGBA.
    private const long MaxPixelCount = 40_000_000;

    // Validation decodes one photo at a time, so it holds at most one full-size bitmap (about 160 MB).
    private static readonly SemaphoreSlim DecodeSlot = new(1, 1);

    public static readonly IReadOnlyDictionary<string, SKEncodedImageFormat> AllowedFormatsByExtension =
        new Dictionary<string, SKEncodedImageFormat>(StringComparer.OrdinalIgnoreCase)
        {
            [".jpg"] = SKEncodedImageFormat.Jpeg,
            [".jpeg"] = SKEncodedImageFormat.Jpeg,
            [".png"] = SKEncodedImageFormat.Png,
            [".gif"] = SKEncodedImageFormat.Gif,
            [".webp"] = SKEncodedImageFormat.Webp
        };

    private static readonly IReadOnlyDictionary<SKEncodedImageFormat, string> ContentTypesByFormat =
        new Dictionary<SKEncodedImageFormat, string>
        {
            [SKEncodedImageFormat.Jpeg] = "image/jpeg",
            [SKEncodedImageFormat.Png] = "image/png",
            [SKEncodedImageFormat.Gif] = "image/gif",
            [SKEncodedImageFormat.Webp] = "image/webp"
        };

    public readonly record struct ValidatedPhoto(string ContentType, string Format);

    public async Task<(ValidatedPhoto Photo, ProblemHttpResult? Problem)> ValidateAsync(
        string fileName, string? declaredContentType, long length, Func<Stream> openRead, CancellationToken cancellationToken)
    {
        if (length == 0)
        {
            return (default, Reject(fileName, "empty", StatusCodes.Status400BadRequest, "No file uploaded", "The request didn't include a photo, or the file was empty."));
        }

        if (length > MaxFileSizeBytes)
        {
            return (default, Reject(fileName, "too_large", StatusCodes.Status413PayloadTooLarge, "Photo too large",
                $"Product photos can be at most {MaxFileSizeBytes / (1024 * 1024)} MB; this file is {length / (1024.0 * 1024):F1} MB."));
        }

        if (declaredContentType is not null && !declaredContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return (default, Reject(fileName, "unsupported_type", StatusCodes.Status400BadRequest, "Unsupported file type", "The file must be an image."));
        }

        var extension = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(extension) || !AllowedFormatsByExtension.TryGetValue(extension, out var expectedFormat))
        {
            return (default, Reject(fileName, "unsupported_type", StatusCodes.Status400BadRequest, "Unsupported file type",
                $"Allowed file types: {string.Join(", ", AllowedFormatsByExtension.Keys)}."));
        }

        // Check the format and dimensions from the header first, so oversized images are never decoded.
        using var stream = openRead();
        using var codec = SKCodec.Create(stream);
        if (codec is null ||
            codec.EncodedFormat != expectedFormat ||
            codec.Info.Width <= 0 ||
            codec.Info.Height <= 0 ||
            !ContentTypesByFormat.TryGetValue(codec.EncodedFormat, out var contentType))
        {
            return (default, InvalidImage(fileName));
        }

        if ((long)codec.Info.Width * codec.Info.Height > MaxPixelCount)
        {
            return (default, Reject(fileName, "too_large", StatusCodes.Status413PayloadTooLarge, "Photo too large",
                $"Product photos can be at most {MaxPixelCount / 1_000_000} megapixels; this image is {codec.Info.Width}×{codec.Info.Height}."));
        }

        // Then decode the pixels the same way the worker does, so a photo with a valid header but
        // damaged image data is rejected here instead of being stored and never getting a thumbnail.
        await DecodeSlot.WaitAsync(cancellationToken);
        try
        {
            using var bitmap = SKBitmap.Decode(codec);
            if (bitmap is null)
            {
                return (default, InvalidImage(fileName));
            }
        }
        finally
        {
            DecodeSlot.Release();
        }

        Activity.Current?.SetTag("lumina.photo.width", codec.Info.Width);
        Activity.Current?.SetTag("lumina.photo.height", codec.Info.Height);
        return (new ValidatedPhoto(contentType, codec.EncodedFormat.ToString().ToLowerInvariant()), null);
    }

    public async Task<Image> StoreAsync(string fileName, long size, ValidatedPhoto photo, Func<Stream> openRead, string source, CancellationToken cancellationToken)
    {
        var sanitizedFileName = SanitizeFileName(fileName);
        var blobName = $"{Guid.NewGuid()}{Path.GetExtension(sanitizedFileName).ToLowerInvariant()}";
        var blobClient = containerClient.GetBlobClient(blobName);

        await using (var stream = openRead())
        {
            await blobClient.UploadAsync(stream, new BlobUploadOptions
            {
                HttpHeaders = new BlobHttpHeaders { ContentType = photo.ContentType }
            }, cancellationToken);
        }

        var image = new Image
        {
            FileName = sanitizedFileName,
            ContentType = photo.ContentType,
            Size = size,
            BlobUrl = blobClient.Uri.ToString(),
            ThumbnailProcessed = false
        };

        db.Images.Add(image);
        await db.SaveChangesAsync(cancellationToken);

        var activity = Activity.Current;
        activity?.SetTag("lumina.image.id", image.Id);
        activity?.SetTag("lumina.photo.format", photo.Format);
        activity?.SetTag("lumina.photo.size", size);
        activity?.AddEvent(new ActivityEvent("photo.stored", tags: new ActivityTagsCollection { ["lumina.blob.name"] = blobName }));

        telemetry.PhotoUploaded(photo.Format, source, size);
        logger.PhotoUploaded(image.Id, sanitizedFileName, size, photo.Format);

        // The photo is in the catalog now, so finish queuing its thumbnail even if the caller disconnects.
        // If the API stops before the request is sent, PendingThumbnailRecovery queues it on the next start.
        await RequestThumbnailOrMarkFailedAsync(image, "upload", CancellationToken.None);

        return image;
    }

    // Queues a thumbnail for a photo that's already in the catalog. If the queue can't be reached, the thumbnail
    // shows as failed instead of processing forever, and "Reprocess all thumbnails" retries it.
    public async Task<bool> RequestThumbnailOrMarkFailedAsync(Image image, string trigger, CancellationToken cancellationToken)
    {
        try
        {
            await RequestThumbnailAsync(image, trigger, cancellationToken);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.ThumbnailRequestFailed(ex, image.Id);
            image.ThumbnailProcessed = true;
            await db.Images
                .Where(i => i.Id == image.Id && i.ThumbnailUrl == null)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.ThumbnailProcessed, true), CancellationToken.None);
            return false;
        }
    }

    // Publishes a thumbnail request and carries the W3C trace context in the message body,
    // so the worker's processing span joins the upload's trace.
    public async Task RequestThumbnailAsync(Image image, string trigger, CancellationToken cancellationToken)
    {
        using var activity = GalleryTelemetry.ActivitySource.StartActivity($"send {QueueName}", ActivityKind.Producer);
        activity?.SetTag("messaging.system", "azure_storage_queues");
        activity?.SetTag("messaging.operation.type", "send");
        activity?.SetTag("messaging.destination.name", QueueName);
        activity?.SetTag("lumina.image.id", image.Id);
        activity?.SetTag("lumina.thumbnail.trigger", trigger);

        var carrier = new Dictionary<string, string>();
        DistributedContextPropagator.Current.Inject(activity ?? Activity.Current, carrier,
            static (c, key, value) => ((Dictionary<string, string>)c!)[key] = value);

        var request = new ThumbnailRequest(
            image.Id,
            image.BlobUrl.Split('/').Last(),
            carrier.GetValueOrDefault("traceparent"),
            carrier.GetValueOrDefault("tracestate"));

        var queueClient = queueService.GetQueueClient(QueueName);
        await queueClient.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
        var receipt = await queueClient.SendMessageAsync(JsonSerializer.Serialize(request, JsonSerializerOptions.Web), cancellationToken);

        activity?.SetTag("messaging.message.id", receipt.Value.MessageId);
        telemetry.ThumbnailRequested(trigger);
        logger.ThumbnailRequested(image.Id, receipt.Value.MessageId, trigger);
    }

    private ProblemHttpResult InvalidImage(string fileName) => Reject(fileName, "invalid_image", StatusCodes.Status400BadRequest, "Unreadable image",
        "The file contents must be a valid JPEG, PNG, GIF or WebP image that matches its extension.");

    private ProblemHttpResult Reject(string? fileName, string reason, int statusCode, string title, string detail)
    {
        telemetry.UploadRejected(reason);
        logger.UploadRejected(fileName, reason);
        Activity.Current?.SetTag("lumina.rejection.reason", reason);
        return TypedResults.Problem(title: title, detail: detail, statusCode: statusCode);
    }

    private static string SanitizeFileName(string fileName)
    {
        // Remove path separators and invalid characters
        var sanitized = string.Concat(fileName.Split(Path.GetInvalidFileNameChars()));

        if (sanitized.Length > 255)
        {
            var extension = Path.GetExtension(sanitized);
            sanitized = Path.GetFileNameWithoutExtension(sanitized)[..(255 - extension.Length)] + extension;
        }

        return sanitized;
    }
}

public record ThumbnailRequest(
    int ImageId,
    string BlobName,
    [property: JsonPropertyName("traceparent")] string? TraceParent,
    [property: JsonPropertyName("tracestate")] string? TraceState);
