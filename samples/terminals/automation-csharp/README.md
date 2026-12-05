# Terminal automation: C# AppHost

Drive a real REST TUI from AppHost code. **Run terminal walkthrough** presses keys in Slumber, waits for its responses, and independently checks the API after creating, reading, updating, and deleting a note.

![Aspire dashboard Terminal view of Slumber after the walkthrough, with 04 - Delete automation note selected, its 204 No Content response, and the Terminal walkthrough complete popup confirming that create, read, update and delete all passed (light theme)](./images/automation-csharp-walkthrough-light.png#gh-light-mode-only)
![Aspire dashboard Terminal view of Slumber after the walkthrough, with 04 - Delete automation note selected, its 204 No Content response, and the Terminal walkthrough complete popup confirming that create, read, update and delete all passed (dark theme)](./images/automation-csharp-walkthrough-dark.png#gh-dark-mode-only)

## Prerequisites and startup

- Aspire CLI **17.0.0**, installed using the [root installation instructions](../../../README.md#aspire-version).
- The .NET 10 SDK selected by [`samples/global.json`](../../global.json).
- A running Linux container runtime.

See the collection's [Aspire version requirements](../README.md#aspire-version). Keep the sibling [`basics-csharp`](../basics-csharp/) directory: this sample reuses its API, ServiceDefaults, and Slumber Dockerfile rather than duplicating them. It launches its **own** API, Redis, and Slumber resources; the basic AppHost does not need to be running.

From this directory:

```sh
aspire restore --apphost apphost.cs
aspire start --apphost apphost.cs --isolated
aspire wait --apphost apphost.cs
```

Open the dashboard and select the highlighted **Run terminal walkthrough** (**Play**) button on the `slumber` resource, or choose **Run terminal walkthrough** from its actions menu. An interaction-service confirmation explains that Slumber must restart to put its terminal in a known state and that the reserved `automation` note will be reset. Choose **Restart and run** to continue, or **Cancel** to leave the terminal and data unchanged. Do not type into Slumber or resize its terminal during the walkthrough. Open Slumber's **Terminal** view to watch the keys arrive.

Use the highlighted button for repeat runs. If an overflow menu retains a stale disabled command after completion, use the highlighted button or reload the page to refresh the command state.

Alternatively, run the same command without a browser:

```sh
aspire resource slumber walkthrough --apphost apphost.cs --non-interactive
```

This explicit non-interactive invocation skips the confirmation and logs that it will restart Slumber and reset the reserved note. It retains the original headless automation behavior.

Success leaves **04 - Delete automation note** selected with **204 No Content** and shows a **Terminal walkthrough complete** popup summarizing the verified CRUD round trip. Choose **Done** to return to Slumber and run again. No completion popup is shown for canceled or failed automation, and non-interactive invocations report their result through the CLI instead.

The command logs each verified step to the Slumber resource and fails if a screen or API assertion fails. View those messages with `aspire logs slumber --apphost apphost.cs` (the output also contains the TUI's terminal escape sequences).

## What the sample demonstrates

[`apphost.cs`](./apphost.cs) acquires the resource-owned terminal with `TerminalService.TryGetTerminal("resource:slumber:0", ...)`. The final `0` identifies the only replica. It uses `SendKeyAsync` for navigation and `WaitForTextAsync` for actual rendered output; it does not use sleeps as evidence of request completion.

Each run:

1. Acquires a non-blocking semaphore so two walkthroughs cannot type simultaneously.
2. Uses `IInteractionService.PromptConfirmationAsync` when interactions are available. Cancellation returns without changing resources or data. After confirmation, it waits for the API to be healthy and removes only the reserved `automation` note through HTTP.
3. Restarts only Slumber and waits for a new running container ID, resetting its selection and in-memory history.
4. Waits for each recipe's empty history, sends the request, and waits for its expected status. It also checks response text and verifies API state; deletion must produce an independent HTTP 404.
5. Releases the terminal handle without stopping Slumber, leaving the final response visible, and displays the completion message when interactions are available.

The [four recipes](./requests.yml) use `persist: false`, so saved responses cannot satisfy the next run's assertions. The request collection is mounted **read-only**; edit the repository file, not Vim inside Slumber. API endpoint injection still comes from Aspire, with no hard-coded host port.

The command honors cancellation and has a two-minute automation deadline, starting after confirmation, in addition to the terminal API's per-wait timeout. Time spent deciding at the confirmation prompt or dismissing the completion popup does not consume that deadline. Failures are logged and returned as failed resource commands. A failed run may leave the `automation` note behind; the next run resets it. No other notes are deleted.

This is deliberately a version-specific TUI automation example: changing the collection order, Slumber version, or screen layout can require updating its assertions. Human input and other clients editing the reserved note during a run are not supported. Normal manual use is available again once the command finishes.

## What to explore in the Aspire dashboard

### Resources and commands

![Aspire dashboard resources table with redis, slumber and api running, the highlighted Play button on the slumber row, and its actions menu open on Run terminal walkthrough with the command's description (light theme)](./images/automation-csharp-dashboard-resources-light.png#gh-light-mode-only)
![Aspire dashboard resources table with redis, slumber and api running, the highlighted Play button on the slumber row, and its actions menu open on Run terminal walkthrough with the command's description (dark theme)](./images/automation-csharp-dashboard-resources-dark.png#gh-dark-mode-only)

- **slumber** has the highlighted **Run terminal walkthrough** command, and its **Terminal** view shows the keys the AppHost sends. The command stays disabled unless Slumber is running.
- **redis** has the **REPL** action, so you can watch the `automation` field appear in and disappear from the `notes` hash (`HGETALL notes`) between runs.
- **api** is the reused [`basics-csharp`](../basics-csharp/) notes API. The AppHost labels its endpoint **Notes API** and links its **API reference (Scalar)** and **OpenAPI JSON**.

### Structured logs and traces

![Aspire dashboard structured logs for the api filtered to automation, listing two walkthroughs as Note automation was not found, Created, Read, Replaced, Deleted and not found again, with the NoteCreated entry open to show NoteId, TextLength, RequestPath and its trace and span IDs (light theme)](./images/automation-csharp-logs-light.png#gh-light-mode-only)
![Aspire dashboard structured logs for the api filtered to automation, listing two walkthroughs as Note automation was not found, Created, Read, Replaced, Deleted and not found again, with the NoteCreated entry open to show NoteId, TextLength, RequestPath and its trace and span IDs (dark theme)](./images/automation-csharp-logs-dark.png#gh-dark-mode-only)

Filter the **api** structured logs to `automation` to see one walkthrough as API events: the reset's `Note automation was not found`, then `Created note automation (30 characters)`, the reads that Slumber and the AppHost's checks make after each step, `Replaced note automation`, `Deleted note automation`, and the final check's `not found`. Each entry links to its trace. Requests that Slumber sends appear as `PUT`, `GET` and `DELETE /notes/{id}` traces (with `user_agent.original` `slumber/5.3.0`) containing the `notes.write`, `notes.read` or `notes.delete` span and the Redis command. The reused API's `Contoso.Notes` meter counts the operations; see the [basics sample](../basics-csharp/README.md#what-to-explore-in-the-aspire-dashboard) for its spans, metrics and API reference.

## Repeatability and cleanup

Run the command twice to exercise both initial and repeated execution. No browser needs to be attached. The API reused here has its own focused tests:

```sh
dotnet test ../basics-csharp/tests/Notes.Tests.csproj
aspire stop --apphost apphost.cs
```

Stopping this AppHost does not stop a separately running basic sample.

## Security considerations

This is a local demonstration, not a production deployment. Known limitations:

- **No authentication on the reused notes API.** Anyone who can reach its port can list, replace, and delete every note. Before deploying, add authentication and authorization, serve it over HTTPS, and keep Redis on a private network.
- **Development-only endpoints are unauthenticated.** The reused API maps Scalar, the OpenAPI document, and `POST /dev/notes/seed` in the Development environment, which is how this AppHost runs it (this AppHost adds no seed command, but the endpoint still exists). The seed endpoint takes no body, so any web page open in the same browser could trigger it with a plain cross-site `POST`; it only rewrites five fixed sample notes. Don't run the API in Development outside local development.
- **Dashboard access is powerful.** Anyone with dashboard access can run **Run terminal walkthrough**, which restarts Slumber and resets the reserved `automation` note; the non-interactive CLI invocation skips the confirmation. The Redis **REPL** is an authenticated `redis-cli`, and Slumber's terminal can run shell commands inside its container as a non-root user. Keep the dashboard private to trusted users.
- **Note IDs appear in telemetry.** IDs such as `automation` are recorded on spans and in log messages; note text is not. Don't use sensitive values as note IDs.
- **Plain HTTP and disposable data.** Slumber calls the API over HTTP on the local container connection, and Redis has no persistent volume. Use only disposable, non-sensitive notes, and use HTTPS before sending real data.
