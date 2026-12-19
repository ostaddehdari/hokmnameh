using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Hokmnameh.Api;

internal static class SponsoredTournamentEndpoints
{
    internal sealed record CampaignRequest(string? Name, DateTimeOffset StartsAt, DateTimeOffset EndsAt,
        long BudgetMinor, string? Currency);
    internal sealed record TournamentRequest(Guid CampaignId, int CampaignRevision, string? Name, string? Jurisdiction,
        DateTimeOffset OpensAt, DateTimeOffset ClosesAt, DateTimeOffset StartsAt, DateTimeOffset EndsAt,
        int Capacity, int MinimumLevel, int MinimumFairPlayCredit, long AllocatedBudgetMinor,
        string? ProposedPrizePlanSha256);
    internal sealed record ReviewRequest(string? Jurisdiction, string? EvidenceSha256, bool? Approved,
        DateTimeOffset ValidUntil);
    internal sealed record EligibilityRequest(Guid EvidenceId, Guid AccountId, string? Jurisdiction,
        DateTimeOffset ExpiresAt, bool? AgeEligible, bool? RegionEligible);

    internal static bool MapSponsoredTournaments(this RouteGroupBuilder api, IConfiguration configuration)
    {
        var section = configuration.GetSection("Hokm:SponsoredTournaments");
        var connectionString = configuration.GetConnectionString("Postgres");
        if (!bool.TryParse(section["Enabled"], out var enabled) || !enabled ||
            string.IsNullOrWhiteSpace(connectionString) || SponsorTournamentAccess.Read(section) is not { } access)
            return false;

        var store = new SponsoredTournamentStore(connectionString, access);
        var ops = api.MapGroup("/api/v1/operator/sponsorship");
        var read = ops.MapGroup("").RequireRateLimiting("authenticated-command");
        var write = ops.MapGroup("").RequireRateLimiting("admin-write");
        const string campaign = "/campaigns/{id:guid}/{revision:int}";
        const string tournament = "/tournaments/{id:guid}/{revision:int}";

        read.MapGet("/me", (HttpContext http, AuthService auth, CancellationToken ct) =>
            WithStaff(http, auth, store, ct, (_, role) =>
                Task.FromResult<IResult>(Results.Ok(new { role = role.ToString() }))));
        read.MapGet("/campaigns", (HttpContext http, AuthService auth, CancellationToken ct) =>
            WithStaff(http, auth, store, ct, async (_, _) => Results.Ok(await store.ReadCampaignsAsync(ct))));
        read.MapGet("/tournaments", (HttpContext http, AuthService auth, CancellationToken ct) =>
            WithStaff(http, auth, store, ct, async (_, _) => Results.Ok(await store.ReadTournamentsAsync(ct))));

        write.MapPut(campaign, (Guid id, int revision, CampaignRequest body, HttpContext http,
            AuthService auth, CancellationToken ct) => Command(http, auth, ct,
                actor => store.ProposeCampaignAsync(actor, new(new(id, revision), body.Name ?? "",
                    body.StartsAt, body.EndsAt, body.BudgetMinor, body.Currency ?? ""), ct)));
        write.MapPost(campaign + "/approval", (Guid id, int revision, HttpContext http,
            AuthService auth, CancellationToken ct) => Command(http, auth, ct,
                actor => store.ApproveCampaignAsync(actor, new(id, revision), ct)));
        write.MapPut(tournament, (Guid id, int revision, TournamentRequest body, HttpContext http,
            AuthService auth, CancellationToken ct) => Command(http, auth, ct,
                actor => store.ProposeTournamentAsync(actor, new(new(id, revision),
                    new(body.CampaignId, body.CampaignRevision), body.Name ?? "", body.Jurisdiction ?? "",
                    body.OpensAt, body.ClosesAt, body.StartsAt, body.EndsAt, body.Capacity, body.MinimumLevel,
                    body.MinimumFairPlayCredit, body.AllocatedBudgetMinor, body.ProposedPrizePlanSha256), ct)));
        write.MapPost(tournament + "/jurisdiction-review", (Guid id, int revision, ReviewRequest body, HttpContext http,
            AuthService auth, CancellationToken ct) => Command(http, auth, ct, actor =>
                body.Approved is bool approved
                    ? store.ReviewJurisdictionAsync(actor, new(id, revision), new(body.Jurisdiction ?? "",
                        body.EvidenceSha256 ?? "", approved, body.ValidUntil), ct)
                    : Task.FromResult(SponsorTournamentChange.Invalid)));
        write.MapPost(tournament + "/publish", (Guid id, int revision, HttpContext http, AuthService auth,
            CancellationToken ct) => Command(http, auth, ct,
                actor => store.PublishAsync(actor, new(id, revision), ct)));
        write.MapPost(tournament + "/withdraw", (Guid id, int revision, HttpContext http, AuthService auth,
            CancellationToken ct) => Command(http, auth, ct,
                actor => store.WithdrawAsync(actor, new(id, revision), ct)));
        write.MapPost(tournament + "/eligibility", (Guid id, int revision, EligibilityRequest body, HttpContext http,
            AuthService auth, CancellationToken ct) => Command(http, auth, ct, actor =>
                body.AgeEligible is bool age && body.RegionEligible is bool region
                    ? store.RecordEligibilityAsync(actor, new(id, revision), new(body.EvidenceId, body.AccountId,
                        body.Jurisdiction ?? "", body.ExpiresAt, age, region), ct)
                    : Task.FromResult(SponsorTournamentChange.Invalid)));

        var entry = api.MapGroup("/api/v1/sponsored-tournaments").RequireRateLimiting("authenticated-command");
        entry.MapGet("", (HttpContext http, AuthService auth, CancellationToken ct) =>
            WithIdentity(http, auth, ct, async _ => Results.Ok(await store.ReadPublicAsync(ct))));
        entry.MapPost("/{id:guid}/{revision:int}/registration", (Guid id, int revision, HttpContext http,
            AuthService auth, CancellationToken ct) => WithIdentity(http, auth, ct, async actor =>
        {
            var result = await store.RegisterAsync(actor, new(id, revision), ct);
            return result.Status switch
            {
                "Registered" or nameof(TournamentEntryStatus.AlreadyRegistered) => Results.Ok(result),
                "Missing" => Results.NotFound(),
                "Invalid" => Results.BadRequest(result),
                "Unauthorized" => Results.Json(result, statusCode: StatusCodes.Status403Forbidden),
                _ => Results.Conflict(result)
            };
        }));
        return true;
    }

