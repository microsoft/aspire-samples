#!/usr/bin/env dotnet
#:package Aspire.Hosting.AppHost@17.0.0
#:package Aspire.Hosting.Azure.Storage@17.0.0
#:package Aspire.Hosting.Azure.Sql@17.0.0
#:package Aspire.Hosting.JavaScript@17.0.0
#:package Aspire.Hosting.Azure.AppContainers@17.0.0
#:package Aspire.Hosting.Dotnet@17.0.0
#:property PublishAot=false
#:property TargetFramework=net10.0
#:property AssemblyName=Lumina.AppHost

#pragma warning disable ASPIREAZURE002

using Aspire.Hosting.Azure;
using Azure.Provisioning.AppContainers;
using Azure.Provisioning.Expressions;

var builder = DistributedApplication.CreateBuilder(args);

builder.AddAzureContainerAppEnvironment("env");

// Storage: Use Azurite emulator in run mode, real Azure in publish mode
var storage = builder.AddAzureStorage("storage")
                .RunAsEmulator();

var blobs = storage.AddBlobContainer("images");
var queues = storage.AddQueues("queues");

// Azure SQL Database
var sql = builder.AddAzureSqlServer("sql")
    .RunAsContainer(c => c.WithLifetime(ContainerLifetime.Persistent))
    .AddDatabase("imagedb");

// API: Upload product photos, queue thumbnail jobs, serve metadata
var api = builder.AddDotnetProject("api", "./api/Program.cs", options => options.LaunchProfileName = "https")
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints()
    .WaitFor(sql)
    .WithReference(blobs)
    .WithReference(queues)
    .WithReference(sql)
    .WithUrls(context =>
    {
        foreach (var u in context.Urls)
        {
            u.DisplayLocation = UrlDisplayLocation.DetailsOnly;
        }

        // Scalar and the OpenAPI document are mapped in Development only
        var endpoint = context.GetEndpoint("https");
        context.Urls.Add(new() { Url = "/scalar", DisplayText = "API reference (Scalar)", Endpoint = endpoint });
        context.Urls.Add(new() { Url = "/openapi/v1.json", DisplayText = "OpenAPI JSON", Endpoint = endpoint });
    })
    .WithHttpCommand("/api/operations/sample-photos", "Upload sample photos", commandName: "upload-sample-photos", commandOptions: new()
    {
        Description = "Uploads eight studio product photos through the full pipeline: Blob Storage, SQL, the thumbnails queue and the worker.",
        IconName = "ImageAdd",
        IsHighlighted = true,
        PrepareRequest = SendOperationHeader,
        ResultMode = HttpCommandResultMode.Json
    })
    .WithHttpCommand("/api/operations/reprocess-thumbnails", "Reprocess all thumbnails", commandName: "reprocess-thumbnails", commandOptions: new()
    {
        Description = "Re-queues a thumbnail request for every photo. Existing thumbnails stay visible until they're replaced, and failed thumbnails are retried.",
        ConfirmationMessage = "Regenerate thumbnails for every photo in the catalog?",
        IconName = "ArrowSync",
        PrepareRequest = SendOperationHeader,
        ResultMode = HttpCommandResultMode.Json
    })
    .PublishAsAzureContainerApp((infra, app) =>
    {
        // Scale to zero when idle
        app.Template.Scale.MinReplicas = 0;
    });

// Worker: Container Apps Job for queue-triggered thumbnail generation
// Event-driven: starts when messages arrive, exits within ~5 seconds when queue is empty
var worker = builder.AddDotnetProject("worker", "./worker/Program.cs")
    .WithReference(blobs)
    .WithReference(queues)
    .WithReference(sql)
    .WaitFor(sql)
    .WaitFor(queues);

if (builder.ExecutionContext.IsRunMode)
{
    // In run mode, keep worker running continuously for fast local development
    worker = worker.WithEnvironment("WORKER_RUN_CONTINUOUSLY", "true");
}
else
{
    // In publish mode, use event-driven scaling based on queue depth
    worker.PublishAsAzureContainerAppJob((infra, job) =>
    {
        var accountNameParameter = queues.Resource.Parent.NameOutputReference.AsProvisioningParameter(infra);

        // Resolve the identity annotation added to the worker app
        if (!worker.Resource.TryGetLastAnnotation<AppIdentityAnnotation>(out var identityAnnotation))
        {
            throw new InvalidOperationException("Identity annotation not found.");
        }

        job.Configuration.TriggerType = ContainerAppJobTriggerType.Event;
        job.Configuration.EventTriggerConfig.Scale.PollingIntervalInSeconds = 1;
        job.Configuration.EventTriggerConfig.Scale.Rules.Add(new ContainerAppJobScaleRule
        {
            Name = "queue-rule",
            JobScaleRuleType = "azure-queue",
            Metadata = new ObjectExpression(
                new PropertyExpression("accountName", new IdentifierExpression(accountNameParameter.BicepIdentifier)),
                new PropertyExpression("queueName", new StringLiteralExpression("thumbnails")),
                new PropertyExpression("queueLength", new IntLiteralExpression(1))
            ),
            Identity = identityAnnotation.IdentityResource.Id.AsProvisioningParameter(infra)
        });
    });
}

// Frontend: Vite+React for upload and gallery UI
var frontend = builder.AddViteApp("frontend", "./frontend")
    .WithEndpoint("http", e => e.Port = 9080)
    .WithReference(api)
    .WithUrl("", "Catalog photo studio");

// Publish: Embed frontend build output in API container
api.PublishWithContainerFiles(frontend, "wwwroot");

builder.Build().Run();

// The API only runs /api/operations requests that carry this header, which a cross-site form post can't send.
static Task SendOperationHeader(HttpCommandRequestContext context)
{
    context.Request.Headers.Add("X-Lumina-Operation", "dashboard");
    return Task.CompletedTask;
}
