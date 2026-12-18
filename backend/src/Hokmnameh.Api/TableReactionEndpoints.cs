using System.Security.Cryptography;
using Hokmnameh.Core;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Hokmnameh.Api;

internal static class TableReactionEndpoints
{
    internal sealed record ChoiceRequest(string? PresetId);
    internal sealed record MuteRequest(bool? Muted);
    internal sealed record ReportRequest(string? Reason);

    // Explicit, version-specific deployment approval. The default does not
    // register any private route. One release policy is captured at startup.
    internal static bool MapTableReactionResults(this RouteGroupBuilder api, IConfiguration configuration)
    {
        var section = configuration.GetSection("Hokm:TableReactions");
        if (!bool.TryParse(section["Enabled"], out var enabled) || !enabled ||
            !int.TryParse(section["ChooseSeconds"], out var chooseSeconds) ||
            !int.TryParse(section["ReadSeconds"], out var readSeconds))
            return false;
        var policy = new TableReactionReleasePolicy(section["ApprovedRevision"] ?? "",
            enabled, chooseSeconds, readSeconds);
        var connectionString = configuration.GetConnectionString("Postgres");
        var auditKey = configuration["Hokm:AuditKeyBase64"];
        if (!policy.Valid || string.IsNullOrWhiteSpace(connectionString) || string.IsNullOrWhiteSpace(auditKey))
            return false;

        var delivery = new TableReactionDelivery(connectionString, policy);
        var matchStore = new PostgresMatchStore(connectionString, auditKey, "free");
        var reactions = api.MapGroup("/api/v1/rooms/{matchId:guid}/result-reactions")
            .RequireRateLimiting("authenticated-command");

        reactions.MapGet("", (Guid matchId, HttpContext context, AuthService auth, CancellationToken ct) =>
            WithActor(context, auth, ct, account =>
            {
                var existing = delivery.Read(matchId, account);
                if (existing != null) return Results.Ok(existing);
                if (!delivery.IsRecentCandidate(matchId, account)) return Results.NotFound();
                try
                {
                    if (delivery.OpenFreeResult(matchId, matchStore) is not
                        (TableReactionResult.Accepted or TableReactionResult.Replay))
                        return Results.NotFound();
                }
                catch (Exception e) when (e is GameRuleException or CryptographicException or OverflowException)
                {
                    // Fail closed on replay disagreement, with no proof data.
                    return Results.NotFound();
                }
                return delivery.Read(matchId, account) is { } opened ? Results.Ok(opened) : Results.NotFound();
            }));

        reactions.MapPost("/choice", (Guid matchId, ChoiceRequest body,
            HttpContext context, AuthService auth, CancellationToken ct) =>
            WithActor(context, auth, ct, account => ToHttp(delivery.Choose(matchId, account, body.PresetId))));

        reactions.MapPut("/mutes/{seat:int}", (Guid matchId, int seat, MuteRequest body,
            HttpContext context, AuthService auth, CancellationToken ct) =>
            WithActor(context, auth, ct, account => body.Muted is bool muted
                ? ToHttp(delivery.SetMute(matchId, account, seat, muted)) : Results.BadRequest()));

        reactions.MapPost("/reports/{seat:int}", (Guid matchId, int seat, ReportRequest body,
            HttpContext context, AuthService auth, CancellationToken ct) =>
            WithActor(context, auth, ct, account =>
                ToHttp(delivery.Report(matchId, account, seat, body.Reason ?? ""))));
        return true;
    }

    private static async Task<IResult> WithActor(HttpContext context, AuthService auth, CancellationToken ct,
        Func<Guid, IResult> handle)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        try
        {
            var identity = await auth.ValidateAsync(context.Request, ct);
            return identity == null ? Results.Unauthorized() : handle(identity.AccountId);
        }
        catch (NpgsqlException)
        {
            // External responses do not include provider details or identifiers.
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static IResult ToHttp(TableReactionResult result) => result switch
    {
        TableReactionResult.Accepted or TableReactionResult.Replay => Results.NoContent(),
        TableReactionResult.Invalid => Results.BadRequest(),
        TableReactionResult.Closed or TableReactionResult.Conflict => Results.Conflict(),
        _ => Results.NotFound()
    };
}

