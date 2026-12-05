# Vite React + FastAPI

A team task board ("Contoso Task Board") with a React frontend and a Python FastAPI backend behind YARP. A platform team triages tasks with a priority, assignee and due date, and moves them across **To do → In progress → Blocked → Done**. Blocked work can't jump straight to done (the API answers `409 Conflict` with a problem details body).

The sample is fully instrumented with OpenTelemetry: browser spans, YARP proxy spans, FastAPI server spans, custom `taskboard.*` domain spans, `Contoso.TaskBoard` metrics, and Python structured logs all land in the Aspire dashboard, correlated by trace id. The API is documented with OpenAPI and Scalar.

![Contoso Task Board with To do, In progress, Blocked and Done columns of platform-team tasks, each card showing priority, assignee and due date, with overdue and urgent counters in the header (light theme)](./images/vite-react-fastapi-app-light.png#gh-light-mode-only)
![Contoso Task Board with To do, In progress, Blocked and Done columns of platform-team tasks, each card showing priority, assignee and due date, with overdue and urgent counters in the header (dark theme)](./images/vite-react-fastapi-app-dark.png#gh-dark-mode-only)

## Architecture

**Run Mode:**
```mermaid
flowchart LR
    Browser --> YARP
    YARP -->|/api/*| FastAPI[FastAPI Backend]
    YARP --> Vite[Vite Dev Server<br/>HMR enabled]
    Vite -.->|/otlp proxy| Dashboard[Aspire Dashboard]
    FastAPI -.->|OTLP| Dashboard
```

**Publish Mode:**
```mermaid
flowchart LR
    Browser --> YARP[YARP serving<br/>Vite build output<br/>'npm run build']
    YARP -->|/api/*| FastAPI[FastAPI Backend]
```

## What This Demonstrates

- **addUvicornApp**: Python FastAPI backend with OpenTelemetry traces, metrics and logs (`api/telemetry.py`)
- **withUrl / withHttpCommand**: Scalar and OpenAPI links plus "Seed sample data" and "Simulate traffic" buttons on the API resource
- **addViteApp + withOtlpExporter(HttpProtobuf)**: React frontend with browser telemetry (document load + fetch spans)
- **addYarp**: Single endpoint with path-based routing
- **withTransformPathRemovePrefix**: Strip `/api` prefix before forwarding
- **publishWithStaticFiles**: Frontend embedded in YARP for publish mode
- **Dual-Mode Operation**: Vite HMR in run mode, Vite build output in publish mode
- **Polyglot Fullstack**: JavaScript + Python working together

## Running

```bash
aspire run
```

The `app` (YARP) resource uses explicit start: start it from the dashboard, then open its URL. Choose **Seed sample data** on the `api` resource to fill the board; the board reloads when you switch back to its tab.

## Commands

```bash
aspire run      # Run locally
aspire deploy   # Deploy to Docker Compose
aspire do docker-compose-down-dc  # Teardown deployment
```

## What to explore in the Aspire dashboard

- **Resources**: the `api` resource links to **API reference (Scalar)** and **OpenAPI JSON**. Its actions include **Seed sample data** (after a confirmation, replace the board with a dozen realistic tasks) and **Simulate traffic** (new tasks arrive, get picked up, blocked and completed, and one blocked → done move is rejected; to keep the board tidy it deletes only finished tasks that it created). Both return a JSON summary.

  ![Aspire dashboard resources page with the api actions menu open, showing the Seed sample data and Simulate traffic commands next to the healthy api, app and frontend resources (light theme)](./images/vite-react-fastapi-dashboard-resources-light.png#gh-light-mode-only)
  ![Aspire dashboard resources page with the api actions menu open, showing the Seed sample data and Simulate traffic commands next to the healthy api, app and frontend resources (dark theme)](./images/vite-react-fastapi-dashboard-resources-dark.png#gh-dark-mode-only)

- **Traces**: click **Start**, **Done** or **Block** on a card. The `move task` trace starts in the `frontend` (browser) and flows through the fetch span, the YARP `PATCH api/{**catch-all}` proxy span and the FastAPI `PATCH /tasks/{task_id}` span to the `taskboard.update_task` and `taskboard.transition` domain spans. Domain spans carry `taskboard.task.id`, `taskboard.task.priority`, `taskboard.transition.from`/`to` and `taskboard.task.lead_time_hours`, with `task.status_changed`, `task.overdue` and `transition.rejected` events. Page loads appear as `documentLoad` traces.

  ![Aspire dashboard trace that starts with the browser's move task span and crosses the fetch, YARP proxy and FastAPI PATCH spans into taskboard.update_task and taskboard.transition, with the transition span open to show its attributes and task.status_changed event (light theme)](./images/vite-react-fastapi-trace-light.png#gh-light-mode-only)
  ![Aspire dashboard trace that starts with the browser's move task span and crosses the fetch, YARP proxy and FastAPI PATCH spans into taskboard.update_task and taskboard.transition, with the transition span open to show its attributes and task.status_changed event (dark theme)](./images/vite-react-fastapi-trace-dark.png#gh-dark-mode-only)

- **Metrics**: the `Contoso.TaskBoard` meter publishes:
  - `taskboard.tasks.created`: tasks added, by `taskboard.task.priority`
  - `taskboard.task.transitions`: status changes, by `taskboard.transition.from` and `taskboard.transition.to`
  - `taskboard.task.lead_time`: histogram of hours from creation to done, by priority
  - `taskboard.tasks`: up-down counter of tasks on the board, by `taskboard.task.status`

  ![Aspire dashboard metrics page for the Contoso.TaskBoard meter, charting taskboard.task.transitions over five minutes as bursts of simulated traffic move tasks across the board (light theme)](./images/vite-react-fastapi-metrics-light.png#gh-light-mode-only)
  ![Aspire dashboard metrics page for the Contoso.TaskBoard meter, charting taskboard.task.transitions over five minutes as bursts of simulated traffic move tasks across the board (dark theme)](./images/vite-react-fastapi-metrics-dark.png#gh-dark-mode-only)

- **Structured logs**: the `contoso.taskboard` logger writes entries such as `Completed task 7 'Draft postmortem…' in 52.3 h` and a warning for each rejected blocked → done move. The `extra={...}` fields (`taskboard.task.id`, `taskboard.task.priority`, `taskboard.transition.to` and others) become log attributes, and each entry links to its trace.

  ![Aspire dashboard structured logs for the api, with task created, moved and completed entries and a rejected-move warning open to show its taskboard attributes and trace link (light theme)](./images/vite-react-fastapi-logs-light.png#gh-light-mode-only)
  ![Aspire dashboard structured logs for the api, with task created, moved and completed entries and a rejected-move warning open to show its taskboard attributes and trace link (dark theme)](./images/vite-react-fastapi-logs-dark.png#gh-dark-mode-only)

- **API reference**: open **API reference (Scalar)** on the `api` resource, or `/api/scalar` on the `app` (YARP) endpoint. Every operation has a summary, description, typed request/response schemas and `application/problem+json` examples for 404, 409, 412 and 422. `PATCH` and `DELETE` on `/tasks/{task_id}` take an optional `Board-Generation` header (returned by `GET /tasks`) and answer `412` when it is from before an API restart.

  ![Scalar API reference for the Contoso Task Board API, served through YARP at /api/scalar, open on Update or move a task, showing the TaskUpdate request schema, a curl example against /api/tasks/7 and the 409 Conflict problem details example (light theme)](./images/vite-react-fastapi-scalar-light.png#gh-light-mode-only)
  ![Scalar API reference for the Contoso Task Board API, served through YARP at /api/scalar, open on Update or move a task, showing the TaskUpdate request schema, a curl example against /api/tasks/7 and the 409 Conflict problem details example (dark theme)](./images/vite-react-fastapi-scalar-dark.png#gh-dark-mode-only)

### Browser telemetry

In run mode the Vite resource receives the dashboard's OTLP/HTTP endpoint (`ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL` in `aspire.config.json`) and API key. The browser posts spans to the same-origin `/otlp/v1/traces` path, which YARP forwards to the Vite dev server, which proxies to the dashboard and adds the API key server-side (see `frontend/vite.config.js`). The proxy forwards only `POST /otlp/v1/traces`, so the key can't be used to send other signals. Because `/api` is also same-origin, the fetch instrumentation adds `traceparent` without CORS. Browser telemetry runs only in the Vite dev server; the published static build doesn't include the SDK.

In run mode the AppHost also sets `YARP_UNSAFE_OLTP_CERT_ACCEPT_ANY_SERVER_CERTIFICATE` on the YARP container, because it doesn't trust the local dashboard's development certificate. Without it, YARP's proxy spans are dropped and the trace goes straight from the browser to the API.

## Key Aspire Patterns

**YARP with Path Transform** - Strip `/api` prefix before forwarding to FastAPI:
```ts
const api = await builder.addUvicornApp("api", "./api", "main:app")
    .withHttpHealthCheck({ path: "/health" });

const frontend = await builder.addViteApp("frontend", "./frontend")
    .withReference(api)
    .waitFor(api)
    .withOtlpExporter({ protocol: OtlpProtocol.HttpProtobuf });

await builder.addYarp("app")
    .withConfiguration(async (yarp) =>
    {
        // https with the local development certificate in run mode, plain http when published.
        const apiCluster = await yarp.addClusterWithDestination("api", "https+http://api");
        if (isRunMode)
        {
            // Local development certificate only.
            await apiCluster.withHttpClientConfig({ dangerousAcceptAnyServerCertificate: true });
        }
        await (await yarp.addRoute("api/{**catch-all}", apiCluster))
            .withTransformPathRemovePrefix("/api")
            .withTransformXForwarded({ xPrefix: ForwardedTransformActions.Off })
            .withTransformRequestHeader("X-Forwarded-Prefix", "/api", { append: false });

        if (isRunMode)
        {
            const frontendCluster = await yarp.addClusterFromResource(frontend);
            await yarp.addRoute("{**catch-all}", frontendCluster);
        }
    })
    .withReference(api)
    .publishWithStaticFiles(frontend);
```

**Path Transform Example**:
- Client: `PATCH /api/tasks/7`
- YARP receives: `/api/tasks/7`
- Transform strips: `/api`
- FastAPI receives: `PATCH /tasks/7`, with `X-Forwarded-Prefix: /api`

FastAPI uses that header as its root path (see `api/main.py`), so the OpenAPI document lists `/api` as its server and Scalar works at `/api/scalar` too.

The `https+http://api` destination lets service discovery pick the API's endpoint: https in run mode, where `addUvicornApp` serves the local development certificate, and plain http inside the Docker Compose network when published.

**Dashboard commands** - Dev-only buttons on the API resource:
```ts
await api
    .withEnvironment("ENABLE_DEMO_ENDPOINTS", "true")
    .withHttpCommand("/demo/seed", "Seed sample data", {
        confirmationMessage: "Replace every task on the board with the sample data? Your current tasks will be lost.",
        methodName: "POST",
        resultMode: HttpCommandResultMode.Json,
    });
```

## Security considerations

This sample is built to run and inspect locally. These are its known limitations and what to change before you deploy it:

- **Public, unauthenticated API.** `withExternalHttpEndpoints()` makes the YARP endpoint public once deployed, and every `/api/tasks` endpoint behind it is open: anyone who can reach the app can create, change or delete tasks. There is no authentication, authorization, CSRF protection or rate limiting. Before deploying, add an identity provider and authorization checks, CSRF protection if you use cookie-based sign-in, and rate limiting.
- **Demo endpoints while the app runs locally.** `/demo/seed` replaces the whole board and `/demo/simulate` generates activity. They exist only when the AppHost sets `ENABLE_DEMO_ENDPOINTS` (run mode), and the dashboard asks for confirmation before seeding, but while the app runs any local process, or a cross-site form post to the app's URL, can call them directly. Never set `ENABLE_DEMO_ENDPOINTS` outside local development.
- **The browser telemetry relay is for local development only.** With `aspire run`, the Vite dev server adds the dashboard's OTLP API key to the trace exports it relays from `/otlp/v1/traces`, so anyone who can reach the app can write spans into the dashboard. Treat dashboard data, and anything an AI agent reads from it, as untrusted, and run the sample on a trusted network. Don't reuse this relay in production; send browser telemetry to an authenticated collector instead.
- **Task content is recorded in telemetry.** Task titles and assignee names appear in span attributes (`taskboard.task.assignee`) and in structured logs; metrics use only priority and status. Don't put secrets or personal data in tasks. Before deploying, drop or redact these fields if your tasks are sensitive, and set retention and access for your telemetry backend accordingly.
- **Relaxed certificate checks for local hops, plain http when published.** In run mode the YARP container accepts any certificate from the API (`dangerousAcceptAnyServerCertificate`) and from the dashboard's OTLP endpoint (`YARP_UNSAFE_OLTP_CERT_ACCEPT_ANY_SERVER_CERTIFICATE`), because both use the local development certificate. When published, YARP calls the API over plain http inside the Docker Compose network. Keep these settings inside the `isRunMode` block, and if the network between YARP and the API isn't trusted, serve the API over https with a trusted certificate.
- **The API reference is public.** `/scalar`, `/openapi.json`, `/docs` and `/redoc` are served in every mode and are reachable through YARP under `/api` once deployed, and the Scalar page loads a pinned `@scalar/api-reference` script from jsDelivr. Before deploying, turn them off outside development or put them behind authentication, and self-host the script if you can't load third-party code.
- **In-memory storage with basic caps.** Tasks are lost when the API restarts, and task ids start again at 1. So that a browser tab left open across a restart can't change a different task that now has the same id, `GET /tasks` returns a `Board-Generation` header that is random for each API process; the app sends it back on every change, the API rejects an old value with `412 Precondition Failed` without changing anything, and the app reloads the board. The header is optional, so `curl` and Scalar requests without it aren't checked. The board holds at most 100 tasks, titles are limited to 200 characters, assignee names to 60 and list pages to 100 tasks; these are safeguards, not per-user quotas, so one client can fill the board for everyone. Before deploying, use persistent storage with ids that are never reused, and add per-user quotas or rate limiting.

For production applications, see [FastAPI security](https://fastapi.tiangolo.com/tutorial/security/), [FastAPI request body and field validation](https://fastapi.tiangolo.com/tutorial/body-fields/), and the [OWASP API Security Top 10](https://owasp.org/API-Security/editions/2023/en/0x11-t10/).
