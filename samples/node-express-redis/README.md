# Node.js Express + Redis + Vite Frontend

A shopping cart service for "Contoso Coffee" with an Express backend, Redis-backed carts and a React TypeScript storefront behind YARP. Each cart is a Redis hash with a 30-minute sliding expiry, so carts that shoppers walk away from clean themselves up. Shoppers browse a small catalog of coffee and brewing gear, add, change and remove items, and check out. Orders over $500 are rejected with a `409` problem details response.

The sample is fully instrumented with OpenTelemetry: browser spans, YARP proxy spans, Express and Redis spans, custom `cart.*` domain spans, `Contoso.Cart` metrics and pino structured logs all land in the Aspire dashboard, correlated by trace id. The API is documented with OpenAPI and Scalar.

![Contoso Coffee storefront with six product cards, a Redis-backed cart holding 9 items across 5 lines for $309.00 with an order-limit meter and a live countdown to its 30-minute Redis expiry, and the five most recent orders (light theme)](./images/node-express-redis-app-light.png#gh-light-mode-only)
![Contoso Coffee storefront with six product cards, a Redis-backed cart holding 9 items across 5 lines for $309.00 with an order-limit meter and a live countdown to its 30-minute Redis expiry, and the five most recent orders (dark theme)](./images/node-express-redis-app-dark.png#gh-dark-mode-only)

## Architecture

**Run Mode:**
```mermaid
flowchart LR
    Browser --> YARP
    YARP -->|/api/*| Express[Express API]
    YARP --> Vite[Vite Dev Server<br/>HMR enabled]
    Express --> Redis
    Vite -.->|/otlp proxy| Dashboard[Aspire Dashboard]
    YARP -.->|OTLP| Dashboard
    Express -.->|OTLP/HTTP| Dashboard
```

**Publish Mode:**
```mermaid
flowchart LR
    Browser --> YARP[YARP serving<br/>Vite build output<br/>'npm run build']
    YARP -->|/api/*| Express[Express API]
    Express --> Redis
```

## What This Demonstrates

- **addNodeApp**: Express cart API with Redis integration, OpenTelemetry preloaded via `NODE_OPTIONS`
- **withOtlpExporter(HttpProtobuf)**: Node.js and the browser export telemetry over OTLP/HTTP (the gRPC exporter doesn't trust the dashboard's development certificate in Node.js)
- **withUrl / withUrlForEndpoint / withHttpCommand**: friendly dashboard links (**API**, **API reference (Scalar)**, **OpenAPI JSON**, **Storefront**) and a **Simulate shoppers** button on the API resource
- **addViteApp**: React + TypeScript storefront with Vite and browser telemetry
- **addYarp**: Single endpoint for frontend and API with path transforms, passing the removed `/api` prefix to the API in `X-Forwarded-Prefix`
- **addRedis + withRedisInsight**: Redis with automatic connection injection and Redis Insight for browsing the cart keys
- **waitFor + withHttpHealthCheck**: the API waits for Redis, and its `/health` endpoint pings Redis and returns `503` within 2 seconds when Redis is unreachable
- **publishWithStaticFiles**: Frontend embedded in YARP for publish mode
- **Dual-Mode Operation**: Vite HMR in run mode, Vite build output in publish mode

## Running

```bash
aspire run
```

The `app` (YARP) resource uses explicit start: start it from the dashboard, then open its **Storefront** link. Add a few products and check out, or choose **Simulate shoppers** on the `api` resource to generate a burst of carts and orders.

## How carts are stored

| Redis key | Type | Holds |
| --- | --- | --- |
| `contoso-coffee:cart:{cartId}` | hash, 30-minute TTL | `createdAt`, the W3C `traceparent` of the request that created the cart, and an `item:{sku}` field (quantity) per line |
| `contoso-coffee:carts:expiry` | sorted set | cart ids scored by expiry time |
| `contoso-coffee:orders:recent` | list, capped at 20 | the latest orders as JSON |

Every read or write renews the cart's TTL (`EXPIRE`) and its score in the expiry index in the same `MULTI` transaction or Lua script; only `GET /carts/{cartId}?renew=false` reads a cart without renewing it. When a shopper walks away, Redis drops the hash after 30 minutes and the next request for it returns `404 Cart not found`. A background sweep in the API moves expired ids out of the sorted set every few seconds to count abandoned carts and report how many carts are active. It removes each id in a Lua script that first checks that its score is still due and that Redis has dropped the cart's hash, so a cart renewed while the sweep runs isn't counted as abandoned.

Renewing a cart, changing its lines and placing an order run as small Lua scripts (`EVAL`) that Redis executes atomically. Each script checks that the cart still exists before it writes, so a request that races a checkout or delete gets `404 Cart not found` instead of recreating part of the cart and putting it back in the expiry index (which would inflate `cart.carts.active` and `cart.carts.expired`):

- **Add to cart** checks that the line stays within 10 units, then increments the line (`HINCRBY`) and renews the expiry. Two tabs adding the same product at once both count, and a line never goes over the limit.
- **Change quantity** and **remove item** set or delete the line (`HSET`, `HDEL`) and renew the expiry; reading a cart renews it the same way.
- **Checkout** validates the cart and builds the order from what it read, then places the order only if the cart is unchanged: the script deletes the cart and its expiry entry and records the order (`DEL`, `ZREM`, `LPUSH`, `LTRIM`). If another request changed the cart in between, checkout reads it again. A cart becomes at most one order: when it's checked out twice at once, the second request gets `404 Cart not found`.

The Redis client is created with `disableOfflineQueue: true`. While Redis is unreachable, commands fail right away instead of waiting for a reconnect, so requests get `503 Cart store unavailable` rather than hanging, and a cart write whose request already failed never runs later when Redis comes back.

The storefront's countdown shows when the cart will expire. When it runs out, the storefront checks the cart with `renew=false`, which reads it and its remaining TTL (`PTTL`) without renewing it. If another tab renewed the cart, the countdown continues from the time Redis has left; if the cart is gone, the storefront lets it go. Checking never keeps an idle cart alive, so carts left open in several tabs still expire. If the shopper changes the cart while that check is in flight, the storefront keeps the newer cart and ignores the check's result.

## API endpoints

The `api` app exposes (YARP serves these under `/api`):

- `GET /products` - the catalog.
- `POST /carts` - create a cart (`201` with a `Location` header: `/api/carts/{cartId}` through YARP, `/carts/{cartId}` when you call the API directly).
- `GET /carts/{cartId}` / `DELETE /carts/{cartId}` - read (and renew) or delete a cart. `GET /carts/{cartId}?renew=false` reads the cart without renewing it, and its `ttlSeconds` and `expiresAt` report the time Redis has left.
- `POST /carts/{cartId}/items` - add units of a product (`{ "sku": "yirgacheffe", "quantity": 2 }`).
- `PUT /carts/{cartId}/items/{sku}` / `DELETE /carts/{cartId}/items/{sku}` - set a line's quantity (0 removes it) or remove the line.
- `POST /carts/{cartId}/checkout` - place the order (`201`), or `409` when the cart is empty or over the $500 limit. Checking out the same cart twice places one order; the other request gets `404`.
- `GET /orders/recent?limit=5` - the latest orders.
- `POST /simulate/shoppers?shoppers=8` - run-mode only; the **Simulate shoppers** command.
- `GET /health`, `GET /openapi.json` and `GET /scalar`.

YARP removes the `/api` prefix before forwarding and sends it in `X-Forwarded-Prefix` (the Vite dev server's `/api` proxy does the same). The API adds that prefix to the `Location` header, the `/` redirect and the OpenAPI document's server, so links and Scalar's requests go back through the proxy. It only accepts a plain path such as `/api` and ignores any other value.

Errors are [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem details (`application/problem+json`) for `400`, `404`, `409`, `413` (a JSON body over 10 KB) and `503`, and include the request's `traceId`.

## What to explore in the Aspire dashboard

### Resources and commands

![Aspire dashboard resources page with the api actions menu open on the highlighted Simulate shoppers command; redis, api, frontend and the YARP app are running and healthy, with API, API reference (Scalar), OpenAPI JSON, Vite dev server and Storefront links (light theme)](./images/node-express-redis-dashboard-resources-light.png#gh-light-mode-only)
![Aspire dashboard resources page with the api actions menu open on the highlighted Simulate shoppers command; redis, api, frontend and the YARP app are running and healthy, with API, API reference (Scalar), OpenAPI JSON, Vite dev server and Storefront links (dark theme)](./images/node-express-redis-dashboard-resources-dark.png#gh-dark-mode-only)

- The `api` resource links to **API**, **API reference (Scalar)** and **OpenAPI JSON**, and waits for `redis` to be healthy.
- **Simulate shoppers** (run mode) sends 8 concurrent shoppers through the same cart code as the storefront: most fill a cart and check out, one abandons its cart and one goes over the order limit, drops a grinder and checks out on the second try. The result is a JSON summary, for example `{"shoppers":8,"ordersPlaced":7,"abandonedCarts":1,"orderLimitRejections":1,"revenue":1025.25,...}`. Abandoned simulated carts expire after 45 seconds instead of 30 minutes, so the expiry metric moves quickly.
- `redis` links to Redis Insight (**Manage (Insights)**), where you can watch cart hashes and their TTLs.
- The `app` (YARP) resource links to the **Storefront**.

### Traces

![Aspire dashboard trace for one checkout click: the browser checkout span and its fetch cross the YARP proxy into the api's POST /carts/:cartId/checkout and the cart.checkout span, whose Redis HGETALL and EVAL (the Lua script that places the order) calls follow; cart.checkout is open to show its cart attributes, the order.placed event and a span link to the api cart.create span that created the cart (light theme)](./images/node-express-redis-trace-light.png#gh-light-mode-only)
![Aspire dashboard trace for one checkout click: the browser checkout span and its fetch cross the YARP proxy into the api's POST /carts/:cartId/checkout and the cart.checkout span, whose Redis HGETALL and EVAL (the Lua script that places the order) calls follow; cart.checkout is open to show its cart attributes, the order.placed event and a span link to the api cart.create span that created the cart (dark theme)](./images/node-express-redis-trace-dark.png#gh-dark-mode-only)

One click in the storefront is one trace, from the browser to Redis:

- `checkout` (browser) → `POST` (browser fetch, which adds `traceparent`) → `POST api/{**catch-all}` (YARP) → `POST /carts/:cartId/checkout` (api)
- → `cart.checkout`, with `cart.id`, `cart.line_count`, `cart.item_count`, `cart.subtotal`, `cart.age_seconds` and `order.id`, an `order.placed` event (or `checkout.rejected` with `checkout.reason`), and a **span link** to the trace that created the cart. The cart's `traceparent` is stored in Redis, so the context crosses the cache.
- → one span per Redis command: `HGETALL` reads the cart and `EVAL` runs the Lua script that places the order (the span shows the script and its arguments).

**Add** and the quantity buttons trace as `add to cart`, `change quantity` and `remove item` through `cart.add_item`, `cart.update_item` and `cart.remove_item`, each with one `EVAL` span for its Lua script. When the countdown runs out, the storefront checks the cart without renewing it as `refresh cart`. The expiry sweep traces as `cart.expire` (with a `cart.expired` event per cart) only when carts actually expired, and **Simulate shoppers** traces as `cart.simulate_shoppers` with one `cart.simulate_shopper` span per shopper. Page loads appear as `documentLoad` traces.

### Metrics

![Aspire dashboard metrics page for the Contoso.Cart meter charting cart.order.value, the order subtotal histogram in USD, with P50, P90 and P99 lines from several minutes of simulated shoppers (light theme)](./images/node-express-redis-metrics-light.png#gh-light-mode-only)
![Aspire dashboard metrics page for the Contoso.Cart meter charting cart.order.value, the order subtotal histogram in USD, with P50, P90 and P99 lines from several minutes of simulated shoppers (dark theme)](./images/node-express-redis-metrics-dark.png#gh-dark-mode-only)

The `Contoso.Cart` meter publishes:

| Instrument | Type | Unit | Attributes |
| --- | --- | --- | --- |
| `cart.items.added` | Counter | `{item}` | `product.category` |
| `cart.items.removed` | Counter | `{item}` | `product.category` |
| `cart.checkouts` | Counter | `{checkout}` | `cart.checkout.outcome` (`completed`, `over_limit`, `empty`) |
| `cart.order.value` | Histogram | `USD` | |
| `cart.carts.active` | Gauge | `{cart}` | |
| `cart.carts.expired` | Counter | `{cart}` | |

Metric attributes only use small, fixed sets of values; cart ids, order ids and SKUs go on spans and logs. The API also reports HTTP server metrics and Node.js runtime metrics (event loop, GC and heap).

### Structured logs

![Aspire dashboard structured logs for the api: pino entries for items added and removed and orders placed, with the Checkout rejected: $721.50 is over the $500.00 order limit warning selected to show its cartId, subtotal, orderLimit and itemCount attributes next to its trace and span ids (light theme)](./images/node-express-redis-logs-light.png#gh-light-mode-only)
![Aspire dashboard structured logs for the api: pino entries for items added and removed and orders placed, with the Checkout rejected: $721.50 is over the $500.00 order limit warning selected to show its cartId, subtotal, orderLimit and itemCount attributes next to its trace and span ids (dark theme)](./images/node-express-redis-logs-dark.png#gh-dark-mode-only)

The API logs with [pino](https://getpino.io), and the OpenTelemetry pino instrumentation sends each record to the dashboard with its fields as attributes. Entries such as `Order CC-7QK4MZ placed: 9 items, $309.00` carry `orderId`, `cartId`, `itemCount`, `lineCount`, `subtotal` and `cartAgeSeconds`; `Checkout rejected: $613.25 is over the $500.00 order limit` is a warning with `subtotal` and `orderLimit`; and the sweep logs `1 abandoned cart expired before checkout`. Request entries link to their trace.

### API reference

![Scalar API reference for the Contoso Coffee Cart API open on Check out a cart, whose description explains how a Lua script places each order only once, showing the cartId parameter, the 201 Order response schema and the 409 Order limit exceeded problem details example (light theme)](./images/node-express-redis-scalar-light.png#gh-light-mode-only)
![Scalar API reference for the Contoso Coffee Cart API open on Check out a cart, whose description explains how a Lua script places each order only once, showing the cartId parameter, the 201 Order response schema and the 409 Order limit exceeded problem details example (dark theme)](./images/node-express-redis-scalar-dark.png#gh-dark-mode-only)

Open **API reference (Scalar)** on the `api` resource. The hand-written OpenAPI 3.1 document (`api/openapi.js`) has tags, summaries, descriptions, typed schemas, realistic examples and problem details responses, and Scalar can send requests to the running API, both from that link and at `/api/scalar` on the storefront, where the document's server is `/api`.

## OpenTelemetry setup

- **API**: `api/instrumentation.js` starts the Node.js SDK with OTLP/HTTP (protobuf) exporters for traces, metrics and logs, plus the HTTP, Express, node-redis, pino and runtime instrumentations. The AppHost preloads it through `NODE_OPTIONS`, and it registers the `import-in-the-middle` loader hook so that Express and pino can be patched when they're imported from ES modules. Redis commands are only traced inside a request or domain span, so the background expiry sweep doesn't flood the trace list. The domain tracer and meter live in `api/telemetry.js`.
- **Browser**: `frontend/src/telemetry.ts` registers the web tracer with document-load and fetch instrumentation, and `frontend/src/lib/tracing.ts` wraps UI actions in spans. In run mode the Vite resource receives the dashboard's OTLP/HTTP endpoint (`ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL` in `aspire.config.json`) and API key. The browser posts spans to the same-origin `/otlp/v1/traces` path, which YARP forwards to the Vite dev server, which relays only that request (`POST /otlp/v1/traces`) to the dashboard and adds the API key server-side (see `frontend/vite.config.ts`). Because `/api` is also same-origin, the fetch instrumentation adds `traceparent` without CORS. Browser telemetry is disabled in the published static build.
- **YARP**: in run mode the AppHost sets `YARP_UNSAFE_OLTP_CERT_ACCEPT_ANY_SERVER_CERTIFICATE` on the YARP container, because it doesn't trust the local dashboard's development certificate. Without it, YARP's proxy spans are dropped and the trace goes straight from the browser to the API.

## Commands

```bash
aspire run      # Run locally
aspire deploy   # Deploy to Docker Compose
aspire do docker-compose-down-dc  # Teardown deployment
```

## Key Aspire Patterns

**YARP Routing** - Single endpoint with path-based routing:
```ts
const app = await builder.addYarp("app")
    .withConfiguration(async (yarp) =>
    {
        const apiCluster = await yarp.addClusterFromResource(api);
        await (await yarp.addRoute("api/{**catch-all}", apiCluster))
            .withTransformPathRemovePrefix("/api")
            // Pass the removed prefix in X-Forwarded-Prefix instead of YARP's default (its own path base).
            .withTransformXForwarded({ xPrefix: ForwardedTransformActions.Off })
            .withTransformRequestHeader("X-Forwarded-Prefix", "/api", { append: false });

        if (isRunMode)
        {
            const frontendCluster = await yarp.addClusterFromResource(frontend);
            await yarp.addRoute("{**catch-all}", frontendCluster);
        }
    })
    .publishWithStaticFiles(frontend);
```

**OpenTelemetry for Node.js** - Preload the SDK and export over OTLP/HTTP:
```ts
const api = await builder.addNodeApp("api", "./api", "index.js")
    .withEnvironment("NODE_OPTIONS", "--import ./instrumentation.js")
    .withOtlpExporter({ protocol: OtlpProtocol.HttpProtobuf })
    .waitFor(redis)
    .withReference(redis);
```

**Dashboard command** - A dev-only button on the API resource:
```ts
await api
    .withEnvironment("ENABLE_SHOPPER_SIMULATION", "true")
    .withHttpCommand("/simulate/shoppers", "Simulate shoppers", {
        methodName: "POST",
        resultMode: HttpCommandResultMode.Json,
    });
```

**Redis Connection** - Automatic connection string injection via the `REDIS_URI` environment variable

**WaitFor** - Ensures Redis starts before the API

## Security considerations

This sample is built to run and inspect locally. The API validates input at the boundary (cart ids must be UUIDs, SKUs must exist in the catalog, line quantities are 1-10, recent-order and simulation counts are bounded, and JSON bodies are limited to 10 KB), and Redis keys live under the `contoso-coffee:` prefix: carts expire after 30 minutes without activity and the recent-orders list is capped at 20. The following are known limitations to address before you deploy it:

- **No authentication: a cart id is the only key to a cart.** Cart ids are random UUIDs and no endpoint lists carts, but anyone who has one (from the browser's `localStorage`, logs or telemetry) can read, change, check out or delete that cart. There is no authorization or CSRF protection. Before deploying, tie carts to a signed-in user or session and check ownership on every cart operation.
- **Recent orders are global and public.** `GET /orders/recent` returns the latest 20 orders from every shopper (lines, totals, order ids and cart ids). That's fine for this demo, which has no personal data. Before adding customer data, scope orders to their owner and require authentication.
- **No rate limiting.** Each `POST /carts` keeps a Redis hash and an expiry-index entry for 30 minutes, so the number of keys is bounded only by request rate × TTL. Before deploying, add per-client rate limiting (for example in YARP or a gateway) and set a Redis memory limit and eviction policy.
- **The API reference is public once deployed.** YARP forwards `/api/*`, so `/api/scalar` and `/api/openapi.json` are served without authentication on the storefront's origin, and the Scalar page loads a version-pinned `@scalar/api-reference` script from jsDelivr. Before deploying, turn them off outside development or put them behind authentication, and self-host the script if you can't load third-party code.
- **The Vite dev server listens on every interface in run mode.** `host: true` in `frontend/vite.config.ts` lets the YARP container reach it, so anyone who can reach its port can call `/api` (including `POST /simulate/shoppers`) and post browser traces to `/otlp/v1/traces`, which the dev server relays with the dashboard's OTLP API key. Run it only on trusted networks, and send browser telemetry to an authenticated collector in production.
- **YARP accepts any dashboard certificate in run mode.** `YARP_UNSAFE_OLTP_CERT_ACCEPT_ANY_SERVER_CERTIFICATE` is set only in run mode, for the local dashboard's development certificate. Don't copy it to a deployment that exports to a real collector.
- **The shopper simulation has no authentication.** `POST /simulate/shoppers` (the **Simulate shoppers** command) exists only when the AppHost sets `ENABLE_SHOPPER_SIMULATION=true` in run mode. Never set it in a deployment.
- **Cart ids are recorded in telemetry.** Spans and logs carry `cart.id` and `cartId`, which work like access tokens to carts. Restrict access to the dashboard and your telemetry backend accordingly, or drop them before exporting.
- **The published storefront is plain HTTP.** In Docker Compose, YARP serves the `app` endpoint over HTTP. Before deploying, put TLS in front of it.

For production applications, see the [Node.js security best practices](https://nodejs.org/en/learn/getting-started/security-best-practices), [Express body parser limits documentation](https://expressjs.com/en/resources/middleware/body-parser.html), [Redis security documentation](https://redis.io/docs/latest/operate/oss_and_stack/management/security/), and [OWASP API Security Top 10](https://owasp.org/API-Security/editions/2023/en/0x11-t10/).
