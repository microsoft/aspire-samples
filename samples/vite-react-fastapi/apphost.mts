import {
    createBuilder,
    ForwardedTransformActions,
    HttpCommandResultMode,
    OtlpProtocol,
    refExpr,
} from "./.aspire/modules/aspire.mjs";

const builder = await createBuilder();
const executionContext = await builder.executionContext();
const isRunMode = await executionContext.isRunMode();

await builder.addDockerComposeEnvironment("dc");

// The FastAPI task board API exports traces, metrics and logs to the dashboard (see api/telemetry.py).
const api = await builder.addUvicornApp("api", "./api", "main:app")
    .withHttpHealthCheck({ path: "/health" });

// The API sits behind YARP at /api, so link its own endpoint for the docs.
const apiEndpoint = await api.getEndpoint("http");
await api
    .withUrl(refExpr`${apiEndpoint}/scalar`, { displayText: "API reference (Scalar)" })
    .withUrl(refExpr`${apiEndpoint}/openapi.json`, { displayText: "OpenAPI JSON" });

if (isRunMode)
{
    // Dev-only demo endpoints plus dashboard buttons that fill the board and generate activity,
    // so traces, metrics and structured logs light up without touching the UI.
    await api
        .withEnvironment("ENABLE_DEMO_ENDPOINTS", "true")
        .withHttpCommand("/demo/seed", "Seed sample data", {
            commandName: "seed-sample-data",
            description: "POST /demo/seed: replace the board with a dozen realistic platform-team tasks.",
            confirmationMessage: "Replace every task on the board with the sample data? Your current tasks will be lost.",
            methodName: "POST",
            iconName: "DatabaseArrowUp",
            isHighlighted: true,
            resultMode: HttpCommandResultMode.Json,
        })
        .withHttpCommand("/demo/simulate", "Simulate traffic", {
            commandName: "simulate-traffic",
            description: "POST /demo/simulate: new tasks arrive, get picked up, blocked and completed (one blocked -> done move is rejected).",
            methodName: "POST",
            iconName: "ArrowSync",
            isHighlighted: true,
            resultMode: HttpCommandResultMode.Json,
        });
}

// Browser telemetry: the Vite dev server gets the dashboard's OTLP/HTTP endpoint and API key,
// and relays the browser's same-origin `POST /otlp/v1/traces` requests to it (see frontend/vite.config.js).
const frontend = await builder.addViteApp("frontend", "./frontend")
    .withReference(api)
    .waitFor(api)
    .withOtlpExporter({ protocol: OtlpProtocol.HttpProtobuf });

const app = await builder.addYarp("app")
    .withConfiguration(async (yarp) =>
    {
        // `https+http` picks the API's https endpoint when it has one (run mode, with the local
        // development certificate) and plain http otherwise (inside the Docker Compose network).
        const apiCluster = await yarp.addClusterWithDestination("api", "https+http://api");
        if (isRunMode)
        {
            // Local development certificate only.
            await apiCluster.withHttpClientConfig({ dangerousAcceptAnyServerCertificate: true });
        }
        await (await yarp.addRoute("api/{**catch-all}", apiCluster))
            .withTransformPathRemovePrefix("/api")
            // Tell FastAPI it's served under /api, so its OpenAPI document and Scalar page work at
            // /api/scalar. YARP's default X-Forwarded-Prefix comes from its own (empty) path base and
            // would drop this header, so turn that one off.
            .withTransformXForwarded({ xPrefix: ForwardedTransformActions.Off })
            .withTransformRequestHeader("X-Forwarded-Prefix", "/api", { append: false });

        if (isRunMode)
        {
            // Everything else (the app, Vite HMR and `/otlp`) goes to the Vite dev server.
            const frontendCluster = await yarp.addClusterFromResource(frontend);
            await yarp.addRoute("{**catch-all}", frontendCluster);
        }
    })
    .withReference(api)
    .withExternalHttpEndpoints()
    .publishWithStaticFiles(frontend)
    .withExplicitStart();

if (isRunMode)
{
    // The YARP container doesn't trust the dashboard's local development certificate, so its
    // proxy spans would be dropped. Local dashboard only; without this the trace still flows
    // browser -> API, just without the YARP hop.
    await app.withEnvironment("YARP_UNSAFE_OLTP_CERT_ACCEPT_ANY_SERVER_CERTIFICATE", "true");
}

await builder.build().run();
