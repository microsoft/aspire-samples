using System.Diagnostics;
using Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Api.Services;

// An upload commits the photo row before it sends the thumbnail request. If the API stops in between, the photo
// would stay processing, so each start re-queues the photos an earlier run left processing. A photo whose request
// is still in the queue gets a second one; the worker just writes the same thumbnail again, as it does for a reprocess.
public sealed class PendingThumbnailRecovery(IServiceProvider serviceProvider, ILogger<PendingThumbnailRecovery> logger) : BackgroundService
{
    // Hosted services are created before the API serves requests, so photos uploaded before this time were stored by
    // an earlier run (or another replica). Using it as the cutoff also covers a photo stored just before a quick restart.
    private readonly DateTime _startedAt = DateTime.UtcNow;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var activity = GalleryTelemetry.ActivitySource.StartActivity("recover pending thumbnails");

        try
        {
            using var scope = serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ImageDbContext>();
            var ingest = scope.ServiceProvider.GetRequiredService<PhotoIngestService>();

            var pending = await db.Images
                .AsNoTracking()
                .Where(i => i.ThumbnailUrl == null && !i.ThumbnailProcessed && i.UploadedAt < _startedAt)
                .OrderBy(i => i.Id)
                .ToListAsync(stoppingToken);

            activity?.SetTag("lumina.thumbnail.pending_count", pending.Count);

            var requeued = 0;
            foreach (var image in pending)
            {
                if (await ingest.RequestThumbnailOrMarkFailedAsync(image, "recovery", stoppingToken))
                {
                    requeued++;
                }
            }

            activity?.SetTag("lumina.thumbnail.requeued_count", requeued);
            if (pending.Count > 0)
            {
                logger.PendingThumbnailsRecovered(requeued, pending.Count);
            }
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            logger.PendingThumbnailRecoveryFailed(ex);
        }
    }
}
