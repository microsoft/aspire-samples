# Claim Photo Intake with Azure Functions

![Contoso Insurance claim photo intake page with eight damage photos across three claims, one flagged for a retake (light theme)](./images/aspire-with-azure-functions-app-light.png#gh-light-mode-only)
![Contoso Insurance claim photo intake page with eight damage photos across three claims, one flagged for a retake (dark theme)](./images/aspire-with-azure-functions-app-dark.png#gh-dark-mode-only)

**Contoso Insurance** adjusters and policyholders attach damage photos to open claims: a rear-end collision, a kitchen water leak and a hail-damaged roof. Each photo is stored in Azure Blob Storage, where a blob-triggered Azure Function checks that it's sharp enough to assess (adjusters need at least 720p), renders a thumbnail, and queues the result back to the intake page, which updates live. Photos below the minimum resolution are flagged **Retake requested**.

The app consists of two services:

- **ImageGallery.FrontEnd**: A Blazor app and minimal API for claim photo intake. It uploads photos to the `claim-photos` blob container, reads the function's results from the `thumbnail-queue` queue, and serves photos and thumbnails. It ships light and dark themes that follow `prefers-color-scheme`.
- **ImageGallery.Functions**: An Azure Functions (isolated worker) app. Its `ProcessClaimPhoto` function is triggered by every new blob in `claim-photos` using a Functions Blob Trigger. It checks the photo's resolution, saves a 480 px thumbnail and its verdict to the `thumbnails` container, and sends the result to `thumbnail-queue`.

The app also includes a class library project, **ImageGallery.Shared**, with the storage layout and result message both services use, a class library project, **ImageGallery.ServiceDefaults**, that contains the service defaults used by the service projects, and the **ImageGallery.AppHost** Aspire App Host project. Locally, Aspire runs Azure Storage in the Azurite emulator and the function in the Azure Functions Core Tools; the App Host also targets Azure Container Apps for deployment.

One upload produces **one distributed trace** across the front end, the blob write, the function's processing and thumbnail write, and the front end handling the function's result. Blob triggers have no message headers, so the front end stores the W3C `traceparent` in the blob's metadata and the function continues that trace. The function then puts its own trace context in the result message.

## Pre-requisites

- [Aspire development environment](https://aspire.dev/get-started/prerequisites/)
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
- [Azure Functions Core Tools v4](https://learn.microsoft.com/azure/azure-functions/functions-run-local?tabs=windows%2Cisolated-process%2Cnode-v4%2Cpython-v2%2Chttp-trigger%2Ccontainer-apps&pivots=programming-language-csharp) (`func` on your `PATH`)
- A trusted ASP.NET Core development certificate (`dotnet dev-certs https --trust`) for the local Azure Functions HTTPS endpoint
- A container runtime such as Docker Desktop, for the Azurite storage emulator

## Running the app

If using the Aspire CLI, run `aspire run` from this directory.

If using VS Code, open this directory as a workspace and launch the `ImageGallery.AppHost` project using either the Aspire or C# debuggers.

If using Visual Studio, open the solution file `ImageGallery.slnx` and launch/debug the `ImageGallery.AppHost` project.

If using the .NET CLI, run `dotnet run` from the `ImageGallery.AppHost` directory.

Open **Claim photo intake** from the dashboard, then run **Upload sample photos** on the `frontend` resource to attach eight damage photos (bundled in `ImageGallery.FrontEnd/SamplePhotos`) to the three open claims. You can also pick a claim and add your own JPEG, PNG or WebP photos.

## What to explore in the Aspire dashboard

### Resources and commands

![Aspire dashboard resources page with the frontend actions menu open and the Upload sample photos command's description shown (light theme)](./images/aspire-with-azure-functions-dashboard-resources-light.png#gh-light-mode-only)
![Aspire dashboard resources page with the frontend actions menu open and the Upload sample photos command's description shown (dark theme)](./images/aspire-with-azure-functions-dashboard-resources-dark.png#gh-dark-mode-only)

- **frontend** links to **Claim photo intake** and **API reference (Scalar)**; the **OpenAPI JSON** link is on its details page. It waits for **functions**, which waits for **storage** (Azurite) with its `blobs` and `queues` children.
- **Upload sample photos** (highlighted on the `frontend` row) calls the development-only `POST /api/operations/sample-photos`. Each photo goes through the same pipeline as a browser upload, so the intake page, traces and metrics fill up within seconds. Run it again to reprocess the same photos.
- **Delete all photos** asks for confirmation, then calls `DELETE /api/operations/photos` so the intake page starts empty.

### Traces

![Aspire dashboard trace of one claim photo upload spanning frontend, storage and functions, with the function's ProcessClaimPhoto span selected and its faas and claims attributes, including the upload ID, shown (light theme)](./images/aspire-with-azure-functions-trace-light.png#gh-light-mode-only)
![Aspire dashboard trace of one claim photo upload spanning frontend, storage and functions, with the function's ProcessClaimPhoto span selected and its faas and claims attributes, including the upload ID, shown (dark theme)](./images/aspire-with-azure-functions-trace-dark.png#gh-dark-mode-only)

Upload a photo (or call `POST /api/claims/{claimNumber}/photos`) and open its trace to follow it end to end:

- **frontend**: `POST /api/claims/{claimNumber}/photos` → `upload claim photo` (producer span with `claims.claim.number`, `claims.photo.name`, `claims.photo.upload_id`, `claims.photo.size`, `claims.photo.format` and a `photo.stored` event) → `BlobClient.Upload`. Browser uploads have no `POST` span; they start at the Blazor circuit's `ComponentHub/BeginInvokeDotNetFromJS` span, with `upload claim photo` under it (photos chosen together share that trace).
- **functions**: `ProcessClaimPhoto` (consumer span parented on the upload through the `traceparent` blob metadata, with the [FaaS semantic conventions](https://opentelemetry.io/docs/specs/semconv/faas/) `faas.trigger`, `faas.invocation_id`, `faas.document.collection` and `faas.document.name`) → `BlobBaseClient.DownloadContent` → `render thumbnail` (source and thumbnail dimensions plus `image.decoded` and `thumbnail.encoded` events) → `BlobClient.Upload` of the thumbnail → `BlobBaseClient.GetProperties` (checks the photo still belongs to this upload) → `QueueClient.SendMessage`. Low-resolution photos get a `photo.retake_requested` event; an invocation for a photo that was replaced or deleted meanwhile records `upload.superseded` and stops.
- **frontend**: `process thumbnail-queue` (consumer span parented on the function's span through the result message, with `messaging.*` attributes and the photo's `claims.photo.turnaround_ms`, or a `result.ignored` event when the upload was replaced or deleted meanwhile) → `QueueClient.DeleteMessage`.
- The gap between `BlobClient.Upload` and `ProcessClaimPhoto` is the blob trigger's pickup time. The Functions host records its own `ProcessClaimPhoto` invocation span in a separate trace; the consumer span links to it.
- The front end polls the results queue every second; a custom sampler drops those idle root polling spans so the trace list only shows real work.

### Metrics

![Aspire dashboard metrics page charting claims.photo.processing.duration percentiles for the Contoso.PhotoProcessor meter (light theme)](./images/aspire-with-azure-functions-metrics-light.png#gh-light-mode-only)
![Aspire dashboard metrics page charting claims.photo.processing.duration percentiles for the Contoso.PhotoProcessor meter (dark theme)](./images/aspire-with-azure-functions-metrics-dark.png#gh-dark-mode-only)

| Meter | Instrument | Description |
| --- | --- | --- |
| `Contoso.ClaimIntake` | `claims.photos.uploaded` | Photos stored in Blob Storage, by `claims.photo.source` (`browser`, `api` or `sample`) and `claims.photo.format` |
| `Contoso.ClaimIntake` | `claims.photo.upload.size` | Histogram of accepted upload sizes, in bytes |
| `Contoso.ClaimIntake` | `claims.photos.rejected` | Uploads rejected before reaching storage, by `claims.rejection.reason` (`unknown_claim`, `empty`, `too_large`, `unsupported_type`) |
| `Contoso.ClaimIntake` | `claims.photos.backlog` | Up-down counter of uploaded photos still waiting for the function's result |
| `Contoso.ClaimIntake` | `claims.photo.turnaround` | Histogram of the time from upload to the function's result reaching the front end, including the blob trigger's pickup time, in seconds |
| `Contoso.ClaimIntake` | `claims.photos.retriggered` | Photos the blob trigger hadn't picked up after 30 seconds (see [Notes](#notes)) |
| `Contoso.PhotoProcessor` | `claims.photos.processed` | Photos checked and thumbnailed, by `claims.photo.quality` (`ok` or `low_resolution`) and `claims.photo.format` |
| `Contoso.PhotoProcessor` | `claims.photo.processing.duration` | Histogram of the time to download, check, resize and save a thumbnail and queue the result, in seconds |
| `Contoso.PhotoProcessor` | `claims.photos.failed` | Photos the function couldn't process, by `error.type` (`unreadable_image`, `storage_error`) |
| `Contoso.PhotoProcessor` | `claims.photos.processing.active` | Up-down counter of photos the function is processing right now |

Metric tags are bounded (sources, formats, reasons, qualities and error types). Claim numbers and file names only appear on spans and logs.

### Structured logs

![Aspire dashboard structured logs filtered to claim CLM-26-10533, showing upload, processing, retake and result entries from frontend and functions, with the retake warning's structured fields open (light theme)](./images/aspire-with-azure-functions-logs-light.png#gh-light-mode-only)
![Aspire dashboard structured logs filtered to claim CLM-26-10533, showing upload, processing, retake and result entries from frontend and functions, with the retake warning's structured fields open (dark theme)](./images/aspire-with-azure-functions-logs-dark.png#gh-dark-mode-only)

Both services log through source-generated `[LoggerMessage]` methods (`ImageGallery.FrontEnd/Log.cs` and `ImageGallery.Functions/Log.cs`), so fields such as `ClaimNumber`, `FileName`, `SizeBytes`, `Source`, `Width`, `Height`, `Quality`, `ElapsedMs`, `TurnaroundMs` and `MessageId` are filterable in **Structured logs**, and every entry links to its trace. Filter on `ClaimNumber` to see a claim's uploads, the function's results and the `Retake requested` warning side by side. The Functions host also forwards the worker's logs under the `Function.ProcessClaimPhoto.User` category, attached to the host's invocation trace.

### API reference (Scalar)

![Scalar API reference open on Upload a damage photo, showing the multipart body, the 202, 400, 404 and 413 responses and a typed example (light theme)](./images/aspire-with-azure-functions-scalar-light.png#gh-light-mode-only)
![Scalar API reference open on Upload a damage photo, showing the multipart body, the 202, 400, 404 and 413 responses and a typed example (dark theme)](./images/aspire-with-azure-functions-scalar-dark.png#gh-dark-mode-only)

Open **API reference (Scalar)** on the `frontend` resource (served at `/scalar` in Development; the raw document is at `/openapi/v1.json`). The "Contoso Claim Photo Intake API" document groups operations into **Claims**, **Photos** and **Operations** tags; every operation has a summary, a description, typed responses and [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem details:

| Method | Route | Description |
| --- | --- | --- |
| `GET` | `/api/claims` | List open claims with photo counts |
| `GET` | `/api/claims/{claimNumber}/photos` | List a claim's photos and their review status |
| `POST` | `/api/claims/{claimNumber}/photos` | Upload a damage photo (multipart, max 10 MB); `202` while the function processes it, `400`, `404` or `413` problem details otherwise |
| `GET` | `/api/claims/{claimNumber}/photos/{fileName}` | Download the original photo |
| `GET` | `/api/claims/{claimNumber}/photos/{fileName}/thumbnail` | Download the 480 px thumbnail (`404` until it's ready) |
| `POST` | `/api/operations/sample-photos` | Development only: upload the bundled sample photos |
| `DELETE` | `/api/operations/photos` | Development only: delete every photo and thumbnail |

## Notes

- Browser and API uploads get a unique blob name (for example `img-2041-3f9a1c2b.jpg`), so photos whose names look alike never overwrite each other; the page shows the original name. The bundled sample photos keep fixed names, so running **Upload sample photos** again replaces them.
- Every upload stores an `uploadid` in its blob metadata. The function names the thumbnail (and, for an unreadable photo, an empty blob carrying just the verdict) after it and returns it in the result message, so the front end applies each result only to the upload it belongs to, never serves a replaced photo's old thumbnail, and restores every verdict after a restart.
- The Functions Blob Trigger polls the container, so a photo usually takes a second or two to be picked up; in Azure, use the [Event Grid-based blob trigger](https://learn.microsoft.com/azure/azure-functions/functions-event-grid-blob-trigger) for lower latency at scale.
- The container scan in the current blob extension can skip a blob that's uploaded while a scan is running ([Azure/azure-sdk-for-net#62763](https://github.com/Azure/azure-sdk-for-net/issues/62763)). As a safety net, the front end rewrites the metadata of any photo still waiting after 30 seconds, which gives it a new ETag so the next scan picks it up, and counts it in `claims.photos.retriggered`. After three tries it marks the photo **Timed out** so it can be uploaded again; a result that arrives later still applies.

## Security considerations

This sample is built to run locally. Review these known limitations before you deploy it with `aspire deploy`:

- **No authentication or authorization.** The intake page and every `/api/claims` endpoint are open, and the App Host gives `frontend` external ingress (`WithExternalHttpEndpoints()`), so once deployed anyone can list the claims (including policyholder names), download every photo and upload new ones. Add authentication (for example Microsoft Entra ID) and per-claim authorization, or remove `WithExternalHttpEndpoints()`, before deploying.
- **Antiforgery is off for the upload API.** `POST /api/claims/{claimNumber}/photos` calls `DisableAntiforgery()` because it targets token-based API clients that don't send cookies. If you add cookie authentication, require bearer tokens on that endpoint or turn antiforgery back on.
- **Photos are stored and served as uploaded.** Originals keep their EXIF metadata, such as GPS location. The file type is checked by extension only, and files the function can't decode are marked **Unreadable** but kept and still downloadable. Before deploying, check file signatures on upload, strip EXIF data or serve only processed images, delete or quarantine unreadable files, and consider malware scanning such as [Microsoft Defender for Storage](https://learn.microsoft.com/azure/defender-for-cloud/defender-for-storage-introduction).
- **No rate limits or quotas.** Each upload can be up to 10 MB and there's no limit on how many a caller sends. Add [rate limiting](https://learn.microsoft.com/aspnet/core/performance/rate-limit) and [storage lifecycle management](https://learn.microsoft.com/azure/storage/blobs/lifecycle-management-overview) rules before exposing the app.
- **The function decodes untrusted images.** Images are capped at 50 megapixels, which still takes about 200 MB of memory per image. Size the Functions container for several at once, or lower the cap or limit concurrency with `extensions.blobs.maxDegreeOfParallelism` in `host.json`, and keep SkiaSharp up to date.
- **Development-only endpoints are unauthenticated.** **Upload sample photos**, **Delete all photos**, Scalar, the OpenAPI document and the developer exception page are only mapped when `ASPNETCORE_ENVIRONMENT` is `Development`. The operations have no antiforgery protection and the front end listens on fixed localhost ports, so another page open in your browser could call `POST /api/operations/sample-photos` while the app runs, unless the browser blocks requests to local addresses. Never run a deployment in the Development environment.
- **Callers' trace context is trusted.** The incoming W3C trace context is used as-is and copied into the blob metadata and the result message, so callers can choose trace IDs and sampling flags. Don't treat traces as an audit log; record uploads in an audit store if you need one.
