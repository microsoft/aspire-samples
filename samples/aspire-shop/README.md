# Aspire Shop

![Aspire Shop storefront showing the product catalog with hoodies, mugs and T-shirts, a cart badge holding four items, and the signed-in Demo Shopper with a Sign out button (light theme)](./images/aspire-shop-app-light.png#gh-light-mode-only)
![Aspire Shop storefront showing the product catalog with hoodies, mugs and T-shirts, a cart badge holding four items, and the signed-in Demo Shopper with a Sign out button (dark theme)](./images/aspire-shop-app-dark.png#gh-dark-mode-only)

Browse a product catalog served by the Catalog service, fill a cart held by the Basket service, and check out. Built with [Aspire](https://aspire.dev).

The sample also shows what Aspire gives you while you build: the Catalog API is documented with OpenAPI and Scalar and linked from the dashboard, shoppers sign in with a Keycloak container to check out, every service emits domain traces, metrics, and structured logs, and dashboard commands reset the catalog database or simulate a stream of shoppers so the telemetry pages fill up in seconds.

![Aspire Shop order confirmation listing the ordered hoodie, mugs and T-shirt next to an order summary with the order number, the signed-in shopper who placed it, the item count and a $94.00 total (light theme)](./images/aspire-shop-checkout-light.png#gh-light-mode-only)
![Aspire Shop order confirmation listing the ordered hoodie, mugs and T-shirt next to an order summary with the order number, the signed-in shopper who placed it, the item count and a $94.00 total (dark theme)](./images/aspire-shop-checkout-dark.png#gh-dark-mode-only)

The app consists of four .NET services:

- **AspireShop.Frontend**: An ASP.NET Core Blazor app that displays a paginated catalog of products, lets users add products to a shopping cart, and checks the cart out into an order once the shopper signs in with Keycloak.
- **AspireShop.CatalogService**: An HTTP API that provides access to the catalog of products stored in a PostgreSQL database. It's documented with OpenAPI and [Scalar](https://scalar.com) and returns [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem details for errors.
- **AspireShop.BasketService**: A gRPC service that provides access to the shopping cart stored in Redis and turns it into an order at checkout.

The AppHost also runs PostgreSQL, Redis, and a [Keycloak](https://www.keycloak.org) container that signs shoppers in.
The AppHost is a file-based app, `apphost.cs`, in this directory. The services are projects because the tools they use (Blazor, gRPC code generation, and `dotnet ef`) need a project file. The app also includes two .NET class library projects: **AspireShop.CatalogDb**, which holds the catalog's EF Core `DbContext`, migrations, and seed data, and **AspireShop.ServiceDefaults**, which contains the code-based defaults used by the .NET service projects, including OpenTelemetry registration for every `AspireShop.*` meter and activity source.

Dependabot doesn't update the `#:package` versions in `apphost.cs` yet, so they're updated by hand as described in the [contributing guide](../../CONTRIBUTING.md#engineering-rules).

## Prerequisites

- [Aspire development environment](https://aspire.dev/get-started/prerequisites/)
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)

## Database migrations

The AppHost applies the catalog's EF Core migrations with the [Aspire EF Core hosting integration](https://aspire.dev/integrations/databases/efcore/migrations/) (`Aspire.Hosting.EntityFrameworkCore`, in preview):

```csharp
var catalogMigrations = catalogService.AddEFMigrations("catalog-migrations")
    .WithMigrationsProject("./AspireShop.CatalogDb/AspireShop.CatalogDb.csproj")
    .WithReference(catalogDb)
    .WaitFor(catalogDb)
    .RunDatabaseUpdateOnStart()
    .PublishAsMigrationBundle(publishContainer: true);

catalogService.WaitForCompletion(catalogMigrations);
```

- **On start**: the `catalog-migrations` resource runs `dotnet ef database update`, using the catalog service as the startup project and `AspireShop.CatalogDb` as the migrations project. The catalog service waits for it to finish.
- **Seeding**: the catalog service registers its `DbContext` with `UseCatalogSeeding()`, which configures EF Core's `UseSeeding` and `UseAsyncSeeding`. EF Core runs them after it applies migrations, so `dotnet ef database update` adds the catalog brand, types, and products when the tables are empty.
- **When you deploy**: `PublishAsMigrationBundle(publishContainer: true)` builds an [EF Core migration bundle](https://learn.microsoft.com/ef/core/managing-schemas/migrations/applying#bundles) during `aspire publish` and deploys it as a container that applies the migrations before the catalog service starts.

## Running the app

If using the Aspire CLI, run `aspire run` from this directory.

If using VS Code, open this directory as a workspace and launch the file-based AppHost, `apphost.cs`, using either the Aspire or C# debuggers.

If using Visual Studio, open `apphost.cs` and launch/debug it. The solution file `AspireShop.slnx` contains the service projects.

If using the .NET CLI, run `dotnet run apphost.cs` from this directory.

## Signing in with Keycloak

Browsing and filling the cart don't need an account, but checkout does. Select **Sign in** in the top bar, or **Sign in to check out** in the cart, and sign in on the Keycloak page with the demo shopper:

| Username | Password |
| --- | --- |
| `shopper` | `shopper` |

These credentials are for local development only. Here's how it's wired:

- **Realm import**: the AppHost adds Keycloak with `AddKeycloak("keycloak")` (`Aspire.Hosting.Keycloak`) and imports `realms/aspireshop-realm.json` with `WithRealmImport`. The realm defines one confidential OpenID Connect client, `storefront`, and the demo shopper. Keycloak fills the file's `${...}` placeholders from environment variables that the AppHost sets: the client secret, and the storefront URLs that Keycloak accepts as sign-in and sign-out redirects.
- **Client secret**: `storefront-client-secret` is a secret parameter with a generated default, so a 32-character secret is created on the first run and saved to the AppHost's user secrets. The AppHost passes the same value to Keycloak and to the frontend.
- **Frontend**: `AddKeycloakOpenIdConnect("keycloak", realm: "aspireshop")` (`Aspire.Keycloak.Authentication`) resolves Keycloak through service discovery, and a cookie keeps the shopper signed in. `/account/login` starts the sign-in, and `/account/logout` is an antiforgery-protected form post that signs out of the storefront and Keycloak.
- **Checkout**: the cart page checks out only for a signed-in shopper, and otherwise sends the shopper to Keycloak and back to the cart. The order confirmation shows who placed the order, and the frontend's `checkout` span and `OrderPlacedForCustomer` log record the shopper's Keycloak user id (`sub`).
- **Keycloak settings in run mode**: the AppHost sets `KC_HOSTNAME=localhost`, and `QUARKUS_HTTP_HTTP2=false` to avoid HTTP 431 (request header fields too large) errors. The container has no data volume, so the realm is imported fresh on every run.

The **Simulate shopper traffic** command calls the Basket service directly from the frontend process, so simulated shoppers check out without signing in.

Keycloak sign-in is adapted from Alistair Matthews' [#1738](https://github.com/microsoft/aspire-samples/pull/1738) and Damian Edwards' original Keycloak sample.

## What to explore in the Aspire dashboard

### Resources and commands

![Aspire dashboard resources page with every AspireShop resource running, including keycloak and the storefront-client-secret parameter, and the frontend actions menu open on the Simulate shopper traffic command and its description (light theme)](./images/aspire-shop-dashboard-resources-light.png#gh-light-mode-only)
![Aspire dashboard resources page with every AspireShop resource running, including keycloak and the storefront-client-secret parameter, and the frontend actions menu open on the Simulate shopper traffic command and its description (dark theme)](./images/aspire-shop-dashboard-resources-dark.png#gh-dark-mode-only)

- On the **frontend** resource, run **Simulate shopper traffic**. It starts 20 simulated shoppers who browse one or two catalog pages, add items to a basket, and then check out, abandon the basket, or leave it open. The command result is a JSON summary such as `{"shoppers":20,"ordersPlaced":15,"basketsAbandoned":4,"basketsLeftOpen":1,"failed":0,"revenue":1264.0}`. The endpoint behind it, `POST /dev/simulate-traffic`, is only mapped in development.
- On the **catalogservice** resource, open **API reference (Scalar)** to try the Catalog API, or **OpenAPI JSON** to see the raw document. The raw endpoint URLs are listed on the resource details page.
- On the **catalog-migrations** resource, run **Reset Database** to return the catalog to its seeded state. The EF Core integration drops the database and re-applies every migration, and EF Core's seeding adds the products again. The resource also has commands to update or drop the database, add or remove migrations, and show migration status.
- The **postgres** resource has pgAdmin and the **basketcache** resource has Redis Commander, for inspecting the underlying data.

### API reference

![Scalar API reference for the Aspire Shop Catalog API showing the List catalog items operation with its documented query parameters, 200 and 400 responses, and an example page of products (light theme)](./images/aspire-shop-scalar-light.png#gh-light-mode-only)
![Scalar API reference for the Aspire Shop Catalog API showing the List catalog items operation with its documented query parameters, 200 and 400 responses, and an example page of products (dark theme)](./images/aspire-shop-scalar-dark.png#gh-dark-mode-only)

| Method | Route | Description |
| --- | --- | --- |
| `GET` | `/api/v1/catalog/items/type/all` | A page of catalog items, using keyset pagination (`before`, `after`, and `pageSize` from 1 to 50) |
| `GET` | `/api/v1/catalog/items/type/all/brand/{catalogBrandId}` | A page of catalog items for one brand |
| `GET` | `/api/v1/catalog/items/{catalogItemId}` | A single catalog item, including its brand and type |
| `GET` | `/api/v1/catalog/items/{catalogItemId}/image` | The product image as a PNG |

Invalid paging (`before` and `after` together, a cursor below 1, or a `pageSize` outside 1 to 50) returns a `400` validation problem, and an unknown item returns a `404` problem. `AspireShop.CatalogService/CatalogService.http` has a request for each case.

### Traces

![Aspire dashboard trace of a simulated shopper session that spans the frontend, the catalog service and PostgreSQL, and the basket service and Redis, with the checkout basket span selected to show its order attributes and its basket.taken and order.created events (light theme)](./images/aspire-shop-trace-light.png#gh-light-mode-only)
![Aspire dashboard trace of a simulated shopper session that spans the frontend, the catalog service and PostgreSQL, and the basket service and Redis, with the checkout basket span selected to show its order attributes and its basket.taken and order.created events (dark theme)](./images/aspire-shop-trace-dark.png#gh-dark-mode-only)

- **simulated shopper session**: each simulated shopper gets its own trace, linked to the command request that started the simulation. It shows the shopper browsing the catalog (frontend → catalog service → PostgreSQL), adding items to the cart (frontend → gRPC → basket service → Redis), and checking out.
- **checkout**: the frontend `checkout` span wraps the `BasketApi.Basket/CheckoutBasket` gRPC call. In the basket service, the `checkout basket` span carries `aspireshop.buyer.id`, `aspireshop.order.id`, `aspireshop.order.item_count`, `aspireshop.order.total`, and `aspireshop.checkout.outcome`, and records the `basket.taken` and `order.created` events. The basket is taken with a single Redis `GETDEL`, so when two checkouts of the same basket overlap, only one creates an order and the other is rejected as `not_found`.
- **add to cart**: the frontend span covers reading the basket and the gRPC `UpdateBasket` call. The basket service saves the basket with Redis `SET ... GET`, and its `update basket` span records a `basket.changed` event with the number of items added and removed compared with the basket that write replaced. `UpdateBasket` accepts quantities from 1 to 99 and unit prices of zero or more, and returns `InvalidArgument` for anything else.
- **Catalog requests**: the catalog service tags its request spans with `aspireshop.catalog.filter`, `aspireshop.catalog.page.direction`, `aspireshop.catalog.page.size`, and `aspireshop.catalog.page.item_count`.

### Metrics

![Aspire dashboard metrics page charting aspireshop.basket.order.value P50, P90 and P99 in USD with exemplars under simulated shopper traffic (light theme)](./images/aspire-shop-metrics-light.png#gh-light-mode-only)
![Aspire dashboard metrics page charting aspireshop.basket.order.value P50, P90 and P99 in USD with exemplars under simulated shopper traffic (dark theme)](./images/aspire-shop-metrics-dark.png#gh-dark-mode-only)

| Meter | Instrument | Description |
| --- | --- | --- |
| `AspireShop.Catalog` | `aspireshop.catalog.pages.served` | Catalog pages served, by filter and page direction |
| `AspireShop.Catalog` | `aspireshop.catalog.page.items` | Histogram of items per page |
| `AspireShop.Catalog` | `aspireshop.catalog.item.lookups` | Single-item lookups, by whether the item was found |
| `AspireShop.Basket` | `aspireshop.basket.items.added` / `aspireshop.basket.items.removed` | Units added to and removed from baskets |
| `AspireShop.Basket` | `aspireshop.basket.open.net_change` | Up-down counter of the net change in open baskets since the service started (created minus checked out or deleted). Baskets kept in Redis across a restart aren't counted, so it can go below zero |
| `AspireShop.Basket` | `aspireshop.basket.checkouts` | Checkout attempts, by outcome (`completed`, `empty`, `not_found`) |
| `AspireShop.Basket` | `aspireshop.basket.order.value` | Histogram of order totals, in USD |
| `AspireShop.Frontend` | `aspireshop.frontend.catalog.page_views` | Catalog pages requested by the storefront, by page direction |
| `AspireShop.Frontend` | `aspireshop.frontend.checkout.duration` | Histogram of end-to-end checkout time, in seconds, by outcome |
| `AspireShop.Frontend` | `aspireshop.frontend.shopper_sessions.active` | Simulated shopper sessions in progress |

Metric tags are limited to bounded values such as the page direction and checkout outcome. Buyer and order IDs only appear on spans and logs. The histograms record inside the request's span, so their exemplars link to the trace that produced each point.

### Structured logs

![Aspire dashboard structured logs for the basket service filtered to created orders, with an OrderCreated entry open to show its OrderId, BuyerId, ItemCount and OrderTotal properties and trace link (light theme)](./images/aspire-shop-logs-light.png#gh-light-mode-only)
![Aspire dashboard structured logs for the basket service filtered to created orders, with an OrderCreated entry open to show its OrderId, BuyerId, ItemCount and OrderTotal properties and trace link (dark theme)](./images/aspire-shop-logs-dark.png#gh-dark-mode-only)

Each service logs its key events with source-generated `[LoggerMessage]` methods (`Log.cs` in each project), so values such as `OrderId`, `BuyerId`, `ItemCount`, `OrderTotal`, `CatalogFilter`, `PageDirection`, and `ShopperOutcome` arrive as properties you can filter on. Each entry links to the trace that produced it.

## Security considerations

This sample is built for local development and leaves out several things a production shop needs. Before you deploy it or reuse its patterns, address these known limitations:

- **Sign-in only guards checkout, and the cart is shared**: browsing and the cart need no account, and every browser uses the same buyer id (`user`), so anyone who can reach the storefront can view or change the same cart, and a signed-in shopper checks out whatever it holds. Before deploying, key the basket by the signed-in user's id (`sub`) and merge the anonymous cart into it at sign-in.
- **Demo identity provider**: Keycloak runs in development mode (`start-dev`) with its embedded H2 database, the realm import seeds a `shopper` user whose password is `shopper`, and the realm's redirect URIs are the local storefront URLs. For a deployment, run Keycloak in production mode with its own database and TLS, remove the demo user, and register the deployed storefront URLs. The frontend only accepts Keycloak metadata over plain HTTP in the Development environment.
- **Internal services accept any caller**: the gRPC Basket service and the Catalog API have no authentication or authorization; the Keycloak sign-in only protects the storefront's checkout. The AppHost only exposes the frontend externally; keep the other services internal and add service-to-service authentication before running them anywhere shared.
- **Order totals use prices captured by the frontend**: the Basket service totals each order from the unit prices stored with the basket items, and only checks that quantities are from 1 to 99 and prices aren't negative. A real checkout re-prices every item from the catalog on the server, and checks stock, before it creates the order.
- **Development-only endpoints**: `POST /dev/simulate-traffic` on the frontend backs the **Simulate shopper traffic** command. It's mapped only in the Development environment, has no authentication or antiforgery protection, and listens on a fixed localhost port, so another page open in your browser could call it unless the browser blocks requests to local addresses. Never set `ASPNETCORE_ENVIRONMENT=Development` in a deployment.
- **Seed data runs with migrations**: EF Core seeding adds the demo catalog whenever migrations are applied to an empty catalog, including from the deployed migration bundle. Remove `UseCatalogSeeding()` or replace the seed data before deploying a real catalog.
- **API reference is Development-only**: `/scalar` and `/openapi/v1.json` are mapped only in the Development environment, so the dashboard links return `404` elsewhere. If you need the API reference in a deployed environment, serve it behind authentication.
- **Telemetry includes buyer, customer, and order data**: spans and logs record buyer ids, the signed-in shopper's Keycloak user id, order ids, and order totals. Treat the telemetry store as holding personal data, or remove or hash the ids before exporting telemetry.
- **Order numbers are short display ids**: an order number (`ORD-` plus 8 hexadecimal characters) is easy to guess. Don't use it to look up orders or as an access token; use a full unique id tied to the buyer.
- **Open baskets never expire**: baskets that shoppers, or the traffic simulator, leave open stay in Redis with no expiry, on a persistent data volume. Clear them with Redis Commander or by deleting the volume, and give basket keys an expiry before deploying.
