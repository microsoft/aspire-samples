#!/usr/bin/env dotnet
#:package Aspire.Hosting.AppHost@17.0.0
#:package Aspire.Hosting.Dotnet@17.0.0
#:package Aspire.Hosting.EntityFrameworkCore@17.0.0-preview.1.26567.5
#:package Aspire.Hosting.Keycloak@17.0.0-preview.1.26567.5
#:package Aspire.Hosting.PostgreSQL@17.0.0
#:package Aspire.Hosting.Redis@17.0.0
#:property AssemblyName=AspireShop.AppHost
#:property UserSecretsId=1d56e163-c575-42ac-a0a7-c6484d1729d9
#:property TargetFramework=net11.0
#:property PublishAot=false

var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres")
    .WithPgAdmin()
    .WithLifetime(ContainerLifetime.Persistent);

if (builder.ExecutionContext.IsRunMode)
{
    // Data volumes don't work on ACA for Postgres so only add when running
    postgres.WithDataVolume();
}

var catalogDb = postgres.AddDatabase("catalogdb");

var basketCache = builder.AddRedis("basketcache")
    .WithDataVolume()
    .WithRedisCommander();

var catalogService = builder.AddDotnetProject("catalogservice", "./AspireShop.CatalogService/AspireShop.CatalogService.csproj")
    .WithReference(catalogDb)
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
    });

// Applies the catalog's EF Core migrations (and the seeding configured in the catalog service) with `dotnet ef`, using
// catalogservice as the startup project. Also adds database commands (update, reset, add migration, ...) to catalog-migrations.
var catalogMigrations = catalogService.AddEFMigrations("catalog-migrations")
    .WithMigrationsProject("./AspireShop.CatalogDb/AspireShop.CatalogDb.csproj")
    .WithReference(catalogDb)
    .WaitFor(catalogDb)
    .RunDatabaseUpdateOnStart()
    .PublishAsMigrationBundle(publishContainer: true, baseImage: "mcr.microsoft.com/dotnet/aspnet:11.0");

catalogService.WaitForCompletion(catalogMigrations);

var basketService = builder.AddDotnetProject("basketservice", "./AspireShop.BasketService/AspireShop.BasketService.csproj")
    .WithReference(basketCache)
    .WaitFor(basketCache);

// The storefront's OIDC client secret is generated on first run and saved to the AppHost's user secrets
var storefrontClientSecret = builder.AddParameter("storefront-client-secret", new GenerateParameterDefault { MinLength = 32, Special = false }, secret: true, persist: true);

var keycloak = builder.AddKeycloak("keycloak")
    .WithRealmImport("./realms")
    .WithEnvironment("STOREFRONT_CLIENT_SECRET", storefrontClientSecret);

if (builder.ExecutionContext.IsRunMode)
{
    keycloak
        .WithEnvironment("KC_HOSTNAME", "localhost")
        // Avoids HTTP 431 (request header fields too large) errors from Keycloak, see https://github.com/keycloak/keycloak/issues/13933
        .WithEnvironment("QUARKUS_HTTP_HTTP2", "false");
}

var frontend = builder.AddDotnetProject("frontend", "./AspireShop.Frontend/AspireShop.Frontend.csproj")
    .WithExternalHttpEndpoints()
    .WithUrlForEndpoint("https", url => url.DisplayText = "Online Store (HTTPS)")
    .WithUrlForEndpoint("http", url => url.DisplayText = "Online Store (HTTP)")
    .WithHttpHealthCheck("/health")
    .WithReference(basketService)
    .WithReference(catalogService)
    .WaitFor(catalogService)
    .WithReference(keycloak)
    .WaitFor(keycloak)
    .WithEnvironment("Authentication__Schemes__OpenIdConnect__ClientSecret", storefrontClientSecret)
    .WithHttpCommand("/dev/simulate-traffic", "Simulate shopper traffic", commandName: "simulate-traffic", commandOptions: new()
    {
        Description = "Runs 20 simulated shoppers that browse the catalog, fill baskets, and check out, so traces, metrics, and structured logs populate.",
        IconName = "PeopleTeam",
        IsHighlighted = true,
        ResultMode = HttpCommandResultMode.Json
    });

// The realm import (realms/aspireshop-realm.json) only allows sign-in redirects back to the storefront's own URLs
keycloak.WithEnvironment(context =>
{
    var storefront = frontend.GetEndpoint("https") is { Exists: true } https ? https : frontend.GetEndpoint("http");

    // The browser follows these URLs, so in run mode use the host URLs (localhost and the dashboard's *.dev.localhost link)
    // rather than container-network references
    context.EnvironmentVariables["STOREFRONT_URL"] = context.ExecutionContext.IsPublishMode ? storefront : storefront.Url;
    context.EnvironmentVariables["STOREFRONT_BROWSER_URL"] = context.ExecutionContext.IsPublishMode ? storefront : storefront.PrimaryBrowserOrigin;
});

builder.Build().Run();
