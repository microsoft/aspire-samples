using System.Diagnostics;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using ImageGallery.Shared;
using ImageGallery.Shared.Serialization;

namespace ImageGallery.FrontEnd.Claims;

// Creates the storage containers and queue, loads the catalog, then reads the function's results from the queue
// and applies them to the catalog so open intake pages update live.
public sealed class PhotoResultsWorker(
    BlobServiceClient blobServiceClient,
    QueueServiceClient queueServiceClient,
    ClaimPhotoCatalog catalog,
    ClaimIntakeTelemetry telemetry,
    TimeProvider timeProvider,
    ILogger<PhotoResultsWorker> logger) : BackgroundService
{
    private static readonly TimeSpan s_pollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan s_stalledCheckInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_stalledAfter = TimeSpan.FromSeconds(30);
    private const int MaxRetriggers = 3;

    private readonly BlobContainerClient _photos = blobServiceClient.GetBlobContainerClient(ClaimPhotoStorage.PhotosContainer);
    private readonly BlobContainerClient _thumbnails = blobServiceClient.GetBlobContainerClient(ClaimPhotoStorage.ThumbnailsContainer);
    private readonly QueueClient _results = queueServiceClient.GetQueueClient(ClaimPhotoStorage.ResultsQueue);
    private readonly Dictionary<string, (int Count, DateTimeOffset LastAt)> _retriggers = [];

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await Task.WhenAll(
            _results.CreateIfNotExistsAsync(cancellationToken: cancellationToken),
            _photos.CreateIfNotExistsAsync(cancellationToken: cancellationToken),
            _thumbnails.CreateIfNotExistsAsync(cancellationToken: cancellationToken));

        await LoadCatalogAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextStalledCheck = timeProvider.GetUtcNow() + s_stalledCheckInterval;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (timeProvider.GetUtcNow() >= nextStalledCheck)
                {
                    nextStalledCheck = timeProvider.GetUtcNow() + s_stalledCheckInterval;
                    await RetriggerStalledPhotosAsync(stoppingToken);
                }

                var messages = (await _results.ReceiveMessagesAsync(maxMessages: 16, visibilityTimeout: TimeSpan.FromSeconds(30), stoppingToken)).Value;
                if (messages.Length == 0)
                {
                    await Task.Delay(s_pollInterval, stoppingToken);
                    continue;
                }

                foreach (var message in messages)
                {
                    await HandleResultAsync(message, stoppingToken);
                }
            }
            catch (RequestFailedException ex)
            {
                logger.StorageRequestFailed(ex);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task HandleResultAsync(QueueMessage message, CancellationToken cancellationToken)
    {
        PhotoProcessed? result = null;
        JsonException? error = null;
        try
        {
            result = JsonSerializer.Deserialize(message.Body.ToString(), SerializationContext.Default.PhotoProcessed);
        }
        catch (JsonException ex)
        {
            error = ex;
        }

        if (result is null)
        {
            logger.InvalidResultMessage(error, message.MessageId);
            await _results.DeleteMessageAsync(message.MessageId, message.PopReceipt, cancellationToken);
            return;
        }

        // Continue the upload's trace: the function wrote its span's W3C context into the message body.
        ActivityContext.TryParse(result.TraceParent, result.TraceState, isRemote: true, out var parentContext);

        using var activity = ClaimIntakeTelemetry.ActivitySource.StartActivity($"process {ClaimPhotoStorage.ResultsQueue}", ActivityKind.Consumer, parentContext);
        activity?.SetTag("messaging.system", "azure_storage_queues");
        activity?.SetTag("messaging.operation.type", "process");
        activity?.SetTag("messaging.destination.name", ClaimPhotoStorage.ResultsQueue);
        activity?.SetTag("messaging.message.id", message.MessageId);
        activity?.SetTag("claims.claim.number", result.ClaimNumber);
        activity?.SetTag("claims.photo.name", result.FileName);
        activity?.SetTag("claims.photo.upload_id", result.UploadId);
        activity?.SetTag("claims.photo.quality", result.Quality.ToTagValue());

        if (catalog.ApplyResult(result) is { } photo)
        {
            var turnaround = timeProvider.GetUtcNow() - photo.UploadedAt;
            telemetry.ResultReceived(result.Quality.ToTagValue(), turnaround);
            activity?.SetTag("claims.photo.turnaround_ms", Math.Round(turnaround.TotalMilliseconds));
            activity?.AddEvent(new ActivityEvent("catalog.updated", tags: new ActivityTagsCollection { ["claims.photo.status"] = photo.Status.ToString() }));
            logger.PhotoReviewed(result.ClaimNumber, result.FileName, photo.Status.ToString(), turnaround.TotalMilliseconds);
        }
        else
        {
            // The upload was deleted or replaced since, or this is a repeat result after a retrigger.
            activity?.AddEvent(new ActivityEvent("result.ignored"));
        }

        await _results.DeleteMessageAsync(message.MessageId, message.PopReceipt, cancellationToken);
    }

    // The blob trigger's container scan can miss a blob that's uploaded while a scan is running
    // (Azure/azure-sdk-for-net#62763). Rewriting the photo's metadata gives it a new ETag and Last-Modified time,
    // so the next scan picks it up; the metadata still carries the upload's trace context and upload ID.
    // After MaxRetriggers touches without a result the photo is marked timed out, so it can be uploaded again.
    private async Task RetriggerStalledPhotosAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var processing = catalog.GetPhotos().Where(p => p.Status is PhotoStatus.Processing).ToList();

        foreach (var uploadId in _retriggers.Keys.Except(processing.Select(p => p.UploadId)).ToList())
        {
            _retriggers.Remove(uploadId);
        }

        var stalled = processing
            .Where(p => now - (_retriggers.TryGetValue(p.UploadId, out var retriggers) ? retriggers.LastAt : p.UploadedAt) > s_stalledAfter)
            .ToList();

        if (stalled.Count == 0)
        {
            return;
        }

        using var activity = ClaimIntakeTelemetry.ActivitySource.StartActivity("retrigger stalled photos");
        activity?.SetTag("claims.photos.count", stalled.Count);

        foreach (var photo in stalled)
        {
            var count = _retriggers.GetValueOrDefault(photo.UploadId).Count;
            if (count >= MaxRetriggers)
            {
                if (catalog.MarkTimedOut(photo) is not null)
                {
                    logger.PhotoTimedOut(photo.ClaimNumber, photo.FileName, count);
                }

                continue;
            }

            _retriggers[photo.UploadId] = (count + 1, now);
            var blob = _photos.GetBlobClient(photo.BlobName);
            try
            {
                // Touch only this upload, and only the version just read: IfMatch fails if a replacement lands in
                // between, so its metadata (trace context, upload ID) is never overwritten with this one's.
                var properties = (await blob.GetPropertiesAsync(cancellationToken: cancellationToken)).Value;
                if (ClaimPhotoStorage.UploadIdOf(properties.Metadata, photo.FileName) != photo.UploadId)
                {
                    continue;
                }

                await blob.SetMetadataAsync(properties.Metadata, new BlobRequestConditions { IfMatch = properties.ETag }, cancellationToken);

                telemetry.PhotoRetriggered();
                logger.PhotoRetriggered(photo.ClaimNumber, photo.FileName, (now - photo.UploadedAt).TotalSeconds);
            }
            catch (RequestFailedException ex) when (ex.Status == StatusCodes.Status404NotFound)
            {
                catalog.Remove(photo);
            }
            catch (RequestFailedException ex) when (ex.Status == StatusCodes.Status412PreconditionFailed)
            {
                // Changed since it was read; that change fires the trigger by itself.
            }
        }
    }

    // Rebuilds the catalog from storage. The function saves its verdict with the thumbnail, named after the upload, so
    // every processed photo gets its result back (including unreadable ones), and a replaced photo never gets the
    // previous upload's.
    private async Task LoadCatalogAsync(CancellationToken cancellationToken)
    {
        using var activity = ClaimIntakeTelemetry.ActivitySource.StartActivity("load photo catalog");

        var thumbnails = new Dictionary<string, BlobItem>(StringComparer.OrdinalIgnoreCase);
        await foreach (var thumbnail in _thumbnails.GetBlobsAsync(new GetBlobsOptions { Traits = BlobTraits.Metadata }, cancellationToken))
        {
            thumbnails[thumbnail.Name] = thumbnail;
        }

        var photos = new List<ClaimPhoto>();
        await foreach (var blob in _photos.GetBlobsAsync(new GetBlobsOptions { Traits = BlobTraits.Metadata }, cancellationToken))
        {
            if (blob.Name.Split('/') is not [var claimNumber, var fileName])
            {
                continue;
            }

            var uploadId = ClaimPhotoStorage.UploadIdOf(blob.Metadata, fileName);
            var originalFileName = blob.Metadata.TryGetValue(ClaimPhotoStorage.Metadata.OriginalFileName, out var original)
                ? Uri.UnescapeDataString(original)
                : fileName;
            var photo = new ClaimPhoto(claimNumber, fileName, uploadId, originalFileName, blob.Properties.ContentLength ?? 0,
                blob.Properties.LastModified ?? timeProvider.GetUtcNow());

            if (thumbnails.TryGetValue(ClaimPhotoStorage.ThumbnailName(claimNumber, uploadId), out var thumbnail) &&
                PhotoQualityNames.FromTagValue(Read(thumbnail.Metadata, ClaimPhotoStorage.Metadata.Quality)) is { } quality)
            {
                photo = photo with
                {
                    Status = ClaimPhoto.StatusFor(quality),
                    Width = int.TryParse(Read(thumbnail.Metadata, ClaimPhotoStorage.Metadata.Width), out var width) ? width : null,
                    Height = int.TryParse(Read(thumbnail.Metadata, ClaimPhotoStorage.Metadata.Height), out var height) ? height : null,
                    ProcessedAt = thumbnail.Properties.LastModified
                };
            }

            photos.Add(photo);
        }

        catalog.Load(photos);

        var processing = photos.Count(p => p.Status is PhotoStatus.Processing);
        activity?.SetTag("claims.photos.count", photos.Count);
        logger.CatalogLoaded(photos.Count, processing);
    }

    private static string? Read(IDictionary<string, string> metadata, string key) =>
        metadata.TryGetValue(key, out var value) ? value : null;
}
