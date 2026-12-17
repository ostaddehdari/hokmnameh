using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Hokmnameh.Core;

namespace Hokmnameh.Api;

internal static class ReleaseCompatibility
{
    private const string ClientHeader = "X-Hokm-Client-Protocol";
    private const string RulesHeader = "X-Hokm-Ruleset";

    internal static void UseHokmReleaseCompatibility(this WebApplication app)
    {
        var section = app.Configuration.GetSection("Hokm:ReleaseCompatibility");
        bool require = section.GetValue<bool>("RequireDeclaredProtocol");
        bool drain = section.GetValue<bool>("DrainNewRooms");
        if (!require && !drain) return;

        int[] offered = section.GetSection("AcceptedProtocols").Get<int[]>() ?? [];
        if (require && (offered.Length is < 1 or > 8 || offered.Any(x => x is < 1 or > 999)))
            throw new InvalidOperationException("Explicit supported client protocols are required.");
        var supported = new HashSet<int>(offered);
        app.Use(async (context, next) =>
        {
            var template = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText?.Trim('/');
            if (template is null || !(template.StartsWith("hokmnameh/api/v1/rooms", StringComparison.Ordinal) ||
                template.StartsWith("hokmnameh/api/v2/rooms", StringComparison.Ordinal) ||
                template.StartsWith("hokmnameh/ws/rooms", StringComparison.Ordinal)))
            {
                await next(context);
                return;
            }

            if (drain && HttpMethods.IsPost(context.Request.Method) &&
                template is "hokmnameh/api/v1/rooms" or "hokmnameh/api/v2/rooms")
            {
                await Reject(context, StatusCodes.Status503ServiceUnavailable, "new_rooms_paused");
                return;
            }

            if (require &&
                (!Single(context, ClientHeader, out var value) ||
                 !int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int protocol) ||
                 !supported.Contains(protocol) ||
                 !Single(context, RulesHeader, out var rules) || rules != ClassicRules.ImmutableId))
            {
                await Reject(context, StatusCodes.Status426UpgradeRequired, "update_required");
                return;
            }
            await next(context);
        });
    }

    private static bool Single(HttpContext context, string name, out string value)
    {
        value = "";
        if (!context.Request.Headers.TryGetValue(name, out var values) || values.Count != 1 ||
            values[0] is not { Length: > 0 and <= 64 } one) return false;
        value = one;
        return true;
    }

    private static Task Reject(HttpContext context, int status, string code)
    {
        context.Response.StatusCode = status;
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsJsonAsync(new { code }, context.RequestAborted);
    }
}
