#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Worker
#:package Aspire.Microsoft.EntityFrameworkCore.SqlServer@17.0.0
#:project ../VolumeMount.Data/VolumeMount.Data.csproj
#:project ../VolumeMount.ServiceDefaults/VolumeMount.ServiceDefaults.csproj
#:include InspectionDbInitializer.cs
#:property AssemblyName=VolumeMount.MigrationService
#:property TargetFramework=net10.0
#:property PublishAot=false

using VolumeMount.Data;
using VolumeMount.MigrationService;

var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();

builder.Services.AddHostedService<InspectionDbInitializer>();

builder.AddSqlServerDbContext<InspectionDbContext>("sqldb");

var host = builder.Build();

host.Run();
