using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Hokmnameh.Api;

internal static class SponsorshipOperatorPage
{
    internal static void MapSponsorshipOperatorPage(this RouteGroupBuilder api)
    {
        MapAsset(api, "/sponsorship-ops", "Html", "text/html; charset=utf-8", html: true);
        MapAsset(api, "/sponsorship-ops.css", "Css", "text/css; charset=utf-8");
        MapAsset(api, "/sponsorship-ops.js", "Js", "text/javascript; charset=utf-8");
    }

    private static void MapAsset(RouteGroupBuilder api, string path, string name, string contentType, bool html = false)
    {
        var resources = typeof(SponsorshipOperatorPage).Assembly;
        using var stream = resources.GetManifestResourceStream("Hokmnameh.Api.SponsorshipOps." + name)
            ?? throw new InvalidOperationException("Sponsorship operator page resource is missing.");
        using var reader = new StreamReader(stream);
        string content = reader.ReadToEnd();
        api.MapGet(path, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            if (html)
                context.Response.Headers["Content-Security-Policy"] =
                    "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; " +
                    "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            return Results.Content(content, contentType);
        }).ExcludeFromDescription();
    }
}
