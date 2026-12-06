using Npgsql;

namespace Hokmnameh.Api;

public sealed record BehaviorAppealRequest(string? Reason);
public sealed record BehaviorIncident(Guid MatchId, long EventSequence, DateTimeOffset HappenedAt,
    string Category, bool AppealRequested);
public sealed record BehaviorReviewView(int ExplicitLeaveMatches, string ReviewTier, BehaviorIncident[] Incidents);

// Own-account evidence only. An expired turn or socket failure is not evidence of intent.
// Tiers request review; no cup/coin/MMR or queue punishment is applied here.
public sealed class BehaviorReview(string connectionString)
{
    public async Task<BehaviorReviewView> ReadAsync(Guid account, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        var incidents = new List<BehaviorIncident>();
        await using var cmd = new NpgsqlCommand("""
            SELECT e.match_id,e.sequence,e.happened_at,e.kind,(a.account_id IS NOT NULL)
            FROM match_events_v1 e
            JOIN match_participants p ON p.match_id=e.match_id AND p.seat=e.actor_seat AND p.account_id=@account
            JOIN recorded_matches m ON m.id=e.match_id AND m.game_mode<>'practice'
            LEFT JOIN behavior_appeals_v1 a ON a.match_id=e.match_id AND a.event_sequence=e.sequence AND a.account_id=p.account_id
            WHERE e.kind IN ('seat-abandoned','card-auto-played','trump-fallback','trump-staged-fallback')
              AND e.happened_at>=now()-interval '30 days'
            ORDER BY e.happened_at DESC,e.sequence DESC LIMIT 100
            """,c);
        cmd.Parameters.AddWithValue("account",account);
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                incidents.Add(new BehaviorIncident(reader.GetGuid(0),reader.GetInt64(1),
                    new DateTimeOffset(reader.GetDateTime(2).ToUniversalTime()),
                    reader.GetString(3)=="seat-abandoned" ? "explicit-leave" : "automatic-turn",reader.GetBoolean(4)));
        // Count distinct matches, even if a player has repeatedly left/reclaimed one seat.
        await using var count = new NpgsqlCommand("""
            SELECT count(DISTINCT e.match_id) FROM match_events_v1 e
            JOIN match_participants p ON p.match_id=e.match_id AND p.seat=e.actor_seat AND p.account_id=@account
            JOIN recorded_matches m ON m.id=e.match_id AND m.game_mode<>'practice'
            WHERE e.kind='seat-abandoned' AND e.happened_at>=now()-interval '30 days'
            """,c);
        count.Parameters.AddWithValue("account",account);
        var n = Convert.ToInt32(await count.ExecuteScalarAsync(ct));
        return new BehaviorReviewView(n,n==0 ? "none" : n==1 ? "notice" : n<4 ? "review" : "priority-review",incidents.ToArray());
    }

    public async Task<bool> AppealAsync(Guid account, Guid match, long sequence, string? reason, CancellationToken ct)
    {
        if (reason is not ("connection" or "accidental" or "other")) return false;
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        // Idempotent: an existing own appeal is returned as success; other seats are never writable.
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO behavior_appeals_v1(match_id,event_sequence,account_id,reason)
            SELECT e.match_id,e.sequence,p.account_id,@reason FROM match_events_v1 e
            JOIN match_participants p ON p.match_id=e.match_id AND p.seat=e.actor_seat AND p.account_id=@account
            JOIN recorded_matches m ON m.id=e.match_id AND m.game_mode<>'practice'
            WHERE e.match_id=@match AND e.sequence=@sequence AND e.kind='seat-abandoned'
              AND e.happened_at>=now()-interval '30 days'
            ON CONFLICT(match_id,event_sequence,account_id) DO UPDATE SET reason=behavior_appeals_v1.reason
            """,c);
        cmd.Parameters.AddWithValue("account",account);
        cmd.Parameters.AddWithValue("match",match);
        cmd.Parameters.AddWithValue("sequence",sequence);
        cmd.Parameters.AddWithValue("reason",reason);
        return await cmd.ExecuteNonQueryAsync(ct)==1;
    }
}
