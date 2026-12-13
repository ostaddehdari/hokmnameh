using System.Globalization;
using System.Text.Json;
using Npgsql;

namespace Hokmnameh.Api;

// Local operator CLI, aggregate-only. Existing operational credential and
// process access controls apply. No schema writes or public route.
internal static class RoyalOperationalHealthReader
{
    private const long MaxCohortRows = 10_000;

    internal static async Task<int> RunAsync(string[] args, IConfiguration config)
    {
        if (args is not ["--royal-health", var first, var last] ||
            !DateOnly.TryParseExact(first, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !DateOnly.TryParseExact(last, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) ||
            end > DateOnly.FromDateTime(DateTime.UtcNow) || !new RoyalHealthWindow(start, end).Valid)
        {
            Console.Error.WriteLine("Usage: --royal-health YYYY-MM-DD YYYY-MM-DD (closed UTC days; maximum 31 days)");
            return 2;
        }

        string? configured = config.GetConnectionString("Postgres");
        if (string.IsNullOrWhiteSpace(configured))
        {
            Console.Error.WriteLine("Royal health database is not configured.");
            return 2;
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            var window = new RoyalHealthWindow(start, end);
            var counts = await ReadAsync(configured, window, deadline.Token);
            if (counts is null)
            {
                Console.Error.WriteLine("Royal health report is unavailable for this window. Select a shorter window.");
                return 3;
            }
            Console.WriteLine(JsonSerializer.Serialize(RoyalOperationalHealth.Summarize(window, counts),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            return 0;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or ArgumentException or
            OperationCanceledException or InvalidOperationException)
        {
            Console.Error.WriteLine("Royal health report is unavailable.");
            return 3;
        }
    }

    private static async Task<RoyalHealthLedgerCounts?> ReadAsync(string database, RoyalHealthWindow window,
        CancellationToken ct)
    {
        var options = new NpgsqlConnectionStringBuilder(database)
        {
            Pooling = false, Timeout = 5, CommandTimeout = 5, ApplicationName = "hokmnameh-royal-health"
        };
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, tx))
            await readOnly.ExecuteNonQueryAsync(ct);

        // Each aggregate counts at most one genuine row per canonical key and
        // rejects a truncated cohort instead of presenting it as complete.
        // COUNT and all outcome subqueries share a single statement snapshot.
        await using var command = new NpgsqlCommand("""
            WITH award_cohort AS MATERIALIZED (
                SELECT match_id,account_id FROM royal_piece_awards_v1
                WHERE created_at>=@start AND created_at<@end LIMIT 10001
            ), completion_cohort AS MATERIALIZED (
                SELECT 1 FROM royal_completions_v1
                WHERE completed_at>=@start AND completed_at<@end LIMIT 10001
            ), claim_cohort AS MATERIALIZED (
                SELECT account_id,collection_id,collection_revision FROM royal_grant_outbox_v1
                WHERE enqueued_at>=@start AND enqueued_at<@end LIMIT 10001
            )
            SELECT (SELECT count(*) FROM award_cohort),
                (SELECT count(*) FROM award_cohort a JOIN royal_award_compensations_v1 r USING(match_id,account_id)
                    WHERE r.corrected_at<@end),
                (SELECT count(*) FROM completion_cohort),
                (SELECT count(*) FROM claim_cohort),
                (SELECT count(*) FROM claim_cohort c JOIN royal_grant_settlements_v1 s
                    USING(account_id,collection_id,collection_revision) WHERE s.settled_at<@end)
            """, connection, tx);
        command.Parameters.AddWithValue("start", window.StartInclusive.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        command.Parameters.AddWithValue("end", window.EndExclusive.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        long awards = row.GetInt64(0), completions = row.GetInt64(2), claims = row.GetInt64(3);
        return awards > MaxCohortRows || completions > MaxCohortRows || claims > MaxCohortRows
            ? null
            : new RoyalHealthLedgerCounts(awards, row.GetInt64(1), completions, claims, row.GetInt64(4));
    }
}
