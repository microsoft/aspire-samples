using ImageGallery.Shared;

namespace ImageGallery.FrontEnd.Claims;

// In-memory view of every claim photo and its review status. Uploads add photos as "processing"; the function's
// results (read from the queue by PhotoResultsWorker) move them to "ready", "retake requested" or "unreadable".
// Open pages subscribe to Changed so they refresh as soon as a result arrives.
//
// Each entry belongs to one upload. Updates name the upload they're for and are dropped once a newer upload of the
// same photo has taken its place, so a late result or a failed replacement can't overwrite the current one.
public sealed class ClaimPhotoCatalog(ClaimIntakeTelemetry telemetry)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ClaimPhoto> _photos = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;

    public IReadOnlyList<ClaimPhoto> GetPhotos(string? claimNumber = null)
    {
        lock (_lock)
        {
            return [.. _photos.Values
                .Where(p => claimNumber is null || string.Equals(p.ClaimNumber, claimNumber, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.UploadedAt)
                .ThenBy(p => p.FileName, StringComparer.Ordinal)];
        }
    }

    public ClaimPhoto? Find(string claimNumber, string fileName)
    {
        lock (_lock)
        {
            return _photos.GetValueOrDefault($"{claimNumber}/{fileName}");
        }
    }

    public bool ContainsUpload(string uploadId)
    {
        lock (_lock)
        {
            return _photos.Values.Any(p => p.UploadId == uploadId);
        }
    }

    public void Load(IEnumerable<ClaimPhoto> photos)
    {
        lock (_lock)
        {
            var delta = -CountProcessing();
            _photos.Clear();
            foreach (var photo in photos)
            {
                _photos[photo.BlobName] = photo;
            }

            telemetry.BacklogChanged(delta + CountProcessing());
        }

        Changed?.Invoke();
    }

    // Tracks a new upload and returns the photo it replaces, if any.
    public ClaimPhoto? Add(ClaimPhoto photo)
    {
        ClaimPhoto? previous;
        lock (_lock)
        {
            previous = _photos.GetValueOrDefault(photo.BlobName);
            Replace(photo.BlobName, previous, photo);
        }

        Changed?.Invoke();
        return previous;
    }

    // Undoes Add for an upload that didn't reach storage, unless a newer upload has taken its place since.
    public void Restore(ClaimPhoto failed, ClaimPhoto? previous) => Update(failed.BlobName, failed.UploadId, _ => previous);

    public void Remove(ClaimPhoto photo) => Update(photo.BlobName, photo.UploadId, _ => null);

    public int Remove(IEnumerable<(string BlobName, string UploadId)> uploads)
    {
        var removed = 0;
        lock (_lock)
        {
            foreach (var (blobName, uploadId) in uploads)
            {
                if (_photos.GetValueOrDefault(blobName) is { } current && current.UploadId == uploadId)
                {
                    Replace(blobName, current, null);
                    removed++;
                }
            }
        }

        Changed?.Invoke();
        return removed;
    }

    // Applies the function's result to the upload it was produced for, once. Returns null when that upload is no
    // longer in the catalog (deleted or replaced) or already has a result, e.g. a repeat after a retrigger.
    public ClaimPhoto? ApplyResult(PhotoProcessed result) =>
        Update($"{result.ClaimNumber}/{result.FileName}", result.UploadId, photo => photo.Status is PhotoStatus.Processing or PhotoStatus.TimedOut
            ? photo with
            {
                Status = ClaimPhoto.StatusFor(result.Quality),
                Width = result.Width,
                Height = result.Height,
                ProcessedAt = result.ProcessedAt
            }
            : photo);

    // Stops waiting for a result. A late result still applies, but the photo no longer counts as backlog.
    public ClaimPhoto? MarkTimedOut(ClaimPhoto photo) =>
        Update(photo.BlobName, photo.UploadId, current => current.Status is PhotoStatus.Processing ? current with { Status = PhotoStatus.TimedOut } : current);

    // Replaces the photo with update(photo) (null removes it) while it still belongs to uploadId.
    // Returns the replacement, or null when nothing changed.
    private ClaimPhoto? Update(string blobName, string uploadId, Func<ClaimPhoto, ClaimPhoto?> update)
    {
        ClaimPhoto? updated;
        lock (_lock)
        {
            if (_photos.GetValueOrDefault(blobName) is not { } current || current.UploadId != uploadId)
            {
                return null;
            }

            updated = update(current);
            if (ReferenceEquals(updated, current))
            {
                return null;
            }

            Replace(blobName, current, updated);
        }

        Changed?.Invoke();
        return updated;
    }

    private void Replace(string blobName, ClaimPhoto? previous, ClaimPhoto? current)
    {
        if (current is null)
        {
            _photos.Remove(blobName);
        }
        else
        {
            _photos[blobName] = current;
        }

        telemetry.BacklogChanged(BacklogDelta(previous, current));
    }

    private int CountProcessing() => _photos.Values.Count(p => p.Status is PhotoStatus.Processing);

    private static int BacklogDelta(ClaimPhoto? previous, ClaimPhoto? current) =>
        (current?.Status is PhotoStatus.Processing ? 1 : 0) - (previous?.Status is PhotoStatus.Processing ? 1 : 0);
}
