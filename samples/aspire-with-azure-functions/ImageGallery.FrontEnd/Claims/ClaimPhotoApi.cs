using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using ImageGallery.Shared;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Net.Http.Headers;

namespace ImageGallery.FrontEnd.Claims;

public static class ClaimPhotoApi
{
    private const string ClaimNumberDescription = "Claim number, for example `CLM-26-10482`.";
    private const string FileNameDescription = "The photo's `fileName`, for example `rear-bumper-damage.jpg`.";

    public static string PhotoUrl(ClaimPhoto photo) => $"/api/claims/{photo.ClaimNumber}/photos/{photo.FileName}";

    public static string? ThumbnailUrl(ClaimPhoto photo) =>
        photo is { Status: PhotoStatus.Ready or PhotoStatus.RetakeRequested, ProcessedAt: { } processedAt }
            ? $"{PhotoUrl(photo)}/thumbnail?v={processedAt.ToUnixTimeMilliseconds()}"
            : null;

    public static IEndpointRouteBuilder MapClaimPhotoApi(this IEndpointRouteBuilder app)
    {
        var claims = app.MapGroup("/api/claims")
            // Photos are served with the content type picked at upload; browsers shouldn't guess a different one.
            .AddEndpointFilter((context, next) =>
            {
                context.HttpContext.Response.Headers.XContentTypeOptions = "nosniff";
                return next(context);
            });

        claims.MapGet("/", (ClaimPhotoCatalog catalog) =>
                TypedResults.Ok(ClaimDirectory.OpenClaims.Select(c => ClaimSummary.From(c, catalog.GetPhotos(c.Number))).ToList()))
            .WithName("ListClaims")
            .WithTags("Claims")
            .WithSummary("List open claims")
            .WithDescription("Returns the open claims that accept photos, with how many photos each has and how many are ready for an adjuster.");

        claims.MapGet("/{claimNumber}/photos", Results<Ok<List<ClaimPhotoDto>>, ProblemHttpResult> (
                [Description(ClaimNumberDescription)] string claimNumber,
                ClaimPhotoCatalog catalog) =>
            ClaimDirectory.Find(claimNumber) is { } claim
                ? TypedResults.Ok(catalog.GetPhotos(claim.Number).Select(ClaimPhotoDto.From).ToList())
                : ClaimNotFound(claimNumber))
            .WithName("ListClaimPhotos")
            .WithTags("Photos")
            .WithSummary("List a claim's photos")
            .WithDescription("Returns every photo attached to the claim, oldest first, with its review status. Photos stay `processing` until the blob-triggered Azure Function's result arrives.")
            .ProducesProblem(StatusCodes.Status404NotFound);

        claims.MapPost("/{claimNumber}/photos", async Task<Results<Accepted<ClaimPhotoDto>, ProblemHttpResult>> (
                [Description(ClaimNumberDescription)] string claimNumber,
                // Nullable so a request without a photo gets the same 400 problem details as an empty file;
                // [Required] keeps the part required in the OpenAPI document.
                [Description("A JPEG, PNG or WebP damage photo, up to 10 MB.")][Required] IFormFile? photo,
                ClaimPhotoIntake intake,
                CancellationToken cancellationToken) =>
            {
                var result = await intake.UploadAsync(
                    claimNumber, photo?.FileName ?? "", photo?.Length ?? 0, () => photo!.OpenReadStream(), PhotoSource.Api, cancellationToken);

                return result.Photo is { } accepted
                    ? TypedResults.Accepted(PhotoUrl(accepted), ClaimPhotoDto.From(accepted))
                    : TypedResults.Problem(title: result.Problem!.Title, detail: result.Problem.Detail, statusCode: result.Problem.StatusCode);
            })
            .WithName("UploadClaimPhoto")
            .WithTags("Photos")
            .WithSummary("Upload a damage photo")
            .WithDescription("""
                Stores the photo in the `claim-photos` blob container and returns `202 Accepted` with the photo in the `processing` state.
                The new blob fires the Azure Function's blob trigger, which checks the resolution (adjusters need at least 720p),
                renders a 480 px thumbnail and queues the result; poll `GET /api/claims/{claimNumber}/photos` or watch the intake page
                for the final status. The upload's W3C trace context is stored in the blob's metadata, so the whole round trip is one trace.
                """)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            // API clients (an adjuster's mobile app, curl, Scalar) don't send cookies, so there's no ambient credential
            // for a cross-site request to abuse. The sample has no authentication; add it before exposing this API.
            .DisableAntiforgery();

        claims.MapGet("/{claimNumber}/photos/{fileName}", async Task<Results<FileStreamHttpResult, ProblemHttpResult>> (
                [Description(ClaimNumberDescription)] string claimNumber,
                [Description(FileNameDescription)] string fileName,
                BlobServiceClient blobs,
                CancellationToken cancellationToken) =>
            {
                if (ClaimDirectory.Find(claimNumber) is { } claim && ClaimPhotoFileNames.IsValid(fileName) &&
                    await StreamBlobAsync(blobs.GetBlobContainerClient(ClaimPhotoStorage.PhotosContainer).GetBlobClient($"{claim.Number}/{fileName}"), cancellationToken) is { } original)
                {
                    return original;
                }

                return TypedResults.Problem(title: "Photo not found", detail: $"Claim '{claimNumber}' has no photo named '{fileName}'.", statusCode: StatusCodes.Status404NotFound);
            })
            .WithName("DownloadClaimPhoto")
            .WithTags("Photos")
            .WithSummary("Download the original photo")
            .WithDescription("Streams the photo as uploaded, with its content type, `ETag` and `Last-Modified` headers.")
            .Produces<Stream>(StatusCodes.Status200OK, "image/jpeg", "image/png", "image/webp")
            .ProducesProblem(StatusCodes.Status404NotFound);

        claims.MapGet("/{claimNumber}/photos/{fileName}/thumbnail", async Task<Results<FileStreamHttpResult, ProblemHttpResult>> (
                [Description(ClaimNumberDescription)] string claimNumber,
                [Description(FileNameDescription)] string fileName,
                ClaimPhotoCatalog catalog,
                BlobServiceClient blobs,
                CancellationToken cancellationToken) =>
            {
                // Thumbnails are stored per upload, so while a photo is being replaced, or if its replacement can't be
                // read, this returns 404 rather than the previous upload's thumbnail.
                if (catalog.Find(claimNumber, fileName) is { } photo && ThumbnailUrl(photo) is not null &&
                    await StreamBlobAsync(blobs.GetBlobContainerClient(ClaimPhotoStorage.ThumbnailsContainer).GetBlobClient(ClaimPhotoStorage.ThumbnailName(photo.ClaimNumber, photo.UploadId)), cancellationToken) is { } thumbnail)
                {
                    return thumbnail;
                }

                return TypedResults.Problem(title: "Thumbnail not ready", detail: $"Claim '{claimNumber}' has no thumbnail for '{fileName}' yet.", statusCode: StatusCodes.Status404NotFound);
            })
            .WithName("DownloadClaimPhotoThumbnail")
            .WithTags("Photos")
            .WithSummary("Download the thumbnail")
            .WithDescription("Streams the 480 px JPEG thumbnail the Azure Function rendered for the photo's latest upload. Returns `404` until the function has processed that upload, and for photos it couldn't read.")
            .Produces<Stream>(StatusCodes.Status200OK, "image/jpeg")
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }

