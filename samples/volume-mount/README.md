# Persistent Volume

This sample shows how to keep container data across restarts in Aspire by giving each container a Docker **data volume**. The app is **FieldCheck**, a small equipment-inspection tracker for facilities teams:

- Inspection records (asset, site, inspector, outcome, findings) are stored in **SQL Server**. `WithDataVolume()` mounts a named volume at `/var/opt/mssql`, so the database files live outside the container.
- Photos and documents attached to an inspection are stored in **Azure Blob Storage**. Locally that's the Azurite emulator, and its data volume (mounted at `/data`) keeps the uploaded blobs.

Stop the app, restart the `sqlserver` container, or delete and re-create it, and your inspections and their attachments are still there. The same `WithDataVolume()` pattern works for other containers too, such as PostgreSQL and Redis.

![FieldCheck home page showing SQL Server and Blob Storage volume cards and a grid of inspections with nameplate photos (light theme)](./images/volume-mount-app-light.png#gh-light-mode-only)
![FieldCheck home page showing SQL Server and Blob Storage volume cards and a grid of inspections with nameplate photos (dark theme)](./images/volume-mount-app-dark.png#gh-dark-mode-only)

The sample contains:

- **VolumeMount.AppHost/apphost.cs**: a file-based Aspire AppHost. It defines SQL Server and Azure Storage with data volumes, plus the dashboard commands and URLs. Its assembly name, user-secrets ID, and directory are unchanged so existing local configuration and volume identities are preserved.
- **VolumeMount.BlazorWeb**: a Blazor (static SSR) app and minimal API for recording and browsing inspections. It has OpenAPI and a Scalar API reference in Development.
- **VolumeMount.Data**: the Entity Framework Core model (`Inspection`, `InspectionAttachment`) and migrations.
- **VolumeMount.MigrationService/Program.cs**: a file-based worker that applies pending migrations before the web app starts. It includes `InspectionDbInitializer.cs` and references the shared projects with `#:include` and `#:project` directives.
- **VolumeMount.ServiceDefaults**: shared OpenTelemetry, health check, and resilience defaults.

The Blazor app stays project-based for Razor compilation and static web assets. The data and service-defaults libraries remain shared projects. `VolumeMount.slnx` contains those projects and links to the file-based apps; the AppHost builds and starts the worker by its `.cs` path.

## Pre-requisites

- [Aspire development environment](https://aspire.dev/get-started/prerequisites/)
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) (for `#:include` support), plus the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), or the .NET 10 runtime plus the ASP.NET Core 10 runtime (the apps target `net10.0`)

## Running the app

1. If using the Aspire CLI, run `aspire run` from this directory.

   If using VS Code, open this directory as a workspace and launch `VolumeMount.AppHost/apphost.cs` with the Aspire extension.

   The solution file `VolumeMount.slnx` still opens the shared and Blazor projects in Visual Studio. Start the file-based AppHost with the Aspire CLI; file-based resources do not get IDE-managed debugging in Visual Studio.

   If using the .NET CLI, run `dotnet run apphost.cs` from the `VolumeMount.AppHost` directory.

1. In the Aspire dashboard, open the **blazorweb** resource's actions menu and run **Seed sample data**. It creates a week of inspections across several sites, each with a nameplate photo and a CSV of readings. Assets that already have an inspection are skipped, so running it again, or retrying after an error, doesn't add duplicates. Only one seed runs at a time: if you retry while the first one is still running, the retry is rejected with a 409 instead of seeding the same assets twice. You can also click **Seed sample data** on the app's empty home page.

1. Open **Inspections app (https)** from the dashboard. Pick **New inspection** to record your own visit and attach photos or documents. The record goes to SQL Server and the files go to Blob Storage, all in one traced operation.

   ![Inspection detail page with the inspector, findings, SQL table, and attachments stored in Blob Storage (light theme)](./images/volume-mount-app-detail-light.png#gh-light-mode-only)
   ![Inspection detail page with the inspector, findings, SQL table, and attachments stored in Blob Storage (dark theme)](./images/volume-mount-app-detail-dark.png#gh-dark-mode-only)

### Prove the data persists

1. Note the inspection count and the **Server started** time on the SQL Server card on the home page. You can also run **Check persisted data** from the **blazorweb** actions menu, which returns the counts and `sqlServerStartedAt` as JSON.
1. In the dashboard, restart the **sqlserver** resource with **Restart** in its actions menu. Aspire re-creates the container and mounts the same volume.
1. Refresh the app or run **Check persisted data** again. **Server started** has changed, but every inspection and attachment is still there. Attachments are served with `Cache-Control: no-store`, so the photos you see were read from Blob Storage, not from the browser cache.
1. Stop the whole app and run it again. The data is still there, including the blobs in Azurite.

The named volumes are visible from the Docker CLI:

```shell
> docker volume ls -f name=volumemount
DRIVER    VOLUME NAME
local     volumemount.apphost-a06e86665e-sqlserver-data
local     volumemount.apphost-a06e86665e-storage-data
```

To start from scratch, stop the app, remove the `sqlserver-*` container (it uses a persistent lifetime), and then run `docker volume rm` on both volumes.

## What to explore in the Aspire dashboard

### Resources and commands

- **sqlserver** (SQL Server, persistent lifetime) with the **sqldb** database, and **storage** (the Azurite emulator) with the **storage-blobs** service and the **attachments** blob container (`inspection-attachments`).
- The **blazorweb** actions menu has two commands:
  - **Seed sample data** (`POST /api/dev/seed`, highlighted).
  - **Check persisted data** (`GET /api/storage/status`).

  Both show their JSON result in the dashboard.
- The **blazorweb** URLs include **API reference (Scalar)**. The resource details also list **OpenAPI JSON**.

![Aspire dashboard resources with the blazorweb actions menu open on Seed sample data and Check persisted data (light theme)](./images/volume-mount-dashboard-resources-light.png#gh-light-mode-only)
![Aspire dashboard resources with the blazorweb actions menu open on Seed sample data and Check persisted data (dark theme)](./images/volume-mount-dashboard-resources-dark.png#gh-dark-mode-only)

Select **sqlserver** to open its details. The **Volumes** card shows the `volumemount.apphost-…-sqlserver-data` volume mounted at `/var/opt/mssql`. **Container lifetime** is **Persistent**. **storage** shows its own volume mounted at `/data` in the same place.

![sqlserver resource details with the Volumes card showing the data volume mounted at /var/opt/mssql (light theme)](./images/volume-mount-dashboard-volume-light.png#gh-light-mode-only)
![sqlserver resource details with the Volumes card showing the data volume mounted at /var/opt/mssql (dark theme)](./images/volume-mount-dashboard-volume-dark.png#gh-dark-mode-only)

### Traces

Recording an inspection creates an `inspection.create` span from the `VolumeMount.Inspections` activity source. Under it are a `BlobClient.Upload` span (and its HTTP `PUT` to **storage**) for each attachment, followed by the `INSERT` statements against **sqldb**. The span carries the `inspection.asset_tag`, `inspection.site`, `inspection.outcome`, `inspection.source` (`ui`, `api`, or `seed`), `inspection.attachment.count`, and `inspection.id` attributes, plus `attachment.uploaded` and `inspection.saved` events. If the database save fails, the uploaded blobs are deleted so nothing is left orphaned. A save can also commit and still throw (for example, when the connection drops before SQL Server acknowledges the commit), so the blobs are deleted only after a fresh query finds no attachment rows for them; if the query can't confirm that, they're kept and a warning is logged. The request still fails in that case, so a client that retries it can record the inspection twice; add an idempotency key if your clients retry automatically.

![Trace for a new inspection: inspection.create spanning two Blob Storage uploads and the SQL Server inserts, with the span attributes (light theme)](./images/volume-mount-trace-light.png#gh-light-mode-only)
![Trace for a new inspection: inspection.create spanning two Blob Storage uploads and the SQL Server inserts, with the span attributes (dark theme)](./images/volume-mount-trace-dark.png#gh-dark-mode-only)

The migration service emits a `Migrating database` span with the number of migrations applied and the number of inspections already on the volume.

### Metrics

On the **blazorweb** resource, the `VolumeMount.Inspections` meter has these instruments:

| Instrument | Type | Tags |
| --- | --- | --- |
| `inspections.records.created` | Counter | `inspection.outcome`, `inspection.source` |
| `inspections.attachment.size` | Histogram (bytes) | `attachment.kind` (`image`, `document`) |
| `inspections.attachment.uploads.failed` | Counter | `attachment.kind`, `error.type` |
| `inspections.attachment.uploads.active` | UpDownCounter | |

![inspections.attachment.size histogram for blazorweb with P50, P90, and P99 lines and exemplars (light theme)](./images/volume-mount-metrics-light.png#gh-light-mode-only)
![inspections.attachment.size histogram for blazorweb with P50, P90, and P99 lines and exemplars (dark theme)](./images/volume-mount-metrics-dark.png#gh-dark-mode-only)

### Structured logs

The logs come from `[LoggerMessage]` source-generated methods, so each value is a structured field you can filter on:

- `Inspection {InspectionReference} saved for {AssetTag} at {Site}: {Outcome} with {AttachmentCount} attachments`
- `Uploaded {FileName} to blob {BlobName} ({SizeBytes} bytes)` (Debug) and `Failed to upload {FileName} to blob {BlobName}`
- `Storage status: {InspectionCount} inspections in SQL Server (started {SqlServerStartedAt}), {BlobCount} blobs in {BlobContainer}`
- From **migration**: `Applied {MigrationCount} pending migrations; {InspectionCount} inspections already persisted on the data volume`

### API reference

Open **API reference (Scalar)** from the **blazorweb** URLs. The API includes:

- `GET /api/inspections` and `GET /api/inspections/{id}`
- `POST /api/inspections` (multipart form with attachments)
- `GET /api/attachments/{id}/content`
- `GET /api/storage/status`
- `POST /api/dev/seed` (Development only)

Every endpoint has a summary, description, and typed responses.

![Scalar API reference showing the Record an inspection multipart operation with its schema and a curl example (light theme)](./images/volume-mount-scalar-light.png#gh-light-mode-only)
![Scalar API reference showing the Record an inspection multipart operation with its schema and a curl example (dark theme)](./images/volume-mount-scalar-dark.png#gh-dark-mode-only)

## Security considerations

This sample is meant to run locally. These are its known limitations and what to change before you deploy something based on it:

- **No authentication, authorization, or rate limiting.** Anyone who can reach the app can list, create, and download every inspection and attachment, and inspection and attachment IDs are sequential. Each inspection can carry up to 60 MB of attachments, and nothing limits how often a client submits one. Before deploying, add authentication (for example Microsoft Entra ID), require authorization on the pages and the `/api` group, check that the caller may see an attachment's inspection before serving it, and add rate limiting. `blazorweb` isn't marked `WithExternalHttpEndpoints()`, so Azure Container Apps gives it internal-only ingress; keep it that way until it has authentication.
- **No antiforgery tokens on the API.** The `/api` group turns antiforgery off so curl and the dashboard commands can call it, so while the sample runs, any web page open in your browser can post to `POST /api/inspections` (and `POST /api/dev/seed` in Development) and add records. If you add cookie authentication, turn antiforgery back on for `/api` or accept only bearer tokens.
- **Uploaded files are untrusted.** The type check uses the content type the client declares (the file's bytes aren't inspected), and SVG images are allowed. Downloads are sent with `Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; sandbox` and `X-Content-Type-Options: nosniff`, so scripts in an SVG don't run; keep those headers if you change the endpoint. Before accepting files from untrusted users, check file signatures, drop SVG or serve attachments from a separate domain, and add malware scanning (for example Microsoft Defender for Storage).
- **Storage details are shown in every environment.** `GET /api/storage/status` (the **Check persisted data** command) and the storage cards on the home page show the database file path, when SQL Server started, and the blob container name, and every call lists the whole blob container. Remove them, or map them only in Development or behind authentication, before deploying.
- **The app connects as `sa`.** The SQL Server start time comes from `sys.dm_os_sys_info`, which needs the `VIEW SERVER STATE` permission; it only works because the app and the migration worker use the `sa` login that Aspire creates for the container. In a deployment, use least-privilege logins without server-level permissions, or Azure SQL with managed identity.
- **Local-only credentials.** The generated `sa` password is stored in the AppHost's user secrets, and Azurite uses its well-known development account key. Use managed services with their own credentials or managed identity when you deploy.
- **Data outlives the app.** The `sqlserver` container has a persistent lifetime and keeps running after the AppHost stops, and both data volumes keep the inspections (including inspector names) and attachments until you delete them. Remove the container and volumes when you're done, as described in [Prove the data persists](#prove-the-data-persists).
- **Development-only endpoints.** `POST /api/dev/seed` (the **Seed sample data** command), `/openapi/v1.json`, `/scalar`, `/health`, and `/alive` are mapped only in the Development environment. Never deploy the app with `ASPNETCORE_ENVIRONMENT=Development`; if you need the API reference or health endpoints elsewhere, put them behind authentication. The seed allows one run at a time with an in-process lock, which only covers a single `blazorweb` instance; if you run several replicas, guard seeding in the database instead (for example with an application lock or a unique key on seeded rows).
