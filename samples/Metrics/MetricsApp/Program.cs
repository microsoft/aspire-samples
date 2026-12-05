#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:package Microsoft.AspNetCore.Components.WebAssembly.Server@10.0.15
#:package Microsoft.AspNetCore.Identity.EntityFrameworkCore@10.0.15
#:package Microsoft.AspNetCore.OpenApi@10.0.15
#:package Microsoft.EntityFrameworkCore.InMemory@10.0.15
#:package Scalar.AspNetCore@3.0.2
#:project ../MetricsApp.Client/MetricsApp.Client.csproj
#:project ../ServiceDefaults/ServiceDefaults.csproj
#:include Auth.cs
#:include Log.cs
#:include OpenApiConfiguration.cs
#:include Checkout/CartStore.cs
#:include Checkout/Catalog.cs
#:include Checkout/CheckoutApi.cs
#:include Checkout/CheckoutService.cs
#:include Checkout/CheckoutTelemetry.cs
#:include Checkout/Models.cs
#:include Checkout/OrderFeed.cs
#:include Checkout/PaymentGateway.cs
#:include Simulation/CheckoutTrafficSimulator.cs
#:property AssemblyName=MetricsApp
#:property TargetFramework=net10.0
#:property PublishAot=false

using System.Text.Json.Serialization;
using MetricsApp;
using MetricsApp.Checkout;
using MetricsApp.Simulation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

builder.Services.AddAuthentication().AddBearerToken(IdentityConstants.BearerScheme);
builder.Services.AddAuthorizationBuilder();

builder.Services.AddDbContext<AppDbContext>(options => options.UseInMemoryDatabase("AppDb"));

builder.Services.AddIdentityCore<MyUser>()
                .AddEntityFrameworkStores<AppDbContext>()
                .AddApiEndpoints();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<CheckoutTelemetry>();
builder.Services.AddSingleton<CartStore>();
builder.Services.AddSingleton<PaymentGateway>();
builder.Services.AddSingleton<OrderFeed>();
builder.Services.AddSingleton<CheckoutService>();

builder.Services.AddProblemDetails();

// The web defaults accept numbers as strings, which documents every number as "number | string" in OpenAPI
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict);
builder.Services.AddCheckoutOpenApi();

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddCheckoutSimulation();
}

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference(options => options.WithTitle(OpenApiConfiguration.Title));
    app.UseWebAssemblyDebugging();
}
else
{
    app.UseExceptionHandler();
}

app.UseStatusCodePages();
app.UseBlazorFrameworkFiles();
app.UseStaticFiles();

app.MapDefaultEndpoints();

var api = app.MapGroup("/api");
api.MapIdentityApi<MyUser>().WithTags("Account");
api.MapCheckoutApi();
api.MapGet("/startup", (IConfiguration configuration, IHostEnvironment environment) => new
    {
        GrafanaUrl = configuration["GRAFANA_URL"],
        // The demo customer only exists in Development (see below), so only then does the sign-in page offer it
        DemoUser = environment.IsDevelopment() ? new { Email = Auth.TestUserEmail, Password = Auth.TestUserPassword } : null
    })
    .ExcludeFromDescription();

app.MapFallbackToFile("index.html");

// SAMPLE ONLY -- DO NOT KEEP IN PRODUCTION.
// Seeds a known test user (test@contoso.com / Password1!) so the demo is usable
// without a sign-up flow, and maps the endpoints behind the AppHost's simulation
// commands. Gating on Development ensures neither follows the sample into other
// environments if the in-memory DB is swapped for a persistent one.
if (app.Environment.IsDevelopment())
{
    app.MapCheckoutSimulation();
    await Auth.InitializeTestUserAsync(app.Services);
}

app.Run();
