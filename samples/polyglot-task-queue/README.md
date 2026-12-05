# Polyglot Task Queue

![Polyglot Task Queue board: three worker lanes for Python dataset analysis, C# report generation and Node.js invoice extraction with done, failed, in-flight and average-time counts, the new-task form with a sample sales CSV, and a live task stream of completed sample tasks with their headlines, facts and trace ids (light theme)](./images/polyglot-task-queue-app-light.png#gh-light-mode-only)
![Polyglot Task Queue board: three worker lanes for Python dataset analysis, C# report generation and Node.js invoice extraction with done, failed, in-flight and average-time counts, the new-task form with a sample sales CSV, and a live task stream of completed sample tasks with their headlines, facts and trace ids (dark theme)](./images/polyglot-task-queue-app-dark.png#gh-dark-mode-only)

A back-office document pipeline: a Node.js API puts each document on a RabbitMQ work queue for its task type, and the worker written in the language best suited to the job picks it up. **Python** (pandas) analyzes sales datasets, **C#** turns meeting notes into structured reports, and **Node.js** extracts fields from emailed invoices. Results stream back to a React task board over server-sent events.

Every hop is traced with OpenTelemetry and the W3C trace context travels in the RabbitMQ message headers, so one click in the browser is one trace across the API, RabbitMQ and all three workers. Each service also publishes its own domain metrics and structured logs, and the API is documented with OpenAPI and Scalar.

## Architecture

```mermaid
graph LR
    UI[React task board<br/>browser telemetry] -->|POST /tasks<br/>traceparent| API[Node.js API<br/>Express]
    API -.->|SSE /tasks/stream| UI

    subgraph RabbitMQ
        QA[tasks.analyze]
        QR[tasks.report]
        QE[tasks.extract]
        STATUS[task_status]
        RESULTS[results]
    end

    API --> QA --> PY[Python worker<br/>pandas]
    API --> QR --> CS[C# worker<br/>.NET]
    API --> QE --> NODE[Node.js worker]
    PY & CS & NODE --> STATUS
    PY & CS & NODE --> RESULTS
    STATUS --> API
    RESULTS --> API
```

| Task type | Queue | Worker | What it does |
| --- | --- | --- | --- |
| `analyze` | `tasks.analyze` | `worker-python` | Profiles a CSV dataset with pandas: totals, averages, the leading group and the period-over-period trend. |
| `report` | `tasks.report` | `worker-csharp` | Turns Markdown meeting notes into a structured report: sections, highlights, action items and reading time. |
| `extract` | `tasks.extract` | `worker-node` | Pulls invoice number, PO, dates, line items, total and vendor out of an emailed invoice. |

Each worker reports `processing` on the `task_status` queue and its outcome on the `results` queue. Every worker returns the same result envelope (`headline`, `facts`, `details`), whatever its language. Every publish is mandatory and waits for RabbitMQ's confirm, so a message the broker can't route to a queue fails instead of being dropped (`POST /tasks` answers `503`). The API keeps the latest tasks on an in-memory board (up to 500), where a task's first result is final, and pushes changes to the UI as task summaries; expanding a task on the board fetches its document and result details.

## What This Demonstrates

- **addRabbitMQ**: Message broker with the management plugin
- **addNodeApp**: Express API and a Node.js worker, with OpenTelemetry preloaded through `NODE_OPTIONS`
- **addPythonApp + withUv**: Python worker with pandas
- **addDotnetProject**: File-based C# worker using the Aspire RabbitMQ client integration
- **addViteApp**: React + TypeScript task board with browser telemetry
- **withOtlpExporter(HttpProtobuf)**: Node.js services and the browser export telemetry over OTLP/HTTP
- **withUrl / withUrlForEndpoint / withHttpCommand**: friendly dashboard links (**API**, **API reference (Scalar)**, **OpenAPI JSON**, **Task board**) and **Submit sample tasks** and **Simulate burst** buttons
- **waitFor + withHttpHealthCheck**: everything waits for RabbitMQ, and the API's `/health` reports its broker connection
- **Trace context propagation**: W3C `traceparent` in RabbitMQ message headers, injected and extracted by hand in JavaScript, Python and C#
- **Messaging semantic conventions**: the same span names and `messaging.*` attributes in all three languages
- **publishWithContainerFiles + addDockerComposeEnvironment**: the API serves the built UI in a Docker Compose deployment

## Running

The TypeScript AppHost remains `apphost.mts`. The C# worker is a file-based app (`worker-csharp/Program.cs`) targeting .NET 10; install the .NET 11 SDK for its `#:include` directives and the .NET 10 runtime. Package dependencies are declared with `#:package`, and `#:include` compiles the existing helper files, including source-generated logging, without a `.csproj`.

```bash
aspire run
```

Open the **Task board** link on the `frontend` resource. Choose a task type, select **Use sample** and submit it, or select **Submit sample tasks** to send one document to each worker. On the `api` resource in the dashboard, **Submit sample tasks** does the same and **Simulate burst** queues 24 tasks at once.

## API endpoints

The `api` app exposes:

- `POST /tasks` - submit a document (`{ "type": "extract", "name": "invoice.txt", "data": "..." }`); `202 Accepted` with the queued task and its `traceId`.
- `GET /tasks?limit=100` / `GET /tasks/{taskId}` / `DELETE /tasks` - list task summaries (without documents and result details), get one task with its document and result, or clear the board.
- `GET /tasks/stream` - server-sent events with a board snapshot (the 50 latest task summaries and totals) whenever a task changes.
- `GET /tasks/samples` / `POST /tasks/samples` - list or queue the three sample documents.
- `POST /simulate/burst?tasks=24` - run mode only; the **Simulate burst** command.
- `GET /health`, `GET /openapi.json` and `GET /scalar`.

Errors are [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem details (`application/problem+json`) for `400`, `404`, `413` and `503`, and include the request's `traceId`.

## What to explore in the Aspire dashboard

### Resources and commands

![Aspire dashboard resources page with the api actions menu open on the highlighted Submit sample tasks command and its description; messaging, api, frontend and the Python, C# and Node.js workers are running, with API, Task board and RabbitMQ Management UI links (light theme)](./images/polyglot-task-queue-dashboard-resources-light.png#gh-light-mode-only)
![Aspire dashboard resources page with the api actions menu open on the highlighted Submit sample tasks command and its description; messaging, api, frontend and the Python, C# and Node.js workers are running, with API, Task board and RabbitMQ Management UI links (dark theme)](./images/polyglot-task-queue-dashboard-resources-dark.png#gh-dark-mode-only)

- `api` links to **API**, **API reference (Scalar)** and **OpenAPI JSON**, and `frontend` to the **Task board**. `messaging` links to the **RabbitMQ Management UI**, where you can watch the queues.
- **Submit sample tasks** queues a sales CSV for Python, operations-review notes for C# and an emailed invoice for Node.js in one request, so one trace covers all three workers.
- **Simulate burst** (run mode) queues 24 tasks at once, eight per worker. Every 8th document is one its worker rejects (a CSV without numbers, notes that are too short, a delivery note instead of an invoice), so failures show up in traces, metrics and logs too. Each burst task starts its own trace, linked to the burst.

### Traces

![Aspire dashboard trace for one Submit sample tasks click: the browser span and its fetch reach the api's POST /tasks/samples, which publishes to tasks.analyze, tasks.report and tasks.extract; the Python, C# and Node.js workers process them, report task_status and results back to the api, 24 spans across 5 resources; the C# generate report span is open with its report title, section, word and action-item attributes and report.parsed and report.rendered events (light theme)](./images/polyglot-task-queue-trace-light.png#gh-light-mode-only)
![Aspire dashboard trace for one Submit sample tasks click: the browser span and its fetch reach the api's POST /tasks/samples, which publishes to tasks.analyze, tasks.report and tasks.extract; the Python, C# and Node.js workers process them, report task_status and results back to the api, 24 spans across 5 resources; the C# generate report span is open with its report title, section, word and action-item attributes and report.parsed and report.rendered events (dark theme)](./images/polyglot-task-queue-trace-dark.png#gh-dark-mode-only)

One click on **Submit sample tasks** is one trace across five resources and four runtimes:

- `submit sample tasks` (browser) → `POST` (browser fetch, which adds `traceparent`) → `POST /tasks/samples` (api)
- → `publish tasks.analyze`, `publish tasks.report` and `publish tasks.extract` (api, PRODUCER) → `process tasks.*` in each worker (CONSUMER), parented to the API's publish span through the message headers
- → the domain span: `analyze dataset` (Python), `generate report` (C#) or `extract invoice fields` (Node.js), with attributes such as `taskqueue.dataset.rows`, `taskqueue.report.words` and `taskqueue.invoice.total`, and events such as `dataset.profiled`, `report.parsed` and `fields.extracted`
- → `publish task_status` and `publish results` (worker) → `process task_status` and `process results` back in the api, with a `task.completed` or `task.failed` event

Messaging spans carry `messaging.system`, `messaging.operation.type` (`send`/`process`), `messaging.operation.name`, `messaging.destination.name`, `messaging.rabbitmq.destination.routing_key`, `messaging.message.id`, `messaging.message.conversation_id` (the task id), `messaging.message.body.size` and `server.address`/`server.port`, in all three languages. The dashboard shows them as `MSG rabbitmq <queue>`. Every task returns its `traceId`, and the task board shows it, so you can search for a task's trace.

### Metrics

![Aspire dashboard metrics page for the TaskQueue.Api meter charting taskqueue.task.turnaround, the time from submission to the worker's result, with P50, P90 and P99 lines over several minutes of simulated bursts (light theme)](./images/polyglot-task-queue-metrics-light.png#gh-light-mode-only)
![Aspire dashboard metrics page for the TaskQueue.Api meter charting taskqueue.task.turnaround, the time from submission to the worker's result, with P50, P90 and P99 lines over several minutes of simulated bursts (dark theme)](./images/polyglot-task-queue-metrics-dark.png#gh-dark-mode-only)

Each service has its own meter. The three workers publish the same instruments, so they're easy to compare:

| Meter | Instrument | Type | Unit | Attributes |
| --- | --- | --- | --- | --- |
| `TaskQueue.Api` | `taskqueue.tasks.submitted` | Counter | `{task}` | `taskqueue.task.type`, `taskqueue.task.source` (`api`, `sample`, `burst`) |
| `TaskQueue.Api` | `taskqueue.tasks.pending` | UpDownCounter | `{task}` | `taskqueue.task.type` |
| `TaskQueue.Api` | `taskqueue.task.turnaround` | Histogram | `s` | `taskqueue.task.type`, `taskqueue.task.outcome` |
| `TaskQueue.Worker.Python`, `.CSharp`, `.Node` | `taskqueue.tasks.processed` | Counter | `{task}` | `taskqueue.task.type`, `taskqueue.task.outcome` |
| | `taskqueue.task.duration` | Histogram | `s` | `taskqueue.task.type`, `taskqueue.task.outcome` |
| | `taskqueue.tasks.active` | UpDownCounter | `{task}` | `taskqueue.task.type` |
| | `taskqueue.tasks.failed` | Counter | `{task}` | `taskqueue.task.type`, `error.type` |
| `TaskQueue.Worker.Python` | `taskqueue.dataset.rows` | Histogram | `{row}` | |
| `TaskQueue.Worker.CSharp` | `taskqueue.report.words` | Histogram | `{word}` | |
| `TaskQueue.Worker.Node` | `taskqueue.extraction.fields` | Counter | `{field}` | `taskqueue.field.name` |

Attributes only use small, fixed sets of values; task ids and document names go on spans and logs. During a burst, `taskqueue.tasks.pending` climbs and drains as the workers catch up; clearing the board doesn't change it. The Node.js services also report HTTP and runtime metrics, and the C# worker .NET runtime metrics.

### Structured logs

![Aspire dashboard structured logs filtered to one trace id: entries from the api, worker-python, worker-csharp and worker-node for the same Submit sample tasks click, with the C# Generated report entry selected to show its TaskId, DocumentName, ReportTitle, SectionCount, WordCount and ActionItemCount attributes (light theme)](./images/polyglot-task-queue-logs-light.png#gh-light-mode-only)
![Aspire dashboard structured logs filtered to one trace id: entries from the api, worker-python, worker-csharp and worker-node for the same Submit sample tasks click, with the C# Generated report entry selected to show its TaskId, DocumentName, ReportTitle, SectionCount, WordCount and ActionItemCount attributes (dark theme)](./images/polyglot-task-queue-logs-dark.png#gh-dark-mode-only)

Every service writes structured logs that the dashboard correlates by trace id, so filtering on one trace shows what each language logged for it:

- **api** and **worker-node**: [pino](https://getpino.io), bridged by the OpenTelemetry pino instrumentation. For example `Queued extract task task-0ad907d1 (northwind-invoice-INV-2026-0418.txt) on tasks.extract for worker-node` (`taskId`, `taskType`, `documentName`, `queue`, `worker`, `source`) and `Extracted 8 fields and 3 line items from ...` (`invoiceNumber`, `vendor`, `total`, `currency`, `fieldCount`).
- **worker-python**: the standard `logging` module with the OpenTelemetry logging handler; `extra={...}` fields become attributes (`task_id`, `document_name`, `rows`, `columns`, `measure`, `measure_total`).
- **worker-csharp**: `[LoggerMessage]` source-generated logging (`TaskId`, `DocumentName`, `ReportTitle`, `SectionCount`, `WordCount`, `ActionItemCount`).

Rejected documents log a warning with the error type, for example `Could not analyze customer-feedback-06.csv: The dataset has no numeric columns to analyze`.

### API reference

![Scalar API reference for the Polyglot Task Queue API open on Submit a task, with the routing of each task type to its queue and worker, the curl request with the invoice example and the 202 queued task response with its traceId (light theme)](./images/polyglot-task-queue-scalar-light.png#gh-light-mode-only)
![Scalar API reference for the Polyglot Task Queue API open on Submit a task, with the routing of each task type to its queue and worker, the curl request with the invoice example and the 202 queued task response with its traceId (dark theme)](./images/polyglot-task-queue-scalar-dark.png#gh-dark-mode-only)

Open **API reference (Scalar)** on the `api` resource. The hand-written OpenAPI 3.1 document (`api/openapi.js`) has tags, summaries, descriptions, typed schemas, an example per task type and problem details responses, and Scalar can send requests to the running API.

## OpenTelemetry setup

- **API and Node.js worker**: `instrumentation.js` starts the Node.js SDK with OTLP/HTTP (protobuf) exporters for traces, metrics and logs, plus the pino and runtime instrumentations (and HTTP and Express in the API). The AppHost preloads it through `NODE_OPTIONS`. `messaging.js` creates the PRODUCER and CONSUMER spans and injects and extracts the trace context in the message headers.
- **Python worker**: `telemetry.py` sets up the OpenTelemetry SDK with OTLP exporters and the logging handler; `main.py` propagates the context with `opentelemetry.propagate`.
- **C# worker**: `Extensions.cs` (service defaults) exports the `TaskQueue.*` sources and meters. The RabbitMQ client's built-in tracing is turned off (`DisableTracing`) because its delivery spans start a new trace per message; `Messaging.cs` propagates the context with the OpenTelemetry propagator instead, like the other workers.
- **Browser**: `frontend/src/telemetry.ts` registers the web tracer with document-load and fetch instrumentation, and `frontend/src/lib/tracing.ts` wraps UI actions in spans. In run mode the Vite dev server receives the dashboard's OTLP/HTTP endpoint (`ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL` in `aspire.config.json`) and API key, and relays only the browser's same-origin `POST /otlp/v1/traces` requests to the dashboard, adding the key server-side (see `frontend/vite.config.ts`). Because `/tasks` is also same-origin, the fetch instrumentation adds `traceparent` without CORS. Browser telemetry is disabled in the published build.

## Commands

```bash
aspire run      # Run locally
aspire deploy   # Deploy to Docker Compose
aspire do docker-compose-down-dc  # Teardown deployment
```

## Key Aspire Patterns

**RabbitMQ Setup** - Message broker with management UI:
```ts
const rabbitmq = await builder.addRabbitMQ("messaging")
    .withManagementPlugin()
    .withLifetime(ContainerLifetime.Persistent)
    .withUrlForEndpoint("management", async (url) =>
    {
        url.displayText = "RabbitMQ Management UI";
    });
```

**Node.js with OpenTelemetry over OTLP/HTTP** - Preload the SDK and inject the broker connection:
```ts
const api = await builder.addNodeApp("api", "./api", "index.js")
    .withEnvironment("NODE_OPTIONS", "--import ./instrumentation.js")
    .withOtlpExporter({ protocol: OtlpProtocol.HttpProtobuf })
    .waitFor(rabbitmq)
    .withReference(rabbitmq); // Injects MESSAGING_URI
```

**Dashboard commands** - Generate traffic without leaving the dashboard:
```ts
await api.withHttpCommand("/tasks/samples", "Submit sample tasks", {
    methodName: "POST",
    iconName: "DocumentQueueAdd",
    isHighlighted: true,
    resultMode: HttpCommandResultMode.Json,
});
```

**Trace context propagation** - The same pattern in each language:
```javascript
// Node.js - inject into the message headers when publishing
propagation.inject(context.active(), headers);
channel.sendToQueue(queue, body, { headers });

// ...and extract when consuming
const parent = propagation.extract(context.active(), msg.properties.headers, headerGetter);
tracer.startActiveSpan(`process ${queue}`, { kind: SpanKind.CONSUMER }, parent, handler);
```

```python
# Python - extract and continue the trace
parent = propagate.extract(message.headers or {}, getter=HEADER_GETTER)
with tracer.start_as_current_span(f"process {QUEUE}", context=parent, kind=SpanKind.CONSUMER):
    ...
```

```csharp
// C# - extract and continue the trace
var parent = Propagators.DefaultTextMapPropagator.Extract(default, properties.Headers, getter);
using var activity = ActivitySource.StartActivity($"process {Queue}", ActivityKind.Consumer, parent.ActivityContext);
```

## Security considerations

This sample is built to run and inspect locally. The API checks its input at the boundary: JSON bodies are limited to 64 KB, `type` must be `analyze`, `report` or `extract`, `data` is required and capped at 10,000 characters, `name` at 120 characters on one line without control characters, `GET /tasks?limit=` at 500 and bursts at 100 tasks. The board keeps at most 500 tasks; `GET /tasks` and the event stream carry task summaries without documents or result details, and up to 50 clients can follow the stream, each disconnected if it stops reading. The workers validate every message again (the Python worker takes CSV files with up to 50 columns and single-line labels), list at most 10 groups or 20 sections, action items, line items and email addresses in their result details, report documents they can't process as failed tasks, and drop malformed messages instead of requeueing them. The following are known limitations to address before you deploy it:

- **Public, unauthenticated API.** Anyone who can reach the API can submit documents, read every task's document and result (`GET /tasks`, `GET /tasks/{taskId}`, `GET /tasks/stream`) and clear the board (`DELETE /tasks`). There's no authorization or rate limiting, and `POST /tasks/samples` exists in every mode because the UI uses it (`/simulate/burst` and the dashboard commands exist only in run mode). Before deploying, add authentication, authorization and per-client rate limiting, and don't send real invoices or sales data through a deployed instance.
- **API reference in every mode.** `/scalar` and `/openapi.json` are also served in publish mode, and `/scalar` loads a pinned Scalar release from `cdn.jsdelivr.net`. Before deploying, remove them, put them behind authentication, or serve the Scalar script yourself.
- **Document content in telemetry.** Document names, invoice numbers, vendors and totals, report titles, CSV column names (in error messages) and result headlines go into span attributes and log messages. Redact or drop them before you export telemetry to a shared backend, and set retention and access for it.
- **The browser telemetry relay is for local development only.** With `aspire run`, the Vite dev server holds the dashboard's OTLP API key and adds it to the browser trace exports it relays (`POST /otlp/v1/traces` only). The dev server listens on `localhost` only; don't expose it to other machines (for example with `--host`), and don't reuse this relay for a remote collector. In production, send browser telemetry to an authenticated, rate-limited collector.
- **Inbound trace context is trusted.** The API continues the `traceparent`, `tracestate` and `baggage` headers of any caller and carries them through RabbitMQ to the workers. At a public edge, start a new trace (optionally linked to the caller's) and drop or filter incoming baggage.
- **RabbitMQ messages are trusted.** The API and the workers accept any well-formed message on the task, `task_status` and `results` queues, so anyone with the broker credentials can queue work or forge task statuses and results. Keep the credentials secret and don't expose the broker or its Management UI. Locally, the RabbitMQ container is persistent, so queued documents survive restarts until you delete it.
- **No durability.** The board lives in the API's memory (lost on restart and not shared between replicas), and messages a worker can't parse are dropped without a dead-letter queue. Before deploying, keep task state in a database and add a [dead-letter exchange](https://www.rabbitmq.com/docs/dlx) with a retry policy.

For production deployments, also review the [Express security best practices](https://expressjs.com/en/advanced/best-practice-security.html), [Node.js security best practices](https://nodejs.org/en/learn/getting-started/security-best-practices), [RabbitMQ consumer acknowledgements and publisher confirms](https://www.rabbitmq.com/docs/confirms) and the [OWASP API Security Top 10](https://owasp.org/API-Security/editions/2023/en/0x11-t10/).
