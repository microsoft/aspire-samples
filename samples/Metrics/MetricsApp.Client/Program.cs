using MetricsApp.Client;
using MetricsApp.Client.Auth;
using MetricsApp.Client.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.Extensions.Http.Resilience;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddHttpClient("", c => c.BaseAddress = new Uri(builder.HostEnvironment.BaseAddress))
    .AddHttpMessageHandler(sp => new IdentityHttpHandler(sp.GetRequiredService<IdentityAuthenticationStateProvider>()))
    // Creating a cart and placing an order aren't idempotent, so retrying one whose response was lost could open a second
    // cart or report a placed order as missing. GETs and the PUT that sets a quantity are safe to retry.
    .AddStandardResilienceHandler(options => options.Retry.DisableFor(HttpMethod.Post));
builder.Services.AddAuthorizationCore();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddSingleton<IdentityAuthenticationStateProvider>();
builder.Services.AddSingleton<AuthenticationStateProvider>(s => s.GetRequiredService<IdentityAuthenticationStateProvider>());
builder.Services.AddScoped<CheckoutClient>();
builder.Services.AddScoped<ShopSession>();

await builder.Build().RunAsync();
