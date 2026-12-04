#!/usr/bin/env dotnet
#:package Aspire.RabbitMQ.Client@17.0.0
#:package Microsoft.Extensions.Hosting@10.0.8
#:package Microsoft.Extensions.Http.Resilience@10.6.0
#:package Microsoft.Extensions.ServiceDiscovery@10.6.0
#:package OpenTelemetry.Exporter.OpenTelemetryProtocol@1.18.0
#:package OpenTelemetry.Extensions.Hosting@1.18.0
#:package OpenTelemetry.Instrumentation.AspNetCore@1.18.0
#:package OpenTelemetry.Instrumentation.Http@1.18.0
#:package OpenTelemetry.Instrumentation.Runtime@1.18.0
#:property TargetFramework=net10.0
#:property PublishAot=false
#:property RootNamespace=WorkerCSharp
#:property AssemblyName=worker-csharp
#:include Extensions.cs
#:include Log.cs
#:include Messaging.cs
#:include ReportGenerator.cs
#:include ReportWorker.cs
#:include WorkerTelemetry.cs

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WorkerCSharp;

var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();

// ReportWorker creates its own messaging spans, named and tagged the same way as the Python and
// Node.js workers'. The client's built-in instrumentation is off because its delivery spans start a
// new trace for every message (linked to, rather than parented by, the publisher).
builder.AddRabbitMQClient("messaging", settings => settings.DisableTracing = true);

builder.Services.AddSingleton<WorkerTelemetry>();
builder.Services.AddHostedService<ReportWorker>();

builder.Build().Run();
