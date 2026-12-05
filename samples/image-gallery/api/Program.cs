#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:property AssemblyName=api
#:property PublishAot=false
#:package Microsoft.EntityFrameworkCore@10.0.15
#:package Microsoft.EntityFrameworkCore.Design@10.0.15
#:package Microsoft.EntityFrameworkCore.SqlServer@10.0.15
#:package Aspire.Microsoft.EntityFrameworkCore.SqlServer@17.0.0
#:package Aspire.Azure.Storage.Blobs@17.0.0
#:package Aspire.Azure.Storage.Queues@17.0.0
#:package Scalar.AspNetCore@2.14.11
#:package Microsoft.AspNetCore.OpenApi@10.0.10
#:package Microsoft.OpenApi@2.11.0
#:package SkiaSharp@3.119.1
#:package SkiaSharp.NativeAssets.Linux.NoDependencies@3.119.1
#:package Microsoft.Extensions.Http.Resilience@10.6.0
#:package Microsoft.Extensions.ServiceDiscovery@10.6.0
#:package OpenTelemetry.Exporter.OpenTelemetryProtocol@1.18.0
#:package OpenTelemetry.Extensions.Hosting@1.18.0
#:package OpenTelemetry.Instrumentation.AspNetCore@1.18.0
#:package OpenTelemetry.Instrumentation.Http@1.18.0
#:package OpenTelemetry.Instrumentation.Runtime@1.18.0
#:include Data/*.cs
#:include Extensions/*.cs
#:include Models/*.cs
#:include Services/*.cs
#:include Log.cs
#:include ../shared/Extensions.cs

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Api.Data;
using Api.Extensions;
using Api.Models;
using Api.Services;
using Microsoft.OpenApi;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

// Add Azure SQL with EF Core
builder.AddSqlServerDbContext<ImageDbContext>("imagedb");

// Add Azure Storage services
builder.AddAzureBlobContainerClient("images");
builder.AddAzureQueueServiceClient("queues");

builder.Services.AddSingleton<GalleryTelemetry>();
builder.Services.AddScoped<PhotoIngestService>();
builder.Services.AddProblemDetails();

// The web defaults accept numbers as strings, which documents every integer as "integer | string" in OpenAPI
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
});
builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info = new OpenApiInfo
        {
            Title = "Lumina Catalog Photos API",
            Version = "v1",
            Description = """
                Upload product photos for an e-commerce catalog. Originals are stored in Azure Blob Storage, metadata in Azure SQL,
                and a queue-triggered worker generates catalog thumbnails scaled to fit within 300×300. Uploads are limited to 10 MB and 40 megapixels (JPEG, PNG, GIF or WebP).
                Errors are returned as [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem details.
                """
        };
        document.Tags = new HashSet<OpenApiTag>
        {
            new() { Name = "Photos", Description = "Upload, list, download and delete catalog product photos." },
            new() { Name = "Security", Description = "Antiforgery tokens required by state-changing requests." },
            new() { Name = "Operations", Description = "Development-only operations behind the Aspire dashboard commands." }
        };
        return Task.CompletedTask;
    });

    options.AddSchemaTransformer((schema, context, _) =>
    {
        if (context.JsonTypeInfo.Type == typeof(ImageDto))
        {
            schema.Examples =
            [
                new JsonObject
                {
                    ["id"] = 42,
                    ["fileName"] = "field-chronograph-watch.jpg",
                    ["contentType"] = "image/jpeg",
                    ["size"] = 42783,
                    ["thumbnailStatus"] = "ready",
                    ["uploadedAt"] = "2026-11-23T09:41:00Z"
                }
            ];
        }
        return Task.CompletedTask;
    });
});

// Add antiforgery services for XSRF protection
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "RequestVerificationToken";
});

// Register database initializer as hosted service
builder.Services.AddHostedService<DatabaseInitializer>();

// Re-queues thumbnails that an earlier run stored but never queued. Hosted services start in order, so the database is ready.
builder.Services.AddHostedService<PendingThumbnailRecovery>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler();
}

app.UseStatusCodePages();

// Add antiforgery middleware
app.UseAntiforgery();

app.UseFileServer();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference(options => options
        .WithTitle("Lumina Catalog Photos API")
        .WithDefaultHttpClient(ScalarTarget.Shell, ScalarClient.Curl));
    app.MapOperations();
}

app.MapDefaultEndpoints();

app.MapImages();

app.Run();