    private static Task<IResult> WithStaff(HttpContext http, AuthService auth, SponsoredTournamentStore store,
        CancellationToken ct, Func<Guid, SponsorStaffRole, Task<IResult>> work) => WithIdentity(http, auth, ct,
        async actor => await store.ReadRoleAsync(actor, ct) is { } role
            ? await work(actor, role)
            : Results.StatusCode(StatusCodes.Status403Forbidden));

    private static Task<IResult> Command(HttpContext http, AuthService auth, CancellationToken ct,
        Func<Guid, Task<SponsorTournamentChange>> work) => WithIdentity(http, auth, ct, async actor =>
    {
        var result = await work(actor);
        var body = new { status = result.ToString() };
        return result switch
        {
            SponsorTournamentChange.Applied or SponsorTournamentChange.Replay => Results.Ok(body),
            SponsorTournamentChange.Invalid => Results.BadRequest(body),
            SponsorTournamentChange.Missing => Results.NotFound(),
            SponsorTournamentChange.Unauthorized => Results.StatusCode(StatusCodes.Status403Forbidden),
            _ => Results.Conflict(body)
        };
    });

    private static async Task<IResult> WithIdentity(HttpContext http, AuthService auth, CancellationToken ct,
        Func<Guid, Task<IResult>> work)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var account = await auth.ValidateAsync(http.Request, ct);
            return account is null ? Results.Unauthorized() : await work(account.AccountId);
        }
        catch (NpgsqlException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
    }
}
