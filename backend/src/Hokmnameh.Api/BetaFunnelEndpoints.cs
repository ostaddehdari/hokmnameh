using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;

namespace Hokmnameh.Api;

internal static class BetaFunnelEndpoints
{
    internal const string Policy = "development-funnel-v1";
    private static readonly HashSet<string> Steps = new(StringComparer.Ordinal)
    {
        "session-start", "tutorial-finished", "connect-attempt", "connect-ok", "connect-failed", "hand-finished"
    };

    internal sealed record ConsentInput(string? PolicyRevision, bool? Allowed);
    internal sealed record StepInput(string? Step);

    internal static void MapDevelopmentBetaFunnel(this RouteGroupBuilder api, WebApplication app)
    {
        if (!app.Environment.IsDevelopment() || Configure(app.Configuration) is not { } store) return;
        var routes = api.MapGroup("/api/v1/beta-funnel").RequireRateLimiting("authenticated-command");
        routes.MapGet("/consent", (HttpContext context, AuthService auth, CancellationToken ct) =>
            Authorized(context, auth, store, ct, async subject =>
                Results.Ok(new { policyRevision = Policy, allowed = await store.HasAsync(subject, ct) })));
        routes.MapPut("/consent", (ConsentInput input, HttpContext context, AuthService auth, CancellationToken ct) =>
            Authorized(context, auth, store, ct, async subject =>
            {
                if (input.PolicyRevision != Policy || input.Allowed is not bool allowed) return Results.BadRequest();
                await store.SetAsync(subject, allowed, ct);
                return Results.NoContent();
            }));
        routes.MapPost("/step", (StepInput input, HttpContext context, AuthService auth, CancellationToken ct) =>
            Authorized(context, auth, store, ct, async subject =>
            {
                if (input.Step is not { } step || !Steps.Contains(step)) return Results.BadRequest();
                // A missing consent row is deliberately indistinguishable from a deduplicated report.
                await store.RecordAsync(subject, step, ct);
                return Results.NoContent();
            }));
    }

