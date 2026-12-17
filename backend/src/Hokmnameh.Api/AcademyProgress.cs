using Hokmnameh.Core;
using Npgsql;

namespace Hokmnameh.Api;

public sealed record AcademyView(long CompletedRounds, long PracticeXp, bool StarterClaimed, int StarterCredit);
public sealed record AcademyRoundView(DateTimeOffset CompletedAt, bool Won, int Xp, string XpState);
public sealed record AcademyHistoryView(IReadOnlyList<AcademyRoundView> Rounds);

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

    public async Task<AcademyHistoryView> ReadRecentRoundsAsync(Guid accountId, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        // Seat ownership and all XP rows are scoped to the validated account.
        // Return result summaries only, not match IDs, replay data or other players.
        await using var cmd = new NpgsqlCommand("""
            WITH own_practice AS (
                SELECT p.match_id, min(p.seat) AS seat
                FROM match_participants p
                JOIN recorded_matches m ON m.id=p.match_id AND m.game_mode='practice'
                WHERE p.account_id=@account
                GROUP BY p.match_id HAVING count(*)=1
            )
            SELECT e.happened_at, p.seat, r.winning_team, coalesce(a.amount,0),
                   (r.eligible_seats::integer & (1 << p.seat::integer)) <> 0 AS was_xp_eligible
            FROM own_practice p
            JOIN round_results_v1 r ON r.match_id=p.match_id
            JOIN match_events_v1 e ON e.match_id=r.match_id AND e.sequence=r.event_sequence
                AND e.kind='round-closed'
            LEFT JOIN xp_awards_v1 a ON a.match_id=r.match_id AND a.event_sequence=r.event_sequence
                AND a.account_id=@account
            WHERE e.happened_at >= now() - interval '30 days'
            ORDER BY e.happened_at DESC,r.match_id DESC,r.event_sequence DESC
            LIMIT 20
            """, c);
        cmd.Parameters.AddWithValue("account", accountId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rounds = new List<AcademyRoundView>(20);
        while (await reader.ReadAsync(ct))
        {
            int amount = reader.GetInt32(3);
            // Do not infer a past daily-cap decision from the current policy.
            string xpState = amount > 0 ? "recorded" : reader.GetBoolean(4) ? "not-recorded" : "ineligible";
            rounds.Add(new AcademyRoundView(reader.GetFieldValue<DateTimeOffset>(0),
                HokmGame.TeamOf(reader.GetInt16(1)) == reader.GetInt16(2), amount, xpState));
        }
        return new AcademyHistoryView(rounds.AsReadOnly());
    }

    public async Task<AcademyView> ClaimAsync(Guid accountId, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        // Both the account PK and the redundant round/account unique key can
        // be hit by concurrent retries. Either conflict means the same account
        // already owns its one-time grant; other integrity errors still surface.
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO academy_starter_credits_v1(account_id,match_id,event_sequence)
            SELECT @account,e.match_id,e.event_sequence FROM (
            """ + Eligible + """
            ) e ORDER BY e.match_id,e.event_sequence LIMIT 1
            ON CONFLICT DO NOTHING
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
