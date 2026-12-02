namespace ImageGallery.Shared;

// Storage layout shared by the front end (uploads, results) and the function (blob trigger, thumbnails).
// Photos are stored as "{claimNumber}/{fileName}"; the function's output for each upload as "{claimNumber}/{uploadId}".
public static class ClaimPhotoStorage
{
    public const string PhotosContainer = "claim-photos";
    public const string ThumbnailsContainer = "thumbnails";
    public const string ResultsQueue = "thumbnail-queue";

    // Blob metadata keys. Azure Storage has no message headers for blob triggers, so the uploader's
    // W3C trace context travels in the photo's metadata.
    public static class Metadata
    {
        public const string ClaimNumber = "claimnumber";
        public const string OriginalFileName = "originalfilename";
        public const string Source = "source";
        public const string UploadId = "uploadid";
        public const string TraceParent = "traceparent";
        public const string TraceState = "tracestate";

        public const string Width = "width";
        public const string Height = "height";
        public const string Quality = "quality";
    }

    // The function saves one blob per upload: the 480 px JPEG thumbnail with its verdict (quality, width, height) as
    // metadata, or only the verdict when the photo couldn't be read. Naming it after the upload rather than the photo
    // means a replaced photo never shows, or restores, the previous upload's result.
    public static string ThumbnailName(string claimNumber, string uploadId) => $"{claimNumber}/{uploadId}";

    // Identifies one upload of a photo. It survives metadata touches, unlike the ETag. Blobs written outside the
    // intake app have no upload ID, so their file name stands in for it.
    public static string UploadIdOf(IDictionary<string, string> metadata, string fileName) =>
        metadata.TryGetValue(Metadata.UploadId, out var uploadId) && uploadId.Length > 0 ? uploadId : fileName;
}
