# Node.js fleet weather risk with Aspire

![Fleet Weather Risk dispatch board with the Denver to Grand Junction route selected and flagged Reroute: its I-70 legs are drawn green, amber, orange and red on the map, and the pane lists each leg's risk score, high-wind hazard and conditions next to the other routes' Go and Delay calls (light theme)](./images/aspire-with-node-app-light.png#gh-light-mode-only)
![Fleet Weather Risk dispatch board with the Denver to Grand Junction route selected and flagged Reroute: its I-70 legs are drawn green, amber, orange and red on the map, and the pane lists each leg's risk score, high-wind hazard and conditions next to the other routes' Go and Delay calls (dark theme)](./images/aspire-with-node-app-dark.png#gh-dark-mode-only)

A dispatch board for a freight fleet. It scores each leg of five regional delivery routes for weather risk over the next 6–48 hours and recommends whether to **go**, **delay** or **reroute**. Forecasts come live from the [Open-Meteo](https://open-meteo.com) external service. An Express + OpenTelemetry API does the scoring, and a TypeScript AppHost (`apphost.mts`) orchestrates everything.

The sample consists of two apps:

- **api**: A TypeScript [Express](https://expressjs.com) API run directly with [tsx](https://tsx.is). It splits each route into legs and samples every leg's start, midpoint and end with one multi-coordinate Open-Meteo request. It scores wind gusts, rain, snow, icing, visibility, thunderstorms and extreme cold, then returns a recommendation with leg-by-leg hazards. It also serves an OpenAPI document and an interactive [Scalar](https://scalar.com) API reference. Traces, metrics and [pino](https://getpino.io) logs stream to the Aspire dashboard over OTLP.
- **frontend**: A [React](https://react.dev) 19 + [Vite](https://vite.dev) app with a full-screen [Leaflet](https://leafletjs.com) map. Each route leg is drawn in its risk color. Select a route to re-check it with a fresh forecast and see every leg's hazards, or click the map to plan and assess a custom route. The forecast window is switchable, and the map keeps the animated [RainViewer](https://www.rainviewer.com) radar overlay and switchable basemaps. The browser sends its own OpenTelemetry traces, so a click is traced end to end.

## Architecture

**Run mode:**

```mermaid
flowchart LR
    Browser -->|app + HMR| Vite[Vite dev server<br/>React + Leaflet]
    Browser -->|/api/*| Vite
    Vite -. proxy .-> Express[Express API<br/>tsx + OpenTelemetry]
    Express --> OpenMeteo[Open-Meteo<br/>external service]
    Browser -->|POST /otlp/v1/traces| Vite
    Vite -. proxy .-> Dashboard[Aspire dashboard<br/>OTLP/HTTP]
    Express -. OTLP/HTTP .-> Dashboard
    Browser -. map & radar tiles .-> Tiles[Esri / OSM<br/>RainViewer]
```

**Publish mode:**

```mermaid
flowchart LR
    Browser -->|SPA| Site[frontend<br/>YARP static website]
    Browser -->|/api/*| Site
    Site -. proxy .-> Express[Express API<br/>node dist/server.cjs]
    Express --> OpenMeteo[Open-Meteo<br/>external service]
    Browser -. map & radar tiles .-> Tiles[Esri / OSM<br/>RainViewer]
```

## What this demonstrates

- **addExternalService + withHttpHealthCheck**: model the third-party Open-Meteo API as a first-class Aspire resource with a health check surfaced on the dashboard.
- **addJavaScriptApp**: run the TypeScript Express API through its `start` script, which uses `tsx` and preloads the OpenTelemetry SDK with `--import ./src/instrumentation.ts`.
- **withOtlpExporter(OtlpProtocol.HttpProtobuf)**: send the API's and the browser's telemetry to the dashboard over OTLP/HTTP.
- **withHttpHealthCheck / waitFor**: the frontend starts once the API's `/health` endpoint reports healthy.
- **withUrl / withUrlForEndpoint**: label the dashboard links **API**, **API reference (Scalar)**, **OpenAPI JSON** and **Dispatch board**.
- **withHttpCommand**: an **Assess all routes** button on the `api` resource that scores the whole fleet and shows the JSON summary.
- **addViteApp + withReference**: run the React + Vite frontend with hot module replacement, proxying `/api` to the API.
- **withBrowserLogs** (experimental): add a `frontend-browser-logs` resource that opens a tracked browser and streams its console and network events to the dashboard.
- **publishAsNodeServer**: publish the API as a standalone Node.js server. `npm run build` bundles it into `dist/server.cjs` (see `api/build.mjs`), and the container runs that one file with no `node_modules`.
- **publishAsStaticWebsite**: publish the frontend as its own static website, served by YARP, that proxies `/api` to the API.

## Prerequisites

- [Aspire development environment](https://aspire.dev/get-started/prerequisites/)
- [Node.js](https://nodejs.org) - version 20.19+, 22.13+, or 24+ (see the `engines` field in `package.json`)
- Microsoft Edge or Google Chrome, for the optional browser logs

## Running the app

If using the Aspire CLI, run `aspire run` from this directory.

If using VS Code, open this directory as a workspace and start the AppHost with the Aspire extension.

Open **Dispatch board** from the `frontend` resource in the dashboard. The board assesses every route when it loads. Select a route to re-check it and see its legs, change the forecast window, or choose **Plan a custom route** and click the map to drop 2–10 stops.

## API endpoints

The `api` app exposes:

- `GET /api/routes` - the fleet's predefined routes with their waypoints.
- `GET /api/routes/{routeId}/assessment?windowHours=24` - assess one route over a 1–48 hour window.
- `POST /api/routes/assessments?windowHours=24` - assess every route and return a go / delay / reroute summary (the **Assess all routes** command).
- `POST /api/assessments` - assess a custom route through 2–10 waypoints.
- `GET /health` - health probe used by the AppHost.
- `GET /openapi.json` - the OpenAPI 3.1 document.
- `GET /scalar` - the interactive Scalar API reference (`/reference` redirects here).

Errors are [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem details (`application/problem+json`) for `400`, `404` and `502`, and include the request's `traceId`. A `502` also covers an Open-Meteo response with no usable hourly forecast for a sample point (any forecast hour missing a scored value; only visibility may be absent), so missing data never clears a route to go.

Forecasts are cached for 10 minutes per leg and window, so reloading the board or running the dashboard command stays well inside Open-Meteo's free tier (each forecast sample point counts as one call). Selecting a route sends `Cache-Control: no-cache` to re-check it with fresh forecasts. Failed or rate-limited (`429`) Open-Meteo calls are retried twice with backoff.

### How routes are scored

Each leg scores 0–100: its worst hazard over the forecast window, plus 5 for each additional hazard. Hazards start at **moderate** and escalate to **high** and **severe**:

| Hazard | Moderate | High | Severe |
| --- | --- | --- | --- |
| Wind gusts | 50 km/h | 70 km/h | 90 km/h |
| Heavy rain | 4 mm/h | 8 mm/h | 16 mm/h |
| Snowfall | 0.5 cm/h | 1.5 cm/h | 3 cm/h |
| Icing | rain at or below 0.5 °C | freezing drizzle | freezing rain |
| Low visibility | 2,000 m | 500 m | 200 m |
| Thunderstorm | | thunder | thunder with hail |
| Extreme cold | −20 °C | −30 °C | −40 °C |

A route is **rerouted** when any leg has a severe wind, snow or icing hazard, because those close or restrict the corridor. It's **delayed** when its worst leg scores 60 or more for other reasons, such as fog that should lift. Otherwise it's cleared to **go**. Forecasts are live, so the board changes with the weather.

## What to explore in the Aspire dashboard

### Resources and commands

![Aspire dashboard resources page with the api actions menu open on the highlighted Assess all routes command; api, frontend and the open-meteo external service are running and healthy, with API, API reference (Scalar), OpenAPI JSON and Dispatch board links (light theme)](./images/aspire-with-node-dashboard-resources-light.png#gh-light-mode-only)
![Aspire dashboard resources page with the api actions menu open on the highlighted Assess all routes command; api, frontend and the open-meteo external service are running and healthy, with API, API reference (Scalar), OpenAPI JSON and Dispatch board links (dark theme)](./images/aspire-with-node-dashboard-resources-dark.png#gh-dark-mode-only)

- `open-meteo` is an external service resource with its own health check.
- The `api` resource links to **API**, **API reference (Scalar)** and **OpenAPI JSON**. Run **Assess all routes** from its actions to score the whole fleet. The command result is a JSON summary, for example `{"windowHours":24,"totals":{"go":2,"delay":2,"reroute":1},"routes":[...]}`.
- The `frontend` resource links to the **Dispatch board**.
- The `frontend-browser-logs` resource is experimental. Run its **Open tracked browser** command to open the board in an Aspire-managed Edge or Chrome session; the page's console messages, errors and network requests stream to that resource's console logs. **Capture screenshot** attaches a screenshot of the session to the command result.

### Traces

![Aspire dashboard trace that starts with the browser's select route span and its fetch, crosses into the api GET /api/routes/:routeId/assessment span, assess route and one assess leg span per leg, each with its outbound Open-Meteo GET; the Idaho Springs to Eisenhower Tunnel assess leg span is open, showing its fleetweather attributes and hazard.detected event (light theme)](./images/aspire-with-node-trace-light.png#gh-light-mode-only)
![Aspire dashboard trace that starts with the browser's select route span and its fetch, crosses into the api GET /api/routes/:routeId/assessment span, assess route and one assess leg span per leg, each with its outbound Open-Meteo GET; the Idaho Springs to Eisenhower Tunnel assess leg span is open, showing its fleetweather attributes and hazard.detected event (dark theme)](./images/aspire-with-node-trace-dark.png#gh-dark-mode-only)

Selecting a route produces one trace, from the click to the weather provider:

- `select route` (browser) → `HTTP GET` (browser fetch, which adds `traceparent`) → `GET /api/routes/:routeId/assessment` (api)
- → `assess route`, with `fleetweather.route.id`, `fleetweather.route.risk_score`, `fleetweather.recommendation` and a `dispatch.decided` event
- → one `assess leg` per leg, with `fleetweather.leg.from`/`to`, `fleetweather.leg.risk_score`, `fleetweather.leg.risk_level`, `fleetweather.leg.max_gust_kph` and `fleetweather.forecast.cached`, a `forecast.received` event, and a `hazard.detected` event per hazard (`hazard.type`, `hazard.severity`, `hazard.peak_value`, `hazard.peak_at`)
- → the outbound Open-Meteo `GET` under each leg, plus a `forecast.retry` event if it had to be retried.

**Assess all** traces as `assess all routes`, which fans out to one request per route. The dashboard command's trace starts at `POST /api/routes/assessments`. Legs served from the forecast cache have no Open-Meteo `GET`. Page loads appear as `documentLoad` traces with resource timings.

### Metrics

![Aspire dashboard metrics page for the FleetWeather.Api meter with live cards for all five instruments: hazards detected, leg risk score, Open-Meteo request duration, route assessments and assessments in flight (light theme)](./images/aspire-with-node-metrics-light.png#gh-light-mode-only)
![Aspire dashboard metrics page for the FleetWeather.Api meter with live cards for all five instruments: hazards detected, leg risk score, Open-Meteo request duration, route assessments and assessments in flight (dark theme)](./images/aspire-with-node-metrics-dark.png#gh-dark-mode-only)

The `FleetWeather.Api` meter publishes:

| Instrument | Type | Unit | Attributes |
| --- | --- | --- | --- |
| `fleetweather.route.assessments` | Counter | `{assessment}` | `fleetweather.recommendation`, `fleetweather.route.source` |
| `fleetweather.route.assessments.active` | UpDownCounter | `{assessment}` | `fleetweather.route.source` |
| `fleetweather.leg.risk_score` | Histogram | `{score}` | `fleetweather.risk_level` |
| `fleetweather.hazards.detected` | Counter | `{hazard}` | `fleetweather.hazard.type`, `fleetweather.hazard.severity` |
| `fleetweather.open_meteo.request.duration` | Histogram | `s` | `outcome` |

Metric attributes only use small, fixed sets of values; route and leg details go on spans and logs. The API also reports HTTP server and client metrics and Node.js runtime metrics (event loop, GC and heap).

### Structured logs

![Aspire dashboard structured logs for the api: pino warnings for high and severe legs alongside route assessment results, with a severe-risk warning open to show routeId, leg, riskScore, riskLevel and hazards next to its trace and span ids (light theme)](./images/aspire-with-node-logs-light.png#gh-light-mode-only)
![Aspire dashboard structured logs for the api: pino warnings for high and severe legs alongside route assessment results, with a severe-risk warning open to show routeId, leg, riskScore, riskLevel and hazards next to its trace and span ids (dark theme)](./images/aspire-with-node-logs-dark.png#gh-dark-mode-only)

The API logs with pino, and the OpenTelemetry pino instrumentation sends each record to the dashboard with its fields as attributes. Entries such as `Route den-gjt assessed: reroute (risk 100)` carry `routeId`, `recommendation`, `overallRiskScore`, `windowHours` and `hazards`. Each high or severe leg logs a warning with `leg`, `legIndex`, `riskScore`, `riskLevel` and `hazards`. Every entry links to its trace.

### API reference

![Scalar API reference for the Fleet Weather API open on the Assess a predefined route operation, with the routeId enum, the windowHours query parameter, the Cache-Control header, the 200, 400, 404 and 502 responses and an example route assessment (light theme)](./images/aspire-with-node-scalar-light.png#gh-light-mode-only)
![Scalar API reference for the Fleet Weather API open on the Assess a predefined route operation, with the routeId enum, the windowHours query parameter, the Cache-Control header, the 200, 400, 404 and 502 responses and an example route assessment (dark theme)](./images/aspire-with-node-scalar-dark.png#gh-dark-mode-only)

Open **API reference (Scalar)** on the `api` resource. The OpenAPI document (`api/src/openapi.ts`) has tags, summaries, descriptions, typed schemas, realistic examples and problem details responses, and Scalar can send requests to the running API.

## OpenTelemetry setup

- **API**: `api/src/instrumentation.ts` starts the Node.js SDK with OTLP/HTTP (protobuf) exporters for traces, metrics and logs, plus the HTTP, Express, pino and runtime instrumentations. The Open-Meteo client (`api/src/openMeteo.ts`) uses `node:https` rather than `fetch` so that concurrent calls on a cold connection pool still get their own client spans under the right `assess leg`. The API's `start` script preloads it, and it registers the `import-in-the-middle` loader hook so that Express and pino can be patched when they're imported from ES modules. The published bundle has no `node_modules` to patch at runtime, so `api/build.mjs` uses the community [opentelemetry-esbuild-plugin-node](https://github.com/DrewCorlin/opentelemetry-node-bundler-plugins) plugin to apply the Express and pino instrumentations at build time, and builds CommonJS so the HTTP instrumentation's `require` hooks still work. The plugin only recognizes POSIX paths, so a bundle built on Windows runs without Express and pino telemetry; the published container builds it on Linux. OTLP/HTTP is used because the gRPC exporter doesn't trust the dashboard's local development certificate. The domain tracer and meter live in `api/src/telemetry.ts`.
- **Browser**: `frontend/src/telemetry.ts` registers the web tracer with document-load and fetch instrumentation, and `frontend/src/lib/tracing.ts` wraps UI actions in spans. In run mode the Vite resource receives the dashboard's OTLP/HTTP endpoint (`ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL` in `aspire.config.json`) and API key. The browser posts spans to the same-origin `/otlp/v1/traces` path, and the Vite dev server relays only those requests to the dashboard, adding the API key server-side (see `frontend/vite.config.ts`). Because `/api` is also same-origin, the fetch instrumentation adds `traceparent` without CORS. Browser telemetry is run-mode only: production builds don't include the SDK.

## Attributions

This sample relies on several free, community-maintained data sources. If you build on it, please honor their attribution and licensing requirements:

- **Weather data by [Open-Meteo](https://open-meteo.com)** — forecasts are provided by the Open-Meteo API, licensed under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/).
- **Map data © [OpenStreetMap](https://www.openstreetmap.org/copyright) contributors** — the base map geometry comes from the OpenStreetMap project and is available under the [Open Database License (ODbL)](https://www.openstreetmap.org/copyright).
- Radar imagery by [RainViewer](https://www.rainviewer.com).
- Basemap tiles rendered by [Esri](https://www.esri.com) and [OpenStreetMap](https://www.openstreetmap.org).

## Security considerations

This sample is built to run and inspect locally. The API validates input at the boundary (route ids, the 1–48 hour window, 2–10 waypoints with valid coordinates, plain-text names of limited length, and a 16 KB JSON body limit), and every Open-Meteo call has an 8-second timeout. The following are known limitations to address before you deploy it:

- **Public, unauthenticated API.** `withExternalHttpEndpoints()` makes every API endpoint public once deployed, including `POST /api/routes/assessments` (the **Assess all routes** command) and `POST /api/assessments`. There is no authentication, authorization or rate limiting. Before deploying, add authentication and per-client rate limiting, or keep the API internal.
- **Open-Meteo quota can be spent by any caller.** Clients can skip the forecast cache with `Cache-Control: no-cache` or by posting new custom routes. Each leg costs three Open-Meteo location calls (78 for a fresh **Assess all routes**), and failed calls are retried up to twice. The cache is in memory and per instance. Before deploying, ignore or limit client cache bypass, rate-limit assessments, use a shared cache, and check that your use fits Open-Meteo's [terms](https://open-meteo.com/en/terms) (the free API is for non-commercial use).
- **Route details are recorded in telemetry and sent to Open-Meteo.** Custom route and stop names appear in span attributes (`fleetweather.route.name`, `fleetweather.leg.from`/`to`) and structured logs, and every leg's coordinates appear in the Open-Meteo client span URLs and are sent to Open-Meteo. Treat them as user data: before deploying, drop or redact them from telemetry if your routes are sensitive, and set retention and access for your telemetry backend accordingly.
- **The browser telemetry relay is for local development only.** With `aspire run`, the Vite dev server adds the dashboard's OTLP API key to the trace exports it relays. Don't expose the dev server to other machines, and don't reuse this relay in production; send browser telemetry to an authenticated collector instead.
- **The API reference is public once deployed.** `/scalar` and `/openapi.json` are served without authentication, and the Scalar page loads a pinned `@scalar/api-reference` script from jsDelivr. Before deploying, turn them off outside development or put them behind authentication, and self-host the script if you can't load third-party code.
- **No response hardening headers in publish mode.** The static website and the API add no Content Security Policy, `X-Content-Type-Options` or `frame-ancestors` headers. Before deploying, add them (for example with YARP response transforms on the static website and [helmet](https://helmetjs.github.io) on the API), allowing the Esri, OpenStreetMap and RainViewer tile hosts the map needs, and jsDelivr if you keep `/scalar`.
- **Map and radar tiles come straight from third parties.** The browser loads tiles directly from Esri, OpenStreetMap and RainViewer, which see each user's IP address and map viewport. Before deploying, check each provider's usage policy and mention them in your privacy notice, or serve tiles through your own proxy.

For production applications, see the [Node.js security best practices](https://nodejs.org/en/learn/getting-started/security-best-practices), [Express security best practices](https://expressjs.com/en/advanced/best-practice-security.html), and the [OWASP API Security Top 10](https://owasp.org/API-Security/editions/2023/en/0x11-t10/).
