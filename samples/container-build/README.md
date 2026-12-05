# Working with container-built resources in an Aspire application

This sample demonstrates integrating applications into an Aspire app via Dockerfiles and container-based builds. This is especially helpful to integrate applications written in languages that Aspire does not have a native integration for, or to reduce the prerequisites required to run the application. You don't need Go installed: Docker builds the app.

![Aspire dashboard resources page with the ginapp container built from a Dockerfile, its Feature flags API, API reference and OpenAPI links, and the actions menu open on the highlighted Simulate traffic command (light theme)](./images/container-build-dashboard-resources-light.png#gh-light-mode-only)
![Aspire dashboard resources page with the ginapp container built from a Dockerfile, its Feature flags API, API reference and OpenAPI links, and the actions menu open on the highlighted Simulate traffic command (dark theme)](./images/container-build-dashboard-resources-dark.png#gh-dark-mode-only)

The sample integrates an app written using [Go](https://go.dev/) and the [Gin Web Framework](https://gin-gonic.com/) by using a [Dockerfile](./ginapp/Dockerfile):

- **ginapp**: The feature flag service behind the **Contoso Outfitters** storefront. It stores flags with variants, targeting rules, and percentage rollouts, and evaluates them for shoppers with [OpenFeature](https://openfeature.dev/)-style results (`variant`, `value`, and `reason`). It documents its API with OpenAPI and [Scalar](https://scalar.com/), and sends traces, metrics, and structured logs to the Aspire dashboard with OpenTelemetry (see [OTEL_README.md](./ginapp/OTEL_README.md)).

The AppHost ([apphost.cs](./apphost.cs)) is a file-based C# app. It models `ginapp` as a container resource built from a Dockerfile, passes the `goversion` parameter as the `GO_VERSION` build argument, and adds dashboard links and commands:

```csharp
ginapp = builder.AddDockerfile("ginapp", "./ginapp", "Dockerfile.dev")
    .WithBuildArg("GO_VERSION", goVersion)
    .WithBindMount("./ginapp", "/app");

ginapp
    .WithHttpEndpoint(targetPort: 5555, env: "PORT")
    .WithHttpHealthCheck("/health")
    .WithOtlpExporter()
    .WithDeveloperCertificateTrust(trust: true)
    .WithUrls(context =>
    {
        var endpoint = context.GetEndpoint("http");
        context.Urls.Add(new() { Url = "/scalar", DisplayText = "API reference (Scalar)", Endpoint = endpoint });
        context.Urls.Add(new() { Url = "/openapi.json", DisplayText = "OpenAPI JSON", Endpoint = endpoint });
    })
    .WithHttpCommand("/admin/simulate", "Simulate traffic", commandName: "simulate-traffic", commandOptions: new()
    {
        IconName = "Play",
        IsHighlighted = true,
        ResultMode = HttpCommandResultMode.Json
    });
```

## Development Features

This sample includes **hot reload** for local development! The Go application uses:

- **Bind mounts** - Your local source code is mounted directly into the container at `/app`
- **[Air](https://github.com/air-verse/air)** - A live reload tool for Go that watches for file changes and rebuilds automatically
- **Polling-based file watching** - Configured to work reliably with Docker bind mounts on Windows

When you edit a `.go` file, `openapi.json`, or `scalar.html` in the `ginapp` directory, Air automatically detects the change, rebuilds the Go binary, and restarts the app in just a few seconds—without rebuilding the entire container. Air sends `SIGINT` first and waits up to 12 seconds (`kill_delay` in [.air.toml](./ginapp/.air.toml)) for the app to exit, so the app can drain in-flight requests and flush its telemetry (at most 5 seconds each) before it restarts. This provides a much faster development feedback loop compared to full container rebuilds.

### How it works

- **Development mode** (default): Uses `Dockerfile.dev` with Air for hot reload
  - Source files are bind-mounted from your local machine
  - Changes to Go, JSON, and HTML files trigger automatic rebuilds
  - Go modules are downloaded into the image when it's built, so the container starts without fetching dependencies
  - The AppHost sets `FLAGS_ADMIN_ENABLED=true`, which enables the endpoints that change flags and the development-only admin endpoints behind the dashboard commands

- **Production mode** (`aspire publish`): Uses the standard `Dockerfile`
  - Multi-stage build for optimized images
  - No bind mounts, development tools, or admin endpoints, and a read-only catalog: the published service lists and evaluates its seeded flags, and the endpoints that change flags aren't registered
  - Minimal, non-root runtime container based on [Azure Linux distroless](https://github.com/microsoft/azurelinux) images

## Pre-requisites

- [Aspire development environment](https://aspire.dev/get-started/prerequisites/), including a container runtime such as Docker Desktop or Podman
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) (selected by the repository's `global.json`) and the [.NET 10 ASP.NET Core Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) for the AppHost

## Running the app

If using the Aspire CLI, run `aspire run` from this directory.

If using VS Code, open this directory as a workspace and launch the `apphost.cs` file using either the Aspire or C# debuggers.

If using the .NET CLI, run `dotnet run apphost.cs` from this directory.

The first run builds the `ginapp` image, so it takes a minute longer. From the Aspire dashboard, run the **Simulate traffic** command on the `ginapp` resource, then open **API reference (Scalar)** to browse and try the API.

## The feature flags API

| Method | Route | Description |
| --- | --- | --- |
| `POST` | `/evaluate` | Evaluates every flag, or the keys listed in `flags`, for one shopper. Unknown keys come back with the reason `ERROR`. |
| `POST` | `/flags/{key}/evaluate` | Evaluates one flag |
| `GET` | `/flags` | Lists the flag catalog (filter with `?enabled=true` or `false`) |
| `GET` | `/flags/{key}` | Reads a flag |
| `POST` | `/flags` | Run mode only: creates a flag (the catalog holds up to 100 flags, each with up to 10 variants and 20 targeting rules) |
| `PATCH`, `DELETE` | `/flags/{key}` | Run mode only: partially updates (for example the `enabled` kill switch) or deletes a flag |
| `POST` | `/flags/{key}/rollout/advance` | Run mode only: moves a two-variant rollout to its next stage: 5, 10, 25, 50, then 100% |
| `POST` | `/admin/simulate`, `/admin/reset` | Run mode only: generates storefront traffic or restores the seeded flags (used by the dashboard commands) |

The run-mode-only routes exist when the AppHost sets `FLAGS_ADMIN_ENABLED=true`, which it does only for `aspire run`. A published app lists and evaluates its seeded catalog.

A flag resolves in this order: a disabled flag serves its `offVariant` (`DISABLED`), the first matching targeting rule wins (`TARGETING_MATCH`), a percentage rollout hashes the flag key and the shopper's `targetingKey` into a sticky bucket (`SPLIT`), and otherwise the flag serves its `defaultVariant` (`DEFAULT` or `STATIC`). The seeded catalog has eight storefront flags, such as `checkout.express-pay` (a 10% rollout of express checkout), `catalog.recommendations` (an A/B/n experiment), and `loyalty.points-multiplier` (targeted by plan and country).

```http
POST /evaluate
Content-Type: application/json

{
  "context": {
    "targetingKey": "shopper-48213",
    "attributes": { "plan": "premium", "country": "US", "platform": "ios" }
  }
}
```

Errors are [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem details (`application/problem+json`): `400` with per-field `errors`, `404` for an unknown flag, `409` for a duplicate key, a full catalog, or a rollout that can't advance, plus `413` and `415`. Each one includes the `traceId` of the failing request. The root URL redirects to the API reference at `/scalar`, and the OpenAPI 3.1 document is at `/openapi.json`.

![Scalar API reference for the Contoso Feature Flags API on the Evaluate flags for a shopper operation, with the evaluation context schema, request examples and an example response (light theme)](./images/container-build-scalar-light.png#gh-light-mode-only)
![Scalar API reference for the Contoso Feature Flags API on the Evaluate flags for a shopper operation, with the evaluation context schema, request examples and an example response (dark theme)](./images/container-build-scalar-dark.png#gh-dark-mode-only)

## What to explore in the Aspire dashboard

### Resources and commands

- **ginapp** is a **Container** resource. Its image is built from `ginapp/Dockerfile.dev` and tagged with a content hash, and the **goversion** parameter is listed under **Parameters**.
- Its URLs are **Feature flags API**, **API reference (Scalar)**, and **OpenAPI JSON**. The health check probes `/health`.
- Commands (run mode only):
  - **Simulate traffic** sends 40 storefront shoppers (home, product, and checkout page views from the US, Europe, Japan, Brazil, and Australia, on web, iOS, and Android) through the API and returns a JSON summary of the variants served (`served`), the flags the API couldn't resolve, by error code (`unresolved`, for example after you delete a product page flag), and the requests that failed (`failedRequests`). Some shoppers use an outdated iOS app that still asks for the retired `checkout.gift-wrap-upsell` flag, which produces realistic `404` errors.
  - **Advance express-pay rollout** moves `checkout.express-pay` to its next rollout stage, after a confirmation.
  - **Reset flags** restores the seeded catalog, after a confirmation.

### Console logs

![Aspire dashboard console logs for ginapp showing Air detecting a change to catalog.go, rebuilding the Go binary, and the restarted feature flag service listening again (light theme)](./images/container-build-hot-reload-light.png#gh-light-mode-only)
![Aspire dashboard console logs for ginapp showing Air detecting a change to catalog.go, rebuilding the Go binary, and the restarted feature flag service listening again (dark theme)](./images/container-build-hot-reload-dark.png#gh-dark-mode-only)

Edit a file under `ginapp` and watch the **Console logs** page: Air reports the change, rebuilds, gracefully stops the old process, and starts the new one in the same container.

### Traces

![Aspire dashboard trace of one Simulate traffic run, from the simulate storefront traffic span through storefront visits, HTTP client and Gin server spans, to evaluate flags spans, with the span details showing the shopper context and feature_flag.evaluation events (light theme)](./images/container-build-trace-light.png#gh-light-mode-only)
![Aspire dashboard trace of one Simulate traffic run, from the simulate storefront traffic span through storefront visits, HTTP client and Gin server spans, to evaluate flags spans, with the span details showing the shopper context and feature_flag.evaluation events (dark theme)](./images/container-build-trace-dark.png#gh-dark-mode-only)

- A **Simulate traffic** run is one trace: `POST /admin/simulate` → `simulate storefront traffic` → one `storefront visit` per shopper → `POST /evaluate` (an `otelhttp` client span that propagates the W3C `traceparent` header) → `POST /evaluate` (the `otelgin` server span) → `evaluate flags`.
- `evaluate flags` and `evaluate flag` spans carry the evaluation context (`feature_flag.context.id`, `featureflags.context.plan`, `.country`, and `.platform`; other context attributes aren't recorded) and one `feature_flag.evaluation` event per flag with the [feature flag semantic conventions](https://opentelemetry.io/docs/specs/semconv/feature-flags/): `feature_flag.key`, `feature_flag.result.variant`, `feature_flag.result.reason`, and `feature_flag.result.value`.
- `create flag`, `update flag`, `advance rollout`, and `delete flag` spans record what changed. Requests for the retired flag show up as error spans, and the `traceId` in a problem details response finds its trace.

### Metrics

![Aspire dashboard metrics page for the Contoso.FeatureFlags meter charting featureflags.rollout.percentage for checkout.express-pay as the rollout steps from 10 to 25, 50 and 100 percent (light theme)](./images/container-build-metrics-light.png#gh-light-mode-only)
![Aspire dashboard metrics page for the Contoso.FeatureFlags meter charting featureflags.rollout.percentage for checkout.express-pay as the rollout steps from 10 to 25, 50 and 100 percent (dark theme)](./images/container-build-metrics-dark.png#gh-dark-mode-only)

| Meter | Instrument | Description |
| --- | --- | --- |
| `Contoso.FeatureFlags` | `featureflags.evaluations` | Evaluations served, by `feature_flag.key`, `feature_flag.result.variant`, `feature_flag.result.reason`, and `error.type` |
| `Contoso.FeatureFlags` | `featureflags.evaluation.duration` | Histogram of the time to resolve one request's flags, in milliseconds, by `featureflags.request.kind` (`single` or `bulk`) |
| `Contoso.FeatureFlags` | `featureflags.changes` | Catalog changes, by `featureflags.change.type` (`created`, `updated`, `deleted`, `rollout_advanced`, `rejected`, or `reset`) |
| `Contoso.FeatureFlags` | `featureflags.rollout.percentage` | Observable gauge of the traffic share each flag's rollout sends to a non-default variant, by `feature_flag.key` |
| `otelgin`, `otelhttp` | `http.server.*`, `http.client.*` | Standard HTTP server and client metrics |

Metric attributes have bounded cardinality: the catalog holds at most 100 flags with up to 10 variants each, shopper IDs only appear on spans, and a request for an unknown flag is counted without its key.

### Structured logs

![Aspire dashboard structured logs for ginapp filtered to the flag catalog audit trail (flag created, invalid definition rejected, rollouts advanced, a kill-switch warning, catalog resets), with the details of a Rollout advanced entry from 50 to 100 percent linked to its trace (light theme)](./images/container-build-logs-light.png#gh-light-mode-only)
![Aspire dashboard structured logs for ginapp filtered to the flag catalog audit trail (flag created, invalid definition rejected, rollouts advanced, a kill-switch warning, catalog resets), with the details of a Rollout advanced entry from 50 to 100 percent linked to its trace (dark theme)](./images/container-build-logs-dark.png#gh-dark-mode-only)

The app logs with `log/slog` through the [`otelslog`](https://pkg.go.dev/go.opentelemetry.io/contrib/bridges/otelslog) bridge, so every key-value pair is a filterable field and every entry links to its trace. The logs form an audit trail of the flag catalog: `Feature flag created`, `Feature flag updated` (with `changed_fields` and `version`), `Rollout advanced` (with `from_percentage` and `to_percentage`), a warning when a kill switch disables a flag, `Rejected invalid flag definition` (with `invalid_fields`), `Unknown feature flag requested`, and a `Simulated storefront traffic` summary per command run. To see just the audit trail, add filters that exclude messages containing `Unknown` and `Simulated`.

## Security considerations

This sample is built for local development. Before you deploy it, address these known limitations:

- **No authentication or rate limiting.** The published app serves `GET /flags`, `GET /flags/{key}`, and the evaluation endpoints on an external HTTP endpoint (`WithExternalHttpEndpoints()`), so anyone who can reach it can read the catalog and evaluate flags. Add authentication (for example an API key or Microsoft Entra ID) and rate limiting, or remove `WithExternalHttpEndpoints()` so only services in the same environment can call it.
- **Unauthenticated run-mode endpoints.** `FLAGS_ADMIN_ENABLED=true`, which the AppHost sets only for `aspire run`, lets any caller create, change, and delete flags, advance rollouts, and call `/admin/simulate` and `/admin/reset`. Never set it in a deployed environment; add authentication and authorization before you expose flag management.
- **In-memory catalog and anonymous audit trail.** Flags live in memory, so changes are lost when the container restarts and each replica has its own copy. The audit logs record what changed but not who changed it. Use a persistent store and record the caller's identity before you rely on it.
- **Evaluation context in traces.** Spans record the targeting key (`feature_flag.context.id`) and the `plan`, `country`, and `platform` attributes. Use opaque IDs rather than emails or names as targeting keys, and keep personal data out of those attributes.
- **API reference in the published app.** `/scalar` and `/openapi.json` are served in every mode, and the Scalar page loads a version-pinned script from jsDelivr without a subresource integrity hash. Remove those routes, or serve the script from the app (or add an `integrity` attribute), if the deployed API shouldn't describe itself or depend on a CDN.
- **Trusted proxies.** Publish mode sets `TRUSTED_PROXIES=all`, which trusts `X-Forwarded-For` and `X-Real-IP` headers from any source, so any caller can set the client IP in access logs and the `client.address` attribute on server spans. Deploy behind a reverse proxy that overwrites those headers, or set `TRUSTED_PROXIES` to the proxy's networks.
- **Development container.** The `Dockerfile.dev` container runs as root with `./ginapp` bind-mounted read-write, and Air writes `tmp/` and `build-errors.log` into your working copy. Use it only on your machine; the published image is built from `Dockerfile` and runs as a non-root user.
- **No CORS policy.** The API sends no CORS headers, so browsers don't let pages from other origins read its responses. If a browser front end needs it, allow its origins explicitly instead of allowing every origin.
