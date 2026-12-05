using Npgsql;

namespace Hokmnameh.Api;

public sealed record AcademyView(long CompletedRounds, long PracticeXp, bool StarterClaimed, int StarterCredit);

// Eligibility is derived solely from server-recorded round outcomes and participant seat masks.
// No client-submitted score, XP, match ID or currency amount is accepted.
public sealed class AcademyProgress(string connectionString)
{
    private const string Eligible = """
        SELECT r.match_id,r.event_sequence
        FROM round_results_v1 r
        JOIN match_events_v1 e ON e.match_id=r.match_id AND e.sequence=r.event_sequence AND e.kind='round-closed'
        JOIN recorded_matches m ON m.id=r.match_id AND m.game_mode='practice'
        JOIN match_participants p ON p.match_id=r.match_id AND p.account_id=@account
        WHERE (r.eligible_seats::integer & (1 << p.seat::integer)) <> 0
        """;

    public async Task<AcademyView> ReadAsync(Guid accountId, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        return await ReadAsync(c, accountId, ct);
    }

    public async Task<AcademyView> ClaimAsync(Guid accountId, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        // The unique account constraint serializes concurrent retries across API processes.
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO academy_starter_credits_v1(account_id,match_id,event_sequence)
            SELECT @account,e.match_id,e.event_sequence FROM (
            """ + Eligible + """
            ) e ORDER BY e.match_id,e.event_sequence LIMIT 1
            ON CONFLICT(account_id) DO NOTHING
            """, c);
        cmd.Parameters.AddWithValue("account",accountId);
        await cmd.ExecuteNonQueryAsync(ct);
        return await ReadAsync(c,accountId,ct);
    }

    private static async Task<AcademyView> ReadAsync(NpgsqlConnection c, Guid accountId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM (
            """ + Eligible + """
            ) e),
            (SELECT coalesce(sum(a.amount),0) FROM xp_awards_v1 a
             JOIN recorded_matches m ON m.id=a.match_id AND m.game_mode='practice'
             WHERE a.account_id=@account),
            coalesce((SELECT amount FROM academy_starter_credits_v1 WHERE account_id=@account),0)
            """, c);
        cmd.Parameters.AddWithValue("account",accountId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        int credit = reader.GetInt32(2);
        return new AcademyView(reader.GetInt64(0),reader.GetInt64(1),credit>0,credit);
    }
}