    private static async Task<IResult> Authorized(HttpContext context, AuthService auth, Store store,
        CancellationToken ct, Func<byte[], Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        try
        {
            var identity = await auth.ValidateAsync(context.Request, ct);
            return identity is null ? Results.Unauthorized() : await action(store.Subject(identity.AccountId));
        }
        catch (NpgsqlException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
    }

    private static Store? Configure(IConfiguration config)
    {
        if (!config.GetValue<bool>("Hokm:BetaFunnel:Enabled") ||
            config.GetConnectionString("Postgres") is not { Length: > 0 } database ||
            config["Hokm:BetaFunnel:ScopeKeyBase64"] is not { Length: 44 } configured) return null;
        try
        {
            var key = Convert.FromBase64String(configured);
            return key.Length == 32 ? new Store(database, key) : null;
        }
        catch (FormatException) { return null; }
    }

    // Operator-only deliberate invocation. Reads counts without account,
    // device, match or network information. The separate prune mode is bounded.
    internal static async Task<int> RunSummaryAsync(string[] args, IConfiguration config)
    {
        var environment = config["ASPNETCORE_ENVIRONMENT"] ?? config["DOTNET_ENVIRONMENT"];
        if (environment != "Development" || Configure(config) is not { } store ||
            args is not (["--beta-funnel-summary"] or ["--beta-funnel-summary", "--prune-expired"]))
        {
            Console.Error.WriteLine("Development beta funnel is unavailable.");
            return 2;
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            if (args.Length == 2)
                Console.WriteLine(JsonSerializer.Serialize(new { pruned = await store.PruneAsync(deadline.Token) }));
            else
                Console.WriteLine(JsonSerializer.Serialize(await store.SummaryAsync(deadline.Token)));
            return 0;
        }
        catch (Exception error) when (error is NpgsqlException or OperationCanceledException or TimeoutException)
        {
            Console.Error.WriteLine("Beta funnel operation unavailable.");
            return 3;
        }
    }

    internal sealed class Store(string database, byte[] key)
    {
        private readonly string _database = new NpgsqlConnectionStringBuilder(database)
        {
            CommandTimeout = 5, Timeout = 4, MaxPoolSize = 8, ApplicationName = "hokmnameh-beta-funnel"
        }.ConnectionString;

        internal byte[] Subject(Guid account) => HMACSHA256.HashData(key, account.ToByteArray());

        internal async Task<bool> HasAsync(byte[] subject, CancellationToken ct)
        {
            await using var db = new NpgsqlConnection(_database);
            await db.OpenAsync(ct);
            await using var query = new NpgsqlCommand("SELECT 1 FROM development_beta_funnel_consent_v1 WHERE subject=@subject", db);
            query.Parameters.AddWithValue("subject", subject);
            return await query.ExecuteScalarAsync(ct) is not null;
        }

        internal async Task SetAsync(byte[] subject, bool allowed, CancellationToken ct)
        {
            await using var db = new NpgsqlConnection(_database);
            await db.OpenAsync(ct);
            await using var query = new NpgsqlCommand(allowed
                ? "INSERT INTO development_beta_funnel_consent_v1(subject,policy_revision) VALUES (@subject,'development-funnel-v1') ON CONFLICT DO NOTHING"
                : "DELETE FROM development_beta_funnel_consent_v1 WHERE subject=@subject", db);
            query.Parameters.AddWithValue("subject", subject);
            await query.ExecuteNonQueryAsync(ct);
        }

        internal async Task RecordAsync(byte[] subject, string step, CancellationToken ct)
        {
            await using var db = new NpgsqlConnection(_database);
            await db.OpenAsync(ct);
            await using var query = new NpgsqlCommand("""
                INSERT INTO development_beta_funnel_days_v1(subject,step)
                SELECT subject,@step FROM development_beta_funnel_consent_v1 WHERE subject=@subject FOR KEY SHARE
                ON CONFLICT DO NOTHING
                """, db);
            query.Parameters.AddWithValue("subject", subject);
            query.Parameters.AddWithValue("step", step);
            await query.ExecuteNonQueryAsync(ct);
        }

        internal async Task<int> PruneAsync(CancellationToken ct)
        {
            await using var db = new NpgsqlConnection(_database);
            await db.OpenAsync(ct);
            await using var query = new NpgsqlCommand("""
                WITH expired AS (
                    SELECT subject,observed_day,step FROM development_beta_funnel_days_v1
                    WHERE observed_day < (now() AT TIME ZONE 'UTC')::date-30
                    ORDER BY observed_day LIMIT 1000 FOR UPDATE SKIP LOCKED
                )
                DELETE FROM development_beta_funnel_days_v1 e USING expired x
                WHERE e.subject=x.subject AND e.observed_day=x.observed_day AND e.step=x.step
                """, db);
            return await query.ExecuteNonQueryAsync(ct);
        }

        internal async Task<object> SummaryAsync(CancellationToken ct)
        {
            await using var db = new NpgsqlConnection(_database);
            await db.OpenAsync(ct);
            await using var query = new NpgsqlCommand("""
                WITH observed AS MATERIALIZED (
                    SELECT subject,observed_day,step FROM development_beta_funnel_days_v1
                    WHERE observed_day >= (now() AT TIME ZONE 'UTC')::date-30
                    AND observed_day < (now() AT TIME ZONE 'UTC')::date LIMIT 100001
                ), starts AS (
                    SELECT subject,min(observed_day) AS cohort_day FROM observed WHERE step='session-start' GROUP BY subject
                ), retention AS (
                    SELECT
                      count(*) FILTER (WHERE cohort_day+1 < (now() AT TIME ZONE 'UTC')::date) AS eligible_day1,
                      count(*) FILTER (WHERE cohort_day+7 < (now() AT TIME ZONE 'UTC')::date) AS eligible_day7,
                      count(d1.subject) AS returned_day1,
                      count(d7.subject) AS returned_day7
                    FROM starts s
                    LEFT JOIN observed d1 ON d1.subject=s.subject AND d1.step='session-start' AND d1.observed_day=s.cohort_day+1
                    LEFT JOIN observed d7 ON d7.subject=s.subject AND d7.step='session-start' AND d7.observed_day=s.cohort_day+7
                )
                SELECT (SELECT count(*) FROM observed),
                    (SELECT count(DISTINCT subject) FROM observed WHERE step='session-start'),
                    (SELECT count(DISTINCT subject) FROM observed WHERE step='tutorial-finished'),
                    (SELECT count(DISTINCT subject) FROM observed WHERE step='connect-attempt'),
                    (SELECT count(DISTINCT subject) FROM observed WHERE step='connect-ok'),
                    (SELECT count(DISTINCT subject) FROM observed WHERE step='connect-failed'),
                    (SELECT count(DISTINCT subject) FROM observed WHERE step='hand-finished'),
                    eligible_day1,returned_day1,eligible_day7,returned_day7 FROM retention
                """, db);
            await using var row = await query.ExecuteReaderAsync(ct);
            if (!await row.ReadAsync(ct) || row.GetInt64(0) > 100000)
                return new { format = Policy, available = false };
            return new
            {
                format = Policy, available = true, closedUtcDays = 30,
                sessionSubjects = row.GetInt64(1), tutorialSubjects = row.GetInt64(2),
                connectionAttemptSubjects = row.GetInt64(3), connectionSuccessSubjects = row.GetInt64(4),
                connectionFailureSubjects = row.GetInt64(5), handCompletionSubjects = row.GetInt64(6),
                eligibleDay1 = row.GetInt64(7), returnedDay1 = row.GetInt64(8),
                eligibleDay7 = row.GetInt64(9), returnedDay7 = row.GetInt64(10)
            };
        }
    }
}
