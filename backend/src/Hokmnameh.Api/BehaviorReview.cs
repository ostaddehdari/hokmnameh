using Npgsql;

namespace Hokmnameh.Api;

public sealed record BehaviorAppealRequest(string? Reason);
public sealed record BehaviorIncident(Guid MatchId, long EventSequence, DateTimeOffset HappenedAt,
    string Category, bool AppealRequested,
    string ControlContext = "automatic-unclassified", DateTimeOffset? ReclaimedAt = null,
    string? AppealReason = null, DateTimeOffset? AppealRequestedAt = null);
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
        // A single statement gives the total, evidence and appeal flags one
        // PostgreSQL snapshot and one clock boundary. The 100-row page is
        // presentation only and never limits the distinct-match review count.
        await using var cmd = new NpgsqlCommand("""
            WITH evidence AS NOT MATERIALIZED (
                SELECT e.match_id,e.sequence,e.happened_at,e.kind,e.actor_seat,e.public_value
                FROM match_events_v1 e
                JOIN match_participants p ON p.match_id=e.match_id AND p.seat=e.actor_seat AND p.account_id=@account
                JOIN recorded_matches m ON m.id=e.match_id AND m.game_mode<>'practice'
                WHERE e.kind IN ('seat-abandoned','card-auto-played','trump-fallback','trump-staged-fallback')
                  AND e.happened_at>=now()-interval '30 days'
            ), totals AS (
                SELECT count(DISTINCT match_id) AS explicit_leave_matches
                FROM evidence WHERE kind='seat-abandoned'
            ), page AS (
                SELECT match_id,sequence,happened_at,kind,actor_seat,public_value FROM evidence
                ORDER BY happened_at DESC,sequence DESC,match_id DESC LIMIT 100
            )
            SELECT t.explicit_leave_matches,p.match_id,p.sequence,p.happened_at,p.kind,(a.account_id IS NOT NULL),
                   prior.kind AS prior_control,
                   CASE WHEN following.kind='seat-reclaimed'
                          AND p.public_value>0
                          AND following.public_value::bigint=p.public_value::bigint+1
                        THEN following.happened_at END AS reclaimed_at,
                   a.reason,a.requested_at
            FROM totals t LEFT JOIN page p ON TRUE
            LEFT JOIN behavior_appeals_v1 a ON a.match_id=p.match_id AND a.event_sequence=p.sequence AND a.account_id=@account
            LEFT JOIN LATERAL (
                SELECT e.kind FROM match_events_v1 e
                WHERE e.match_id=p.match_id AND e.actor_seat=p.actor_seat
                  AND e.sequence<p.sequence AND e.kind IN ('seat-abandoned','seat-reclaimed')
                ORDER BY e.sequence DESC LIMIT 1
            ) prior ON p.kind<>'seat-abandoned'
            LEFT JOIN LATERAL (
                SELECT e.kind,e.public_value,e.happened_at FROM match_events_v1 e
                WHERE e.match_id=p.match_id AND e.actor_seat=p.actor_seat
                  AND e.sequence>p.sequence AND e.kind IN ('seat-abandoned','seat-reclaimed')
                ORDER BY e.sequence ASC LIMIT 1
            ) following ON p.kind='seat-abandoned'
            ORDER BY p.happened_at DESC,p.sequence DESC,p.match_id DESC
            """,c);
        cmd.Parameters.AddWithValue("account",account);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        int n = 0;
        if (await reader.ReadAsync(ct))
        {
            n = checked((int)reader.GetInt64(0));
            do
            {
                if (reader.IsDBNull(1)) continue; // the aggregate's row when the page is empty
                bool explicitLeave = reader.GetString(4) == "seat-abandoned";
                // A prior durable handover proves control by the replacement bot;
                // an automatic move without that evidence cannot prove the cause
                // of a miss (disconnect, AFK, timeout or other interruption).
                string context = explicitLeave ? "explicit-handover" :
                    !reader.IsDBNull(6) && reader.GetString(6) == "seat-abandoned"
                        ? "replacement-bot" : "automatic-unclassified";
                incidents.Add(new BehaviorIncident(reader.GetGuid(1),reader.GetInt64(2),
                    new DateTimeOffset(reader.GetDateTime(3).ToUniversalTime()),
                    explicitLeave ? "explicit-leave" : "automatic-turn",reader.GetBoolean(5),
                    context, ReadOptionalUtc(reader,7),
                    reader.IsDBNull(8) ? null : reader.GetString(8), ReadOptionalUtc(reader,9)));
            } while (await reader.ReadAsync(ct));
        }
        return new BehaviorReviewView(n,n==0 ? "none" : n==1 ? "notice" : n<4 ? "review" : "priority-review",incidents.ToArray());
    }

    private static DateTimeOffset? ReadOptionalUtc(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : new DateTimeOffset(reader.GetDateTime(ordinal).ToUniversalTime());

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
