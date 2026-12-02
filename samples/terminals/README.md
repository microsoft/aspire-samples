# Aspire terminals

Use interactive tools alongside your application without installing them on the host, copying connection strings, or leaving the Aspire dashboard.

| Sample | AppHost | API | Terminal features |
| --- | --- | --- | --- |
| [C# basics](./basics-csharp/) | File-based C# | ASP.NET Core | `WithTerminal()` and Redis `WithRepl()`, plus Scalar, `Contoso.Notes` traces/metrics/logs, and a **Seed sample notes** command |
| [TypeScript basics](./basics-typescript/) | TypeScript | Express/TypeScript | `withTerminal()` and Redis `withRepl()`, plus Scalar, `Contoso.Notes` traces/metrics/logs over OTLP/HTTP, and a **Seed sample notes** command |
| [Terminal automation](./automation-csharp/) | File-based C# | ASP.NET Core | Drive Slumber with `SendKeyAsync` / `WaitForTextAsync`, verify CRUD, handle repeat runs |
| [Custom docked SQL REPL](./docked-repl-csharp/) | File-based C# | rqlite HTTP API | Custom container resource and `TerminalService` / `TerminalPlacement.Dock` |

Each basic sample is standalone: its own API, Redis database, Dockerfile, and saved request collection. Both demonstrate the same round trip: create a note in a REST terminal UI, edit its underlying Redis value in a REPL, then read the changed value through the API. Both notes APIs also publish an OpenAPI document with a Scalar API reference, and emit the same `Contoso.Notes` spans, metrics, and structured logs, so every request sent from the terminal shows up in the dashboard's traces.

The automation sample reuses the C# basic sample's API and Slumber image source, but launches its own resources and supplies a separate request collection. The custom REPL sample is independent and uses rqlite's official image and SQL shell. Each sample has its own AppHost and can run separately.

## Two different terminal experiences

**Slumber** runs as the main process of a container. `WithTerminal()` / `withTerminal()` makes that process interactive in the dashboard's console view, including keyboard input and terminal resizing.

**Redis** continues running as a normal server. `WithRepl()` / `withRepl()` adds an on-demand **REPL** resource action that launches an authenticated `redis-cli` terminal. It does not attach interactive input to the Redis server process.

The REST client is [Slumber](https://github.com/LucasPickering/slumber), an MIT-licensed Rust application with YAML request collections and environment substitution. The basic samples package checksum-verified Slumber 5.3.0 binaries for Linux ARM64/AMD64 in a non-root container, with Vim as the default editor. No host Slumber or Vim installation is required.

## Aspire version

These samples target the Aspire **17.0.0** CLI and packages, matching the repository.

Install the matching CLI using the [root installation instructions](../../README.md#aspire-version).
Packages restore from NuGet.org once published, without staging feeds or sample-specific NuGet configuration.

The terminal APIs remain experimental in Aspire 17.0.0, but terminal CLI commands no longer require a feature flag.
When updating, align the CLI and package versions across the repository and repeat the interactive walkthroughs.

## Security considerations

These are local-development examples, not deployment samples. Each sample's README lists its own limitations; across the collection:

- **The HTTP APIs have no authentication.** Anyone who can reach the notes APIs or rqlite's HTTP API can read, change, or delete the data. Before deploying anything like them, add authentication and authorization, use HTTPS, and keep the databases on a private network.
- **Dashboard access is powerful.** The Redis and SQL REPLs grant database access, Slumber's terminal can run shell commands inside its container, and the automation command restarts Slumber and resets its reserved note. Keep the dashboard private to trusted users.
- **Demo endpoints are unauthenticated and local only.** The **Seed sample notes** endpoint, Scalar, and the OpenAPI documents exist only in run mode (Development for the C# API). The seed endpoint takes no body, so a web page open in the same browser could trigger it with a cross-site `POST`. The TypeScript API reference loads a version-pinned Scalar script from jsDelivr. Don't enable these outside local development.
- **The TypeScript API listens on all interfaces,** so other hosts on the network can reach it unless a firewall blocks its port.
- **Telemetry and data.** Note IDs appear on spans and in logs (note text doesn't), Slumber reaches the APIs over plain HTTP on the local container connection, and no sample uses a persistent volume. Use only disposable, non-sensitive data.
