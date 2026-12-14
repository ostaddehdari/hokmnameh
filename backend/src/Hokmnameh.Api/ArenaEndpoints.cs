using System.Text.Json;
using System.Text.Json.Serialization;
using Hokmnameh.Core.Arena;
using Npgsql;

namespace Hokmnameh.Api;

internal static class ArenaEndpoints
{
    private static readonly JsonSerializerOptions ArenaJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
    private static readonly Dictionary<string, ArenaActionKind> Commands = Enum.GetValues<ArenaActionKind>()
        .ToDictionary(kind => JsonNamingPolicy.CamelCase.ConvertName(kind.ToString()), StringComparer.Ordinal);

    internal sealed record JoinInput(string? Ruleset, bool? BalanceOptIn);
    internal sealed record ActionInput(Guid ActionId, int ExpectedRevision, string? Kind, int? Value);
    internal sealed record ComplaintInput(string? Power);

    internal static void MapDevelopmentArena(this RouteGroupBuilder api, WebApplication app)
    {
        if (!app.Environment.IsDevelopment()) return;
        var routes = api.MapGroup("/api/v1/arena").RequireRateLimiting("arena-command");

        routes.MapGet("/queue", (HttpContext http, AuthService auth, ArenaOnline arena, CancellationToken ct) =>
            AsPlayer(http, auth, ct, account => Json(arena.Status(account))));
        routes.MapPost("/queue", (JoinInput input, HttpContext http, AuthService auth, ArenaOnline arena, CancellationToken ct) =>
            AsPlayer(http, auth, ct, account => input.Ruleset != ArenaRound.RulesetId
                ? Results.BadRequest(new { code = "arena_ruleset_required" })
                : Json(arena.Join(account, input.BalanceOptIn == true))));
        routes.MapDelete("/queue", (HttpContext http, AuthService auth, ArenaOnline arena, CancellationToken ct) =>
            AsPlayer(http, auth, ct, account => Json(arena.Leave(account))));

        routes.MapGet("/rounds/{roundId:guid}", (Guid roundId, HttpContext http, AuthService auth,
            ArenaOnline arena, CancellationToken ct) => AsPlayer(http, auth, ct, account =>
                arena.Snapshot(account, roundId) is { } seat ? Json(seat) : Results.NotFound()));
        routes.MapPost("/rounds/{roundId:guid}/actions", (Guid roundId, ActionInput input, HttpContext http,
            AuthService auth, ArenaOnline arena, CancellationToken ct) => AsPlayer(http, auth, ct, account =>
        {
            if (input.ActionId == Guid.Empty || input.ExpectedRevision < 1 || input.Value is not int value ||
                input.Kind is null || !Commands.TryGetValue(input.Kind, out var kind)) return Results.BadRequest();
            var result = arena.Submit(account, roundId, input.ActionId, input.ExpectedRevision, kind, value);
            if (result is not { } receipt) return Results.NotFound();
            return Json(receipt, receipt.Status switch
            {
                ArenaActionStatus.Accepted or ArenaActionStatus.Replayed => StatusCodes.Status200OK,
                ArenaActionStatus.Invalid => StatusCodes.Status400BadRequest,
                _ => StatusCodes.Status409Conflict
            });
        }));
        routes.MapPost("/rounds/{roundId:guid}/complaints", (Guid roundId, ComplaintInput input,
            HttpContext http, AuthService auth, ArenaOnline arena, CancellationToken ct) =>
            AsPlayer(http, auth, ct, account =>
            {
                if (input.Power is null || !Commands.TryGetValue(input.Power, out var power)) return Results.BadRequest();
                return arena.Complain(account, roundId, power) switch
                {
                    ArenaComplaintStatus.Recorded or ArenaComplaintStatus.Replayed => Results.NoContent(),
                    ArenaComplaintStatus.Invalid => Results.BadRequest(),
                    ArenaComplaintStatus.Missing => Results.NotFound(),
                    _ => Results.Conflict(new { code = "arena_feedback_unavailable" })
                };
            }));
    }

    internal static IResult Json<T>(T value, int status = StatusCodes.Status200OK) =>
        Results.Json(value, ArenaJson, statusCode: status);

    private static async Task<IResult> AsPlayer(HttpContext http, AuthService auth, CancellationToken ct,
        Func<Guid, IResult> action)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        try
        {
            var identity = await auth.ValidateAsync(http.Request, ct);
            return identity is null ? Results.Unauthorized() : action(identity.AccountId);
        }
        catch (NpgsqlException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }
}
