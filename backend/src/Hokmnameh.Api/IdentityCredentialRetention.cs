using System.Text.Json;
using Npgsql;
using Microsoft.Extensions.Configuration;

namespace Hokmnameh.Api;

internal static class IdentityCredentialRetention
{
    internal static async Task<int> RunAsync(string[] args, IConfiguration config)
    {
        if (args is not ["--prune-identity-credentials"] ||
            config.GetConnectionString("Postgres") is not { Length: > 0 } database)
        {
            Console.Error.WriteLine("Identity credential cleanup is unavailable.");
            return 2;
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        try
        {
            await using var db = new NpgsqlConnection(database);
            await db.OpenAsync(ct);
            // A challenge remains for at least 24 hours after expiry so the
            // per-phone send ledger still covers its entire quota window.
            await using var query = new NpgsqlCommand("""
                WITH expired_challenges AS MATERIALIZED (
                    SELECT id FROM phone_challenges_v1
                    WHERE expires_at<now()-interval '24 hours'
                      AND created_at<now()-interval '24 hours'
                    ORDER BY expires_at,id LIMIT 1000 FOR UPDATE SKIP LOCKED
                ), removed_challenges AS (
                    DELETE FROM phone_challenges_v1 c USING expired_challenges e WHERE c.id=e.id RETURNING 1
                ), expired_sessions AS MATERIALIZED (
                    SELECT id FROM auth_sessions
                    WHERE expires_at<now()-interval '24 hours'
                    ORDER BY expires_at,id LIMIT 1000 FOR UPDATE SKIP LOCKED
                ), removed_sessions AS (
                    DELETE FROM auth_sessions s USING expired_sessions e WHERE s.id=e.id RETURNING 1
                )
                SELECT (SELECT count(*) FROM removed_challenges),(SELECT count(*) FROM removed_sessions)
                """, db) { CommandTimeout = 10 };
            await using var result = await query.ExecuteReaderAsync(ct);
            if (!await result.ReadAsync(ct)) return 3;
            var totals = new { expiredChallenges = result.GetInt64(0), expiredSessions = result.GetInt64(1) };
            await result.DisposeAsync();
            Console.WriteLine(JsonSerializer.Serialize(totals));
            return 0;
        }
        catch (Exception error) when (error is NpgsqlException or OperationCanceledException or TimeoutException or ArgumentException)
        {
            Console.Error.WriteLine("Identity credential cleanup is unavailable.");
            return 3;
        }
    }
}
