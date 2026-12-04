using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.JsonWebTokens;
using AspireShop.Frontend.Components;
using AspireShop.Frontend.Services;
using AspireShop.GrpcBasket;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

builder.Services.AddHttpForwarderWithServiceDiscovery();

builder.Services.AddSingleton<FrontendTelemetry>();
builder.Services.AddTransient<ShopperTrafficSimulator>();

builder.Services.AddHttpServiceReference<CatalogServiceClient>("https+http://catalogservice", healthRelativePath: "health");

var isHttps = builder.Configuration["DOTNET_LAUNCH_PROFILE"] == "https";

builder.Services.AddSingleton<BasketServiceClient>()
    .AddGrpcServiceReference<Basket.BasketClient>($"{(isHttps ? "https" : "http")}://basketservice", failureStatus: HealthStatus.Degraded);

builder.Services.AddRazorComponents();

// Shoppers sign in with Keycloak (OpenID Connect) and stay signed in with a cookie. The client secret comes from the
// AppHost through the Authentication:Schemes:OpenIdConnect configuration section.
builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
    })
    .AddCookie()
    .AddKeycloakOpenIdConnect("keycloak", realm: "aspireshop", options =>
    {
        options.ClientId = "storefront";
        options.ResponseType = "code";
        options.MapInboundClaims = false;
        // Keeps the ID token so signing out can pass it to Keycloak as id_token_hint and end the Keycloak session too
        options.SaveTokens = true;
        options.TokenValidationParameters.NameClaimType = JwtRegisteredClaimNames.Name;
        // Aspire serves the local Keycloak container over HTTPS when it can, otherwise over plain HTTP
        options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
    });

builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error");
}

// Prices are in USD, so format them consistently regardless of the host's culture
app.UseRequestLocalization("en-US");

app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.UseAntiforgery();

app.UseStaticFiles();

app.MapRazorComponents<App>();

app.MapAccountEndpoints();

app.MapForwarder("/catalog/images/{id}", "https+http://catalogservice", "/api/v1/catalog/items/{id}/image");

if (app.Environment.IsDevelopment())
{
    // Backs the AppHost's "Simulate shopper traffic" command
    app.MapPost("/dev/simulate-traffic", async (ShopperTrafficSimulator simulator, CancellationToken cancellationToken) =>
        TypedResults.Ok(await simulator.RunAsync(shoppers: 20, cancellationToken)));
}

app.MapDefaultEndpoints();

app.Run();
