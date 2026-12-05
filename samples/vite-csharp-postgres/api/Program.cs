#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:package Microsoft.EntityFrameworkCore@10.0.15
#:package Microsoft.EntityFrameworkCore.Design@10.0.15
#:package Npgsql.EntityFrameworkCore.PostgreSQL@10.0.3
#:package Aspire.Npgsql.EntityFrameworkCore.PostgreSQL@17.0.0-preview.1.26567.5
#:package Scalar.AspNetCore@2.14.11
#:package Microsoft.AspNetCore.OpenApi@10.0.10
#:package Microsoft.OpenApi@2.11.0
#:package Microsoft.Extensions.Http.Resilience@10.6.0
#:package Microsoft.Extensions.ServiceDiscovery@10.6.0
#:package OpenTelemetry.Exporter.OpenTelemetryProtocol@1.18.0
#:package OpenTelemetry.Extensions.Hosting@1.18.0
#:package OpenTelemetry.Instrumentation.AspNetCore@1.18.0
#:package OpenTelemetry.Instrumentation.Http@1.18.0
#:package OpenTelemetry.Instrumentation.Runtime@1.18.0
#:include Extensions.cs
#:include Log.cs
#:include Data/*.cs
#:include Extensions/*.cs
#:include Models/*.cs
#:include Services/*.cs
#:property AssemblyName=Api
#:property TargetFramework=net10.0
#:property PublishAot=false

using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Api.Data;
using Api.Extensions;
using Api.Models;
using Api.Services;
using Microsoft.OpenApi;
using OpenTelemetry.Trace;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.SetSampler(new SkipHealthProbeQueriesSampler()));

// Aspire PostgreSQL + EF Core: connection string injection, health check, retries, and Npgsql traces and metrics
builder.AddNpgsqlDbContext<ServiceDeskDbContext>("servicedesk");

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ServiceDeskTelemetry>();
builder.Services.AddScoped<RequestQueue>();
builder.Services.AddScoped<QueueSimulator>();
builder.Services.AddProblemDetails();

builder.Services.ConfigureHttpJsonOptions(options =>
{
    // Enums travel as names ("Critical", "InProgress"). Numbers such as 999 are rejected with 400 instead of being stored
    // as values the enum doesn't define, and integers aren't documented as "integer | string".
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
    options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
});

builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info = new OpenApiInfo
        {
            Title = "Contoso Service Desk API",
            Version = "v1",
            Description = """
                The IT service desk request queue. Employees raise requests for hardware, software, access and network
                problems; agents pick them up, resolve them, and are measured against a priority-based SLA.
                Requests are stored in PostgreSQL with EF Core. Errors are returned as
                [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem details.
                """
        };
        document.Tags = new HashSet<OpenApiTag>
        {
            new() { Name = "Requests", Description = "Raise, assign, resolve and reopen service requests." },
            new() { Name = "Queue", Description = "Headline numbers for the whole queue." },
            new() { Name = "Demo", Description = "Development-only operations behind the Aspire dashboard commands." }
        };
        return Task.CompletedTask;
    });

    options.AddSchemaTransformer((schema, context, _) =>
    {
        var type = context.JsonTypeInfo.Type;

        if (type == typeof(ServiceRequestDto))
        {
            schema.Examples =
            [
                new JsonObject
                {
                    ["id"] = 1002,
                    ["title"] = "Replace failing SSD in build agent BLD-07",
                    ["category"] = "Hardware",
                    ["priority"] = "Critical",
                    ["status"] = "InProgress",
                    ["requestedBy"] = "Raj Mehta",
                    ["assignedTo"] = "Kenji Watanabe",
                    ["createdAt"] = "2026-11-26T08:15:00Z",
                    ["dueAt"] = "2026-11-26T12:15:00Z",
                    ["resolvedAt"] = null,
                    ["isOverdue"] = false,
                    ["version"] = 952
                }
            ];
        }
        else if (type == typeof(CreateServiceRequest))
        {
            schema.Examples =
            [
                new JsonObject
                {
                    ["title"] = "Replace failing SSD in build agent BLD-07",
                    ["requestedBy"] = "Raj Mehta",
                    ["category"] = "Hardware",
                    ["priority"] = "Critical"
                }
            ];
        }
        else if (type == typeof(UpdateServiceRequest))
        {
            schema.Examples = [new JsonObject { ["status"] = "InProgress", ["assignedTo"] = "Kenji Watanabe", ["version"] = 948 }];
        }
        else if (type == typeof(QueueSummary))
        {
            schema.Examples =
            [
                new JsonObject
                {
                    ["open"] = 13,
                    ["unassigned"] = 8,
                    ["inProgress"] = 5,
                    ["critical"] = 2,
                    ["overdue"] = 3,
                    ["resolvedLast24Hours"] = 4
                }
            ];
        }

        return Task.CompletedTask;
    });
});

// Creates the database schema and primes the open-requests metric before the API takes traffic
builder.Services.AddHostedService<DatabaseInitializer>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler();
}

app.UseStatusCodePages();

// Serves the Vite build output that publish mode copies into wwwroot
app.UseFileServer();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference(options => options
        .WithTitle("Contoso Service Desk API")
        .WithDefaultHttpClient(ScalarTarget.Shell, ScalarClient.Curl));
    app.MapDemoEndpoints();
}

app.MapDefaultEndpoints();

app.MapServiceRequests();

app.Run();