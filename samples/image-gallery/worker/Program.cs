#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:property AssemblyName=worker
#:property PublishAot=false
#:property ServerGarbageCollection=false
#:package Microsoft.EntityFrameworkCore.SqlServer@10.0.15
#:package Aspire.Microsoft.EntityFrameworkCore.SqlServer@17.0.0
#:package Aspire.Azure.Storage.Blobs@17.0.0
#:package Aspire.Azure.Storage.Queues@17.0.0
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
#:include Models/*.cs
#:include Services/*.cs
#:include Telemetry/*.cs
#:include Log.cs
#:include ../shared/Extensions.cs

using OpenTelemetry.Trace;
using Worker.Data;
using Worker.Services;
using Worker.Telemetry;

var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.SetSampler(new SkipIdlePollingSampler()));

// Add Azure SQL with EF Core
builder.AddSqlServerDbContext<ImageDbContext>("imagedb");

// Add Azure Storage services
builder.AddAzureBlobContainerClient("images");
builder.AddAzureQueueServiceClient("queues");

builder.Services.AddSingleton<ThumbnailTelemetry>();
builder.Services.AddHostedService<ThumbnailWorker>();

var host = builder.Build();
host.Run();
