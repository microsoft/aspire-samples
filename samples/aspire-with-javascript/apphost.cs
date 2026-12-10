#!/usr/bin/env dotnet
#:package Aspire.Hosting.AppHost@17.0.0
#:package Aspire.Hosting.Browsers@17.0.0-preview.1.26567.5
#:package Aspire.Hosting.Dotnet@17.0.0
#:package Aspire.Hosting.JavaScript@17.0.0
#:package Microsoft.Extensions.Hosting@11.0.0
#:property AssemblyName=AspireJavaScript.AppHost
#:property UserSecretsId=6ec891d1-c9d2-4da9-8c6b-12a6c40f11d5
#:property TargetFramework=net11.0
#:property PublishAot=false

// WithBrowserLogs is experimental in Aspire 17. PublishAsStaticWebsite is stable as of Aspire 17.0.1, but 17.0.0
// still flags it with ASPIREJAVASCRIPT001.
#pragma warning disable ASPIREBROWSERLOGS001, ASPIREJAVASCRIPT001

var builder = DistributedApplication.CreateBuilder(args);

var shipmentsApi = builder.AddDotnetProject("shipmentsapi", "AspireJavaScript.MinimalApi/Program.cs")
    .WithExternalHttpEndpoints()
    .WithHttpHealthCheck("/health")
    .WithUrls(context =>
    {
        // Surface the API reference (mapped in Development only) and keep the raw endpoint URLs on the details page
        foreach (var url in context.Urls)
        {
            url.DisplayLocation = UrlDisplayLocation.DetailsOnly;
        }

        var endpoint = context.GetEndpoint("https") is { Exists: true } https ? https : context.GetEndpoint("http");
        context.Urls.Add(new() { Url = "/scalar", DisplayText = "API reference (Scalar)", Endpoint = endpoint });
        context.Urls.Add(new() { Url = "/openapi/v1.json", DisplayText = "OpenAPI JSON", Endpoint = endpoint });
    })
    .WithHttpCommand("/dev/simulate-lookups", "Simulate tracking lookups", commandName: "simulate-lookups", commandOptions: new()
    {
        Description = "Runs 10 board queries and 30 tracking lookups (including mistyped tracking numbers and shipments with exceptions) so traces, metrics, and logs populate.",
        IconName = "VehicleTruckProfile",
        IsHighlighted = true,
        ResultMode = HttpCommandResultMode.Json
    });

// Each front end proxies /api to the shipments API (same origin, so the browser's `traceparent` header
// reaches the API) and relays the browser's POST /otlp/v1/traces to the dashboard's OTLP/HTTP endpoint,
// so browser spans join the same trace. OTLP/HTTP is required because browsers can't speak gRPC.
// When published, each front end becomes its own static website served by YARP, which proxies /api to the
// shipments API. The OTLP relay is a dev-server feature, so published sites don't export browser telemetry.
builder.AddJavaScriptApp("angular", "AspireJavaScript.Angular", runScriptName: "start")
    .WithNpm(installCommand: "ci")
    .WithReference(shipmentsApi)
    .WaitFor(shipmentsApi)
    .WithHttpEndpoint(env: "PORT")
    .WithExternalHttpEndpoints()
    .WithUrlForEndpoint("http", url => url.DisplayText = "Angular tracking board")
    .WithOtlpExporter(OtlpProtocol.HttpProtobuf)
    .PublishAsStaticWebsite("/api", shipmentsApi, options => options.OutputPath = "dist/tracking-board/browser");

builder.AddJavaScriptApp("react", "AspireJavaScript.React", runScriptName: "start")
    .WithNpm(installCommand: "ci")
    .WithReference(shipmentsApi)
    .WaitFor(shipmentsApi)
    .WithEnvironment("BROWSER", "none") // Disable opening browser on npm start
    .WithHttpEndpoint(env: "PORT")
    .WithExternalHttpEndpoints()
    .WithUrlForEndpoint("http", url => url.DisplayText = "React tracking board")
    .WithOtlpExporter(OtlpProtocol.HttpProtobuf)
    .PublishAsStaticWebsite("/api", shipmentsApi);

builder.AddJavaScriptApp("vue", "AspireJavaScript.Vue")
    .WithRunScript("start")
    .WithNpm(installCommand: "ci")
    .WithReference(shipmentsApi)
    .WaitFor(shipmentsApi)
    .WithHttpEndpoint(env: "PORT")
    .WithExternalHttpEndpoints()
    .WithUrlForEndpoint("http", url => url.DisplayText = "Vue tracking board")
    .WithOtlpExporter(OtlpProtocol.HttpProtobuf)
    .PublishAsStaticWebsite("/api", shipmentsApi);

var reactVite = builder.AddViteApp("reactvite", "AspireJavaScript.Vite")
    .WithNpm(installCommand: "ci")
    .WithReference(shipmentsApi)
    .WaitFor(shipmentsApi)
    .WithEnvironment("BROWSER", "none")
    .WithUrlForEndpoint("http", url => url.DisplayText = "React + Vite tracking board")
    .WithOtlpExporter(OtlpProtocol.HttpProtobuf)
    // Adds a reactvite-browser-logs child resource that streams the tracked browser's console to the dashboard
    .WithBrowserLogs();

// Bundle the output of the Vite app into the wwwroot of the shipments API
shipmentsApi.PublishWithContainerFiles(reactVite, "./wwwroot");

builder.Build().Run();
