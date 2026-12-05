using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc;

namespace AspireShop.Frontend;

internal static class AccountEndpoints
{
    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var account = endpoints.MapGroup("/account");

        // Redirects to the Keycloak sign-in page, then back to the page the shopper came from
        account.MapGet("/login", (string? returnUrl) =>
            TypedResults.Challenge(new AuthenticationProperties { RedirectUri = LocalUrlOrRoot(returnUrl) }));

        // A form post, so the antiforgery token is validated before signing out of the storefront and Keycloak
        account.MapPost("/logout", ([FromForm] string? returnUrl) =>
            TypedResults.SignOut(new AuthenticationProperties { RedirectUri = LocalUrlOrRoot(returnUrl) },
                [CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme]));

        return endpoints;
    }

    // Only redirect within the storefront, to prevent open redirects
    private static string LocalUrlOrRoot(string? url) =>
        url is ['/', not '/' and not '\\', ..] or "/" ? url : "/";
}
