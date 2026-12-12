using Microsoft.AspNetCore.RateLimiting;
using Npgsql;

namespace Hokmnameh.Api;

internal static class SponsoredSkinEndpoints
{
    internal static void MapSponsoredSkinPresentation(this RouteGroupBuilder api, IConfiguration configuration)
    {
        var section = configuration.GetSection("Hokm:SponsoredSkins");
        string? database = configuration.GetConnectionString("Postgres");
        if (!bool.TryParse(section["Enabled"], out bool enabled) || !enabled ||
            section["ApprovedRevision"] != SponsoredSkinView.ContractRevision || string.IsNullOrWhiteSpace(database))
            return;

        var store = new SponsoredSkinStore(database);
        api.MapGet("/api/v1/rooms/{matchId:guid}/sponsor-skins", async (Guid matchId, HttpContext context,
            AuthService auth, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            try
            {
                var identity = await auth.ValidateAsync(context.Request, ct);
                if (identity == null) return Results.Unauthorized();
                var view = await store.ReadForParticipantAsync(matchId, identity.AccountId, ct);
                return view == null ? Results.NotFound() : Results.Ok(view);
            }
            catch (NpgsqlException)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        }).RequireRateLimiting("authenticated-command");
    }
}
