# RAG Document Q&A with Svelte

**A retrieval-augmented generation (RAG) app built with Svelte, FastAPI, Qdrant, and OpenAI, orchestrated and observed end to end with Aspire.**

*Contoso Handbook Q&A* answers employee questions from the company's policy documents: time off, hybrid work, travel and expenses, IT security, and onboarding. The API splits each document into section-sized chunks, embeds them into Qdrant, retrieves the closest passages for a question, and asks the model to answer only from those passages with numbered citations. The whole path is traced with OpenTelemetry: browser → FastAPI → embeddings → vector search → chat completion. The Aspire dashboard's GenAI visualizer shows the exact prompt, the retrieved sources, and the cited answer.

![Aspire dashboard GenAI visualizer for the chat gpt-4.1-mini span of the question "How much parental leave do I get?", showing the numbered handbook sources sent as context, the question, and the answer with [1] and [3] citations, plus the duration and 510 tokens (light theme)](./images/rag-document-qa-svelte-genai-light.png#gh-light-mode-only)
![Aspire dashboard GenAI visualizer for the chat gpt-4.1-mini span of the question "How much parental leave do I get?", showing the numbered handbook sources sent as context, the question, and the answer with [1] and [3] citations, plus the duration and 510 tokens (dark theme)](./images/rag-document-qa-svelte-genai-dark.png#gh-dark-mode-only)

## Quick Start

### Prerequisites

- [Aspire CLI](https://aspire.dev/get-started/install-cli/)
- [Node.js](https://nodejs.org/) (for the TypeScript AppHost and the Svelte frontend)
- [Docker](https://docs.docker.com/get-docker/) (for Qdrant)
- [Python 3.11+](https://www.python.org/)
- [uv](https://github.com/astral-sh/uv)
- OpenAI API key (or any OpenAI-compatible endpoint, see below)

### Run

```bash
aspire run
```

When you run the app for the first time, Aspire prompts you for your OpenAI API key.

1. In the dashboard, run **Index sample documents** from the `api` resource (or select **Index sample documents** in the UI). This loads the five Contoso handbook documents in `api/sample_docs/`.
2. Open **Handbook Q&A** and ask a question, for example *"How much parental leave do I get?"*, *"What is the hotel limit for a trip to London?"*, or *"Can I paste customer data into an AI tool?"*.

You can also upload your own UTF-8 `.txt` policy. Use `## Section` headings so citations point at the right section. Uploading a file with the same name replaces it. The names of the bundled sample documents are reserved, so uploads can't replace them.

The API stores chunks in the `documents_v2` Qdrant collection and one entry per document in `documents_v2_catalog`. Each upload stores its chunks as a new version, then switches the document's catalog entry to that version in a single write. Questions and the document list use only the version in the catalog, so a failed upload keeps the previous version, and old chunks stay hidden even if deleting them fails. The next upload of that document, or **Clear index**, removes them. A question reads the catalog after it embeds the question and checks it again after the search. If an upload replaced a document in between, the question searches again with the new version. The AppHost's `qdrant` container has no data volume, so each run starts with an empty index. If you persist Qdrant data, re-index after you upgrade the sample: the collection's version suffix changes whenever the stored chunk format does, so the API ignores collections that older versions wrote.

### Using an OpenAI-compatible endpoint

To send requests through a gateway or proxy that speaks the OpenAI API (for example LiteLLM or a local server), set the `OpenAI:Endpoint` configuration value before you start. The endpoint must serve both `/chat/completions` and `/embeddings`:

```bash
OpenAI__Endpoint=http://localhost:4000/v1 aspire run
```

## Architecture

**Run mode:**

```mermaid
flowchart LR
    Browser[Svelte UI<br/>browser OTel] -->|/api proxy| Vite[Vite dev server]
    Browser -->|/otlp proxy| Dashboard[Aspire dashboard]
    Vite --> API[FastAPI]
    API -->|embeddings + chat| OpenAI[OpenAI API]
    API -->|vector search| Qdrant[Qdrant]
    API -.->|OTLP traces, metrics, logs| Dashboard
```

**Publish mode:**

```mermaid
flowchart LR
    User --> API[FastAPI serving<br/>the Vite build output]
    API --> Qdrant[Qdrant]
    API --> OpenAI[OpenAI API]
```

The application consists of:

- **Aspire AppHost** (`apphost.mts`): models Qdrant, the OpenAI resource with `chat` and `embeddings` models, the uv-based FastAPI app, and the Vite frontend. Also adds a health check, dashboard links, and commands.
- **API** (`api/`): `main.py` (routes, OpenAPI, ProblemDetails), `rag.py` (chunking, indexing, retrieval, prompt building, domain telemetry), `qdrant_setup.py`, and `telemetry.py` (OpenTelemetry bootstrap).
- **Frontend** (`frontend/`): a Svelte 5 app with light and dark themes, a responsive layout, answers with clickable citations, and browser OpenTelemetry.

![Contoso Handbook Q&A answering how much parental leave employees get, with numbered citation chips in the answer, the four retrieved source chunks with similarity scores, Show more toggles for clipped passages, and Cited or Not cited badges, and the knowledge base of five indexed handbook documents (light theme)](./images/rag-document-qa-svelte-app-light.png#gh-light-mode-only)
![Contoso Handbook Q&A answering how much parental leave employees get, with numbered citation chips in the answer, the four retrieved source chunks with similarity scores, Show more toggles for clipped passages, and Cited or Not cited badges, and the knowledge base of five indexed handbook documents (dark theme)](./images/rag-document-qa-svelte-app-dark.png#gh-dark-mode-only)

## Key Code

The AppHost references both models from the API. For local runs only, it turns on GenAI message capture and enables the endpoint behind the **Clear index** command:

```ts
const openai = await builder.addOpenAI("openai").withApiKey(openAiApiKey);
const chat = await openai.addModel("chat", "gpt-4.1-mini");
const embeddings = await openai.addModel("embeddings", "text-embedding-3-small");

const api = await builder.addUvicornApp("api", "./api", "main:app")
    .withUv()
    .withHttpHealthCheck({ path: "/health" })
    .waitFor(qdrant)
    .withReference(qdrant)
    .withReference(chat)                // CHAT_URI, CHAT_KEY, CHAT_MODELNAME
    .withReference(embeddings)          // EMBEDDINGS_URI, EMBEDDINGS_KEY, EMBEDDINGS_MODELNAME
    .withUrls(/* "API reference (Scalar)" and "OpenAPI JSON" links */)
    .withHttpCommand("/api/documents/samples", "Index sample documents", { methodName: "POST" })
    .withHttpCommand("/api/ask", "Ask a sample question", { /* POST a canned question */ })
    .withHttpCommand("/api/documents", "Clear index", { methodName: "DELETE" });

if (await executionContext.isRunMode()) {
    await api.withEnvironment("OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT", "span_only");
    await api.withEnvironment("RAG_ENABLE_CLEAR_INDEX", "true");   // adds DELETE /api/documents
}

const frontend = await builder.addViteApp("frontend", "./frontend")
    .withReference(api)
    .withOtlpExporter({ protocol: OtlpProtocol.HttpProtobuf });

await api.publishWithContainerFiles(frontend, "public");
```

`api/telemetry.py` configures OpenTelemetry from the `OTEL_*` variables that Aspire injects. It exports traces, metrics, and logs over OTLP and instruments FastAPI, the OpenAI SDK (chat **and** embeddings), and HTTPX (the Qdrant client). `api/rag.py` adds a `rag.retrieve` span around each vector search:

```python
with tracer.start_as_current_span("rag.retrieve") as span:
    span.set_attributes({"db.system.name": "qdrant", "rag.retrieval.top_k": top_k})
    embedding = await openai.embeddings.create(model=embeddings_model, input=question)
    # Search only each document's active version, as recorded in the catalog. If an upload replaced a
    # document during the search, search again with the new versions (at most MAX_RETRIEVAL_ATTEMPTS times).
    versions = await _active_versions(qdrant)
    for attempt in range(1, MAX_RETRIEVAL_ATTEMPTS + 1):
        result = await qdrant.query_points(
            COLLECTION_NAME, query=embedding.data[0].embedding, limit=top_k,
            query_filter=Filter(must=[FieldCondition(key="version", match=MatchAny(any=versions))]))
        latest = await _active_versions(qdrant)
        if latest == versions:
            break
        versions = latest
    for rank, hit in enumerate(hits, start=1):
        span.add_event("rag.retrieval.hit", {"rag.chunk.id": hit.chunk.id, "rag.chunk.score": hit.score})
```

In the browser, `frontend/src/telemetry.js` registers the document-load and fetch instrumentations. The Vite dev server relays the exporter's `POST /otlp/v1/traces` requests to the dashboard and adds the OTLP API key server-side, so no secret reaches the browser. Other `/otlp` requests get a `404`. A click on **Ask** creates an `ask question` span. Its `fetch` call injects `traceparent`, so the server spans join the same trace.

Key features:

- **RAG pattern**: section-aware chunking → batched embeddings → Qdrant cosine search → a chat completion that answers only from the retrieved sources and cites them by number. The UI marks which retrieved chunks the answer actually cited.
- **OpenAI resource + two models**: `addOpenAI(...).addModel(...)` for chat and embeddings, with a secret API key parameter.
- **GenAI observability**: [GenAI semantic-convention](https://opentelemetry.io/docs/specs/semconv/gen-ai/) spans and metrics for chat and embeddings via `opentelemetry-instrumentation-openai-v2`, plus custom `Contoso.DocumentQA` spans and metrics.
- **End-to-end browser tracing**: one trace from the Svelte click to the model call.
- **OpenAPI + Scalar**: a documented API with tags, examples, and RFC 9457-style `ProblemDetails` errors, browsable at `/scalar`.
- **Health check and dashboard commands**: `/health` drives the resource's health. The dashboard can index the sample documents, ask a sample question, or clear the index.
- **`publishWithContainerFiles`**: in publish mode the API serves the built frontend.

## What to explore in the Aspire dashboard

- **Resources**: `api` reports *Healthy* once `/health` responds. Its URLs include **API reference (Scalar)** and **OpenAPI JSON**. From the resource's actions, run **Index sample documents**, **Ask a sample question** (the JSON answer with citations opens in the dashboard), or **Clear index**.

  ![Aspire dashboard resources page with the api actions menu open, showing the Index sample documents, Ask a sample question, and Clear index commands next to qdrant, frontend, and the OpenAI chat and embeddings models (light theme)](./images/rag-document-qa-svelte-dashboard-resources-light.png#gh-light-mode-only)
  ![Aspire dashboard resources page with the api actions menu open, showing the Index sample documents, Ask a sample question, and Clear index commands next to qdrant, frontend, and the OpenAI chat and embeddings models (dark theme)](./images/rag-document-qa-svelte-dashboard-resources-dark.png#gh-dark-mode-only)

- **Traces**: open an `ask question` trace from `frontend` to follow one question across every tier:

  ```text
  ask question                          (frontend, browser)
  └─ HTTP POST                          (frontend, fetch)
     └─ POST /api/ask                   (api; rag.answer.has_citation, rag.citation.count)
        ├─ rag.retrieve                 (top_k, chunk ids, scores; one rag.retrieval.hit event per chunk)
        │  ├─ embeddings text-embedding-3-small
        │  ├─ HTTP POST                 (Qdrant: read each document's active version)
        │  ├─ HTTP POST                 (Qdrant query, limited to those versions)
        │  └─ HTTP POST                 (Qdrant: re-read the versions; on a change, rag.retrieval.retry and another query)
        └─ chat gpt-4.1-mini
  ```

  Indexing produces `rag.index_document` spans with one batched `embeddings` call per document.

  ![Aspire dashboard trace for an ask question request spanning frontend and api: the browser span, the fetch, POST /api/ask, rag.retrieve with its embeddings and Qdrant child spans, and chat gpt-4.1-mini, with the rag.retrieve details pane showing the Qdrant collection, query, top-k, chunk ids, and similarity scores (light theme)](./images/rag-document-qa-svelte-trace-light.png#gh-light-mode-only)
  ![Aspire dashboard trace for an ask question request spanning frontend and api: the browser span, the fetch, POST /api/ask, rag.retrieve with its embeddings and Qdrant child spans, and chat gpt-4.1-mini, with the rag.retrieve details pane showing the Qdrant collection, query, top-k, chunk ids, and similarity scores (dark theme)](./images/rag-document-qa-svelte-trace-dark.png#gh-dark-mode-only)

- **GenAI visualizer**: select the **GenAI details** (sparkle) button on a `chat` span to see the system instructions, the numbered sources sent to the model, the question, the cited answer, and token usage. The `embeddings` spans show the embedding model and input token counts.
- **Metrics** (`api`):
  - `gen_ai.client.token.usage` and `gen_ai.client.operation.duration`: input/output tokens and latency per chat and embeddings call.
  - `document_qa.questions.answered` (by `rag.answer.has_citation`): questions answered, and whether the answer cites at least one retrieved source. This checks for a `[n]` marker, not whether the source supports the claim.
  - `document_qa.retrieval.duration` and `document_qa.retrieval.top_score`: retrieval latency and best similarity score per question.
  - `document_qa.documents.indexed` (by `rag.index.source`) and `document_qa.index.chunks`: indexing volume and the current size of the index.
  - `http.server.request.duration`: API latency by route.

  ![Aspire dashboard metrics page charting gen_ai.client.token.usage for the api resource over five minutes of questions, with P50 and P90 token percentiles and exemplars for each chat call (light theme)](./images/rag-document-qa-svelte-metrics-light.png#gh-light-mode-only)
  ![Aspire dashboard metrics page charting gen_ai.client.token.usage for the api resource over five minutes of questions, with P50 and P90 token percentiles and exemplars for each chat call (dark theme)](./images/rag-document-qa-svelte-metrics-dark.png#gh-dark-mode-only)

- **Structured logs**: each log is correlated to its trace. Answer logs carry `rag.retrieval.top_k`, `rag.retrieval.top_score`, `rag.citation.chunk_ids`, `rag.answer.has_citation`, `gen_ai.request.model`, and token counts. Indexing logs carry `rag.document.name` and `rag.chunk.count`.

> [!IMPORTANT]
> Message content capture (`OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT`) records questions, retrieved document text, and answers in telemetry. The AppHost enables it only for local runs. Leave it off wherever documents or questions may contain confidential data.

## Accessing the Application

### 1. Web UI

Open the **Handbook Q&A** link for `frontend` in the dashboard. Pick a suggestion or type a question. Select a citation chip in the answer to highlight and expand its source chunk, or select **Show more** on any source to read the full passage. Use the theme button in the header to switch between light and dark.

### 2. REST API

Browse and try the API in **Scalar** at `/scalar` (raw document at `/openapi.json`):

- `POST /api/ask`: ask a question and get the answer, citations with scores, the model, and token usage
- `GET /api/documents`: list indexed documents and chunk counts
- `POST /api/documents`: upload and index a `.txt` document (`409` for the name of a bundled sample document)
- `POST /api/documents/samples`: index the sample handbook documents
- `DELETE /api/documents`: clear the index (local runs only: the AppHost sets `RAG_ENABLE_CLEAR_INDEX=true` in run mode, so deployed apps don't have this endpoint)
- `GET /health`: health check

![Scalar API reference for the Contoso Handbook Q&A API with the POST /api/ask operation, its request example, and responses (light theme)](./images/rag-document-qa-svelte-scalar-light.png#gh-light-mode-only)
![Scalar API reference for the Contoso Handbook Q&A API with the POST /api/ask operation, its request example, and responses (dark theme)](./images/rag-document-qa-svelte-scalar-dark.png#gh-dark-mode-only)

## Security considerations

This is a local-first sample, not a production-ready document service. Uploads must be UTF-8 `.txt` files of up to 1 MB and 200 chunks, questions are limited to 2,000 characters, and each client gets a per-minute request budget, which reduces accidental OpenAI cost. Before you deploy it or reuse its patterns, address these known limitations:

- **No authentication by default**: the `api` resource has external HTTP endpoints, and anyone who can reach it can ask questions (spending your OpenAI quota), upload or replace uploaded documents, and re-index the samples. Setting `RAG_API_KEY` requires an `X-API-Key` header on those endpoints, but the UI and the dashboard commands don't send it. Put the app behind real authentication and authorization before you deploy it.
- **Clear index is a local-only, unauthenticated endpoint**: `DELETE /api/documents` exists only when `RAG_ENABLE_CLEAR_INDEX=true`, which the AppHost sets in run mode for the **Clear index** command. While it exists, any local process that can reach the API can clear the index. Never set the flag in a deployment.
- **No per-document access control**: `GET /api/documents` lists every file name and title, and `POST /api/ask` returns the full text of the retrieved chunks to every caller. Upload only documents that every user may read, or filter the Qdrant queries by user or tenant.
- **Prompt injection and poisoning**: uploaded text goes straight into the model's context. The system prompt tells the model to ignore instructions inside sources, the model has no tools, and answers render as plain text, so the impact is limited to wrong or misleading answers, but an uploaded document can still contradict the handbook. Index only documents you trust, and review uploads before they reach users.
- **Message content in telemetry during local runs**: in run mode, questions, retrieved document text, and answers are recorded on spans (`span_only`, plus the `rag.retrieval.query` attribute). Publish mode leaves capture off. Keep it off wherever documents or questions may be confidential.
- **Document metadata in telemetry**: file names, titles, section headings, and chunk ids are always recorded in spans and logs. Keep personal data out of file names and headings, or remove those attributes before exporting telemetry.
- **Rate limiting is in memory and per process**: requests are counted per client IP address in each API process. Behind a reverse proxy, every user may share one budget, and each replica keeps its own. Rate-limit at the gateway and set spending limits with your model provider.
- **Upload limits apply after the request body arrives**: the 1 MB and 200-chunk limits are checked after the multipart body is received. Set a request-body size limit at your ingress or reverse proxy.
- **Public API documentation**: `/scalar`, `/docs`, `/redoc`, and `/openapi.json` are served in deployments too, and the documentation pages load their scripts from the jsDelivr CDN (`/scalar` pins an exact Scalar version). Turn them off (`docs_url=None`, `redoc_url=None`, `openapi_url=None`, and drop the `/scalar` route) or serve them only internally.

The sample doesn't provide tenant isolation, malware or content scanning, or data-retention and deletion workflows. Relevant references include [FastAPI security](https://fastapi.tiangolo.com/tutorial/security/), [OWASP LLM01 Prompt Injection](https://genai.owasp.org/llmrisk/llm01-prompt-injection/), [OWASP LLM02 Sensitive Information Disclosure](https://genai.owasp.org/llmrisk/llm022025-sensitive-information-disclosure/), [OWASP LLM08 Vector and Embedding Weaknesses](https://genai.owasp.org/llmrisk/llm082025-vector-and-embedding-weaknesses/), and OpenAI's [production best practices](https://developers.openai.com/api/docs/guides/production-best-practices) and [safety best practices](https://developers.openai.com/api/docs/guides/safety-best-practices).
