# ASP.NET Core Minimal API + PostgreSQL + Vite

**Contoso Service Desk**, an IT help-desk request queue built with a C# Minimal API, Entity Framework Core, PostgreSQL, and a React + TypeScript frontend. Employees raise requests for hardware, software, access and network problems. Agents pick them up and resolve them against a priority-based SLA (Critical 4 h, High 8 h, Medium 24 h, Low 72 h). Resolving a request nobody has picked up is rejected with `409 Conflict`.

One click in the browser becomes one trace: the React app's span, its `fetch`, the API's server span, `servicedesk.*` domain spans, and the PostgreSQL commands EF Core runs. The `Contoso.ServiceDesk` meter and `[LoggerMessage]` structured logs land in the Aspire dashboard next to it, and the API is documented with OpenAPI and Scalar.

![Contoso Service Desk request queue with critical, high, medium and low priority requests, each showing its assignee and SLA status (overdue, due soon or due later), next to the Raise a request form (light theme)](./images/vite-csharp-postgres-app-light.png#gh-light-mode-only)
![Contoso Service Desk request queue with critical, high, medium and low priority requests, each showing its assignee and SLA status (overdue, due soon or due later), next to the Raise a request form (dark theme)](./images/vite-csharp-postgres-app-dark.png#gh-dark-mode-only)

## Architecture

**Run Mode:**
```mermaid
flowchart LR
    Browser --> Vite[Vite Dev Server<br/>HMR enabled]
    Vite -->|Proxy /api| API[Minimal API]
    API --> PostgreSQL
    Vite -.->|Proxy POST /otlp/v1/traces| Dashboard[Aspire Dashboard]
    API -.->|OTLP| Dashboard
```

**Publish Mode:**
```mermaid
flowchart LR
    Browser --> API[Minimal API serving<br/>Vite build output<br/>'npm run build']
    API --> PostgreSQL
```

## What This Demonstrates

- **File-based C# API**: `api/Program.cs` declares its packages and includes the supporting source files with `#:include`, without a `.csproj`. The AppHost remains file-based TypeScript (`apphost.mts`).
- **addDotnetProject**: ASP.NET Core Minimal API with EF Core, `TypedResults`, optimistic concurrency on PostgreSQL's `xmin` row version (the UI sends back the `version` it shows, so a stale **Pick up** gets `409 Conflict` instead of taking a request another agent already has), and RFC 9457 problem details for 400, 404 and 409
- **addViteApp + withOtlpExporter(HttpProtobuf)**: React + TypeScript frontend with browser telemetry (document load, fetch, and UI action spans)
- **addPostgres**: PostgreSQL database with pgAdmin and a persistent data volume
- **AddNpgsqlDbContext**: Connection string injection, health check, retries, and Npgsql traces and metrics
- **withUrl / withHttpCommand**: "API reference (Scalar)" and "OpenAPI JSON" links, plus "Seed sample data" and "Simulate traffic" buttons on the API resource
- **ActivitySource, Meter and [LoggerMessage]**: `servicedesk.*` domain spans, the `Contoso.ServiceDesk` meter, and structured logs correlated with traces
- **publishWithContainerFiles**: Frontend embedded in the API's wwwroot for publish mode
- **waitFor**: PostgreSQL starts before the API, and the API before the frontend

## Running

Requires the .NET 11 SDK (for `#:include`; the API targets .NET 10), the .NET 10 SDK or the .NET 10 runtime plus the ASP.NET Core 10 runtime, the Aspire CLI, Node.js, and a Docker-compatible container runtime. Run from this sample directory:

```bash
aspire run
```

Open **Service desk UI** on the `frontend` resource. If the queue is empty, choose **Seed sample data** on the `api` resource. Requests are kept in the PostgreSQL data volume between runs.

## What to explore in the Aspire dashboard

- **Resources and commands**: the `api` resource links to **API reference (Scalar)** and **OpenAPI JSON**. Its actions include **Seed sample data** (replace the queue with 17 realistic requests, some overdue and some recently resolved) and **Simulate traffic** (employees raise requests, agents pick up and resolve the most urgent ones, and one invalid move is rejected). Both return a JSON summary of the queue. The `postgres` resource links to pgAdmin.

  ![Aspire dashboard resources page with the api actions menu open, showing the Seed sample data and Simulate traffic commands next to the healthy api, frontend, postgres and servicedesk resources (light theme)](./images/vite-csharp-postgres-dashboard-resources-light.png#gh-light-mode-only)
  ![Aspire dashboard resources page with the api actions menu open, showing the Seed sample data and Simulate traffic commands next to the healthy api, frontend, postgres and servicedesk resources (dark theme)](./images/vite-csharp-postgres-dashboard-resources-dark.png#gh-dark-mode-only)

- **Traces**: click **Pick up**, **Resolve** or **Reopen** on a request. The trace starts in the `frontend` (browser) with a `resolve request` span and its `PATCH` fetch, then crosses into the API's `PATCH /api/requests/{id:int}` span, the `servicedesk.update_request` and `servicedesk.transition` domain spans, and the `postgresql` spans for the `SELECT` and `UPDATE`. The follow-up `GET /api/queue/summary` joins the same trace. Domain spans carry `servicedesk.request.id`, `servicedesk.request.priority`, `servicedesk.transition.from`/`to`, `servicedesk.request.resolution_hours` and `servicedesk.sla.outcome`, with `request.status_changed`, `request.assigned`, `request.sla_breached`, `request.reopened` and `transition.rejected` events. Page loads appear as `documentLoad` traces.

  ![Aspire dashboard trace that starts with the browser's resolve request span and crosses the fetch, the API's PATCH span and the servicedesk.update_request and servicedesk.transition spans into PostgreSQL, with the transition span open to show its SLA attributes and request.sla_breached event (light theme)](./images/vite-csharp-postgres-trace-light.png#gh-light-mode-only)
  ![Aspire dashboard trace that starts with the browser's resolve request span and crosses the fetch, the API's PATCH span and the servicedesk.update_request and servicedesk.transition spans into PostgreSQL, with the transition span open to show its SLA attributes and request.sla_breached event (dark theme)](./images/vite-csharp-postgres-trace-dark.png#gh-dark-mode-only)

- **Metrics**: the `Contoso.ServiceDesk` meter on the `api` resource publishes:
  - `servicedesk.requests.created`: requests raised, by `servicedesk.request.category` and `servicedesk.request.priority`
  - `servicedesk.request.transitions`: status changes, by `servicedesk.transition.from`, `servicedesk.transition.to` and `servicedesk.transition.outcome` (`accepted` or `rejected`)
  - `servicedesk.request.resolution_time`: histogram of hours from raised to resolved, by priority and `servicedesk.sla.outcome` (`met` or `breached`)
  - `servicedesk.requests.open`: up-down counter of open requests, by priority

  The `Npgsql` meter adds connection pool and command metrics.

  ![Aspire dashboard metrics page for the Contoso.ServiceDesk meter, charting servicedesk.request.resolution_time percentiles with exemplar points while simulated traffic resolves requests (light theme)](./images/vite-csharp-postgres-metrics-light.png#gh-light-mode-only)
  ![Aspire dashboard metrics page for the Contoso.ServiceDesk meter, charting servicedesk.request.resolution_time percentiles with exemplar points while simulated traffic resolves requests (dark theme)](./images/vite-csharp-postgres-metrics-dark.png#gh-dark-mode-only)

- **Structured logs**: `[LoggerMessage]` logs (`api/Log.cs`) such as `Request SR-1042 'Laptop battery drains in under two hours' raised by Hannah Lee (High Hardware, …)`, `Request SR-1042 picked up by Kenji Watanabe after 2.4 h in the queue`, a warning when a request is resolved past its SLA, and a warning for each rejected move. Fields such as `ServiceRequestId`, `Priority`, `Category`, `AssignedTo`, `ResolutionHours`, `OverdueHours`, `FromStatus` and `ToStatus` become log attributes, and each entry links to its trace.

  ![Aspire dashboard structured logs for the api, with requests raised, picked up and resolved, and a resolved-past-SLA warning open to show its Priority, ResolutionHours and OverdueHours attributes and trace link (light theme)](./images/vite-csharp-postgres-logs-light.png#gh-light-mode-only)
  ![Aspire dashboard structured logs for the api, with requests raised, picked up and resolved, and a resolved-past-SLA warning open to show its Priority, ResolutionHours and OverdueHours attributes and trace link (dark theme)](./images/vite-csharp-postgres-logs-dark.png#gh-dark-mode-only)

- **API reference**: open **API reference (Scalar)** on the `api` resource. Every operation has a summary, a description, typed request and response schemas with examples, and `application/problem+json` examples for 400, 404 and 409. The raw document is at `/openapi/v1.json`.

  ![Scalar API reference for the Contoso Service Desk API open on Update or move a service request, showing the UpdateServiceRequest body and the 409 Conflict problem details example (light theme)](./images/vite-csharp-postgres-scalar-light.png#gh-light-mode-only)
  ![Scalar API reference for the Contoso Service Desk API open on Update or move a service request, showing the UpdateServiceRequest body and the 409 Conflict problem details example (dark theme)](./images/vite-csharp-postgres-scalar-dark.png#gh-dark-mode-only)

### Browser telemetry

In run mode the Vite resource receives the dashboard's OTLP/HTTP endpoint (`ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL` in `aspire.config.json`) and API key. The browser posts spans to the same-origin `/otlp/v1/traces` path, and the Vite dev server relays only those requests to the dashboard, adding the API key server-side (see `frontend/vite.config.ts`). Because `/api` is also same-origin, the fetch instrumentation adds `traceparent` without any CORS configuration. Browser telemetry is disabled in the published static build.

## Commands

```bash
aspire run      # Run locally
aspire deploy   # Deploy to Docker Compose
aspire do docker-compose-down-dc  # Teardown deployment
```

## Key Aspire Patterns

**Container Files Publishing** - Frontend embedded in API's wwwroot:
```ts
const postgres = await builder.addPostgres("postgres")
    .withDataVolume()
    .withLifetime(ContainerLifetime.Persistent)
    .withPgAdmin({
        configureContainer: async (pgAdmin) =>
        {
            await pgAdmin.withLifetime(ContainerLifetime.Persistent);
        }
    });

const db = await postgres.addDatabase("servicedesk");

const api = await builder.addDotnetProject("api", "./api/Program.cs", { launchProfileName: "https" })
    .withHttpHealthCheck({ path: "/health" })
    .withExternalHttpEndpoints()
    .waitFor(db)
    .withReference(db);

const frontend = await builder.addViteApp("frontend", "./frontend")
    .withReference(api)
    .waitFor(api)
    .withOtlpExporter({ protocol: OtlpProtocol.HttpProtobuf })
    .withUrl("", { displayText: "Service desk UI" });

await api.publishWithContainerFiles(frontend, "wwwroot");
```

**Dashboard links and commands** - Dev-only buttons on the API resource:
```ts
const apiEndpoint = await api.getEndpoint("https");
await api
    .withUrl(refExpr`${apiEndpoint}/scalar`, { displayText: "API reference (Scalar)" })
    .withHttpCommand("/api/demo/simulate", "Simulate traffic", {
        methodName: "POST",
        iconName: "ArrowSync",
        resultMode: HttpCommandResultMode.Json,
    });
```

**EF Core Integration** - Automatic connection string injection, plus Npgsql traces and metrics:
```csharp
builder.AddNpgsqlDbContext<ServiceDeskDbContext>("servicedesk");
```

**Domain telemetry** - One `ActivitySource` and `Meter`, registered with a `Contoso.*` wildcard in `Extensions.cs`:
```csharp
using var activity = ServiceDeskTelemetry.ActivitySource.StartActivity("servicedesk.transition");
// ... change the status and SaveChangesAsync(), so the SQL spans nest under this span
telemetry.RequestResolved(request.Priority, hours, slaMet);
logger.RequestResolvedLate(request.Id, request.AssignedTo, hoursOpen, overdueHours, request.Priority);
```

**Static File Serving** - API serves embedded frontend in publish mode:
```csharp
app.UseFileServer(); // Serves wwwroot/index.html and assets
```

## Security considerations

This sample is built to run and inspect locally. The API checks its input at the boundary: titles are limited to 200 characters and names to 80, both on one line without control characters; categories, priorities and statuses are accepted by name only in request bodies (the `status` and `priority` query filters on `GET /api/requests` also accept numbers); and `GET /api/requests` returns at most 100 requests per page (50 by default). The following are known limitations to address before you deploy it:

- **Public, unauthenticated API.** Every `/api/requests` and `/api/queue` endpoint works without signing in, and `withExternalHttpEndpoints()` makes the API reachable from outside once deployed (for example with `aspire deploy` to Docker Compose), so anyone who can reach it can read, change or delete every request. There's no authorization or rate limiting. Before deploying, add authentication and authorization and per-client [rate limiting](https://learn.microsoft.com/aspnet/core/performance/rate-limit), or keep the API internal.
- **Development-only demo endpoints and commands.** `POST /api/demo/seed` (replaces every request in the queue) and `POST /api/demo/simulate` back the **Seed sample data** and **Simulate traffic** commands. They're mapped only when `ASPNETCORE_ENVIRONMENT` is `Development`, which the API's launch profile sets in run mode. They have no authentication or antiforgery protection, take no request body, and listen on a fixed local port (`https://localhost:7234`), so another page open in your browser could call them unless the browser blocks requests to local addresses. Treat local data as disposable, and never deploy with the Development environment.
- **API reference and health checks are Development-only.** `/scalar`, `/openapi/v1.json`, `/health` and `/alive` are mapped only in the Development environment, so the dashboard links return `404` elsewhere. If you need them in a deployed environment, serve them behind authentication (see [health checks in Aspire](https://aka.ms/dotnet/aspire/healthchecks)).
- **Names and request titles are recorded in telemetry.** Structured logs record request titles and the people who raise and work on requests (`RequestedBy`, `AssignedTo`) at `Information` level, and the domain spans carry `servicedesk.request.assignee`. Treat them as personal data: before deploying, remove or redact them from logs and spans (or lower the log level), and set retention and access for your telemetry backend.
- **The browser telemetry relay is for local development only.** With `aspire run`, the Vite dev server holds the dashboard's OTLP API key and adds it to the browser trace exports it relays. The dev server listens on `localhost` only; don't expose it to other machines (for example with `--host`), and don't reuse this relay in production. Send browser telemetry to an authenticated collector instead.
- **pgAdmin and the PostgreSQL data volume are local tooling.** pgAdmin and the persistent `postgres` container and data volume are there for local development, and the volume keeps every request (including names) between runs. Don't add pgAdmin to a deployment, and delete the volume to clear local data.
- **No response hardening in publish mode.** The published API also serves the React app from `wwwroot`, without a Content Security Policy, HSTS, `X-Content-Type-Options` or `frame-ancestors`, and without [antiforgery](https://learn.microsoft.com/aspnet/core/security/anti-request-forgery) protection. Before exposing it publicly, add these headers, HTTPS redirection, and antiforgery if you add cookie-based sign-in.

For production deployments, review the [ASP.NET Core security overview](https://learn.microsoft.com/aspnet/core/security/), keep request validation in place using [ASP.NET Core minimal API parameter validation](https://learn.microsoft.com/aspnet/core/fundamentals/minimal-apis/parameter-binding?view=aspnetcore-10.0#parameter-validation), and evaluate the [OWASP API Security Top 10](https://owasp.org/API-Security/editions/2023/en/0x11-t10/).