    // Development-only operations behind the AppHost's dashboard commands.
    public static IEndpointRouteBuilder MapIntakeOperations(this IEndpointRouteBuilder app)
    {
        var operations = app.MapGroup("/api/operations").WithTags("Operations");

        operations.MapPost("/sample-photos", async (
                ClaimPhotoIntake intake,
                IHostEnvironment environment,
                ILogger<ClaimPhotoIntake> logger,
                CancellationToken cancellationToken) =>
            {
                var uploaded = new List<ClaimPhotoDto>();
                foreach (var claimFolder in Directory.GetDirectories(Path.Combine(environment.ContentRootPath, "SamplePhotos")).Order())
                {
                    foreach (var path in Directory.GetFiles(claimFolder).Order())
                    {
                        var result = await intake.UploadAsync(
                            Path.GetFileName(claimFolder), Path.GetFileName(path), new FileInfo(path).Length, () => File.OpenRead(path), PhotoSource.Sample, cancellationToken);

                        if (result.Photo is { } photo)
                        {
                            uploaded.Add(ClaimPhotoDto.From(photo));
                        }
                    }
                }

                logger.SamplePhotosUploaded(uploaded.Count);
                return TypedResults.Ok(new SamplePhotosResult(uploaded.Count, uploaded));
            })
            .WithName("UploadSamplePhotos")
            .WithSummary("Upload sample claim photos")
            .WithDescription("Development only. Runs the bundled damage photos for the three open claims through the same pipeline as `POST /api/claims/{claimNumber}/photos`.");

        operations.MapDelete("/photos", async (
                BlobServiceClient blobs,
                ClaimPhotoCatalog catalog,
                ILogger<ClaimPhotoIntake> logger,
                CancellationToken cancellationToken) =>
            {
                // Delete each photo only as listed (IfMatch), so an upload that replaces it meanwhile survives, and
                // remove exactly those uploads from the catalog. Photos uploaded during the sweep keep their entries.
                var photos = blobs.GetBlobContainerClient(ClaimPhotoStorage.PhotosContainer);
                var deleted = new List<(string BlobName, string UploadId)>();
                await foreach (var blob in photos.GetBlobsAsync(new GetBlobsOptions { Traits = BlobTraits.Metadata }, cancellationToken))
                {
                    try
                    {
                        if (await photos.DeleteBlobIfExistsAsync(blob.Name, conditions: new BlobRequestConditions { IfMatch = blob.Properties.ETag }, cancellationToken: cancellationToken))
                        {
                            deleted.Add((blob.Name, ClaimPhotoStorage.UploadIdOf(blob.Metadata, Path.GetFileName(blob.Name))));
                        }
                    }
                    catch (RequestFailedException ex) when (ex.Status == StatusCodes.Status412PreconditionFailed)
                    {
                    }
                }

                catalog.Remove(deleted);

                // Thumbnails are named "{claimNumber}/{uploadId}": keep those of uploads still in the catalog. A function
                // still processing a deleted photo discards the thumbnail it writes (see ClaimPhotoProcessor).
                var thumbnails = blobs.GetBlobContainerClient(ClaimPhotoStorage.ThumbnailsContainer);
                await foreach (var thumbnail in thumbnails.GetBlobsAsync(cancellationToken: cancellationToken))
                {
                    if (!catalog.ContainsUpload(Path.GetFileName(thumbnail.Name)))
                    {
                        await thumbnails.DeleteBlobIfExistsAsync(thumbnail.Name, cancellationToken: cancellationToken);
                    }
                }

                logger.PhotosCleared(deleted.Count);
                return TypedResults.Ok(new ClearPhotosResult(deleted.Count));
            })
            .WithName("DeleteAllPhotos")
            .WithSummary("Delete all claim photos")
            .WithDescription("Development only. Deletes every photo and thumbnail so the intake page starts empty.");

        return app;
    }

    // Returns null when the blob doesn't exist.
    private static async Task<FileStreamHttpResult?> StreamBlobAsync(BlobClient blob, CancellationToken cancellationToken)
    {
        try
        {
            var download = (await blob.DownloadStreamingAsync(cancellationToken: cancellationToken)).Value;

            return TypedResults.Stream(download.Content, download.Details.ContentType,
                lastModified: download.Details.LastModified,
                entityTag: new EntityTagHeaderValue(download.Details.ETag.ToString("H")));
        }
        catch (RequestFailedException ex) when (ex.Status == StatusCodes.Status404NotFound)
        {
            return null;
        }
    }

    private static ProblemHttpResult ClaimNotFound(string claimNumber) =>
        TypedResults.Problem(title: "Claim not found", detail: $"There's no open claim '{claimNumber}'.", statusCode: StatusCodes.Status404NotFound);
}
