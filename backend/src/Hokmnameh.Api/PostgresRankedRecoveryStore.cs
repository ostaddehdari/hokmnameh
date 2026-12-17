using Npgsql;

namespace Hokmnameh.Api;

internal enum RankedRecoveryWrite { Appended, AlreadyRecorded, Conflict }
internal enum RankedRecoveryStatus { Restricted, RequirementMet, WindowExpired }
internal sealed record RankedRecoveryDecision(RankedRecoveryWindow Window, Guid ReviewerId, string Reason);
internal sealed record RankedRecoveryView(Guid DecisionId, string PolicyVersion, string Reason,
    DateTimeOffset EndsBefore, int Required, int Confirmed, int Remaining, RankedRecoveryStatus Status);

// Receipts must come from an independently authenticated adjudicator who has confirmed
// full human play under the decision's policy. DB guards verify the recorded free game,
// roster and terminal audit; they cannot prove the history or reviewer authority alone.
// No public endpoint, default sanction threshold, account mutation or admission activation.
internal sealed class PostgresRankedRecoveryStore(string connectionString)
{
    internal static bool Valid(RankedRecoveryDecision decision)
    {
        var w=decision.Window;
        return w.AccountId!=Guid.Empty && w.DecisionId!=Guid.Empty &&
            decision.ReviewerId!=Guid.Empty && decision.ReviewerId!=w.AccountId &&
            decision.Reason is "explicit_leave" or "verified_report" &&
            !string.IsNullOrWhiteSpace(w.PolicyVersion) && w.PolicyVersion.Length<=64 &&
            w.BeginsAt!=default && w.BeginsAt.Offset==TimeSpan.Zero && w.EndsBefore.Offset==TimeSpan.Zero &&
            w.BeginsAt.Ticks%10==0 && w.EndsBefore.Ticks%10==0 &&
            w.EndsBefore>w.BeginsAt && w.RequiredCompletions is >=1 and <=10000;
    }

    public async Task<RankedRecoveryWrite> RegisterAsync(RankedRecoveryDecision decision,CancellationToken ct=default)
    {
        if(!Valid(decision)) return RankedRecoveryWrite.Conflict;
        var w=decision.Window;
        await using var c=new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        // Serialize decisions for a single account, including overlapping windows.
        await using(var l=new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key,0))",c,tx))
        {
            l.Parameters.AddWithValue("key",$"ranked-recovery-v1:{w.AccountId:N}");
            await l.ExecuteNonQueryAsync(ct);
        }
        await using(var read=new NpgsqlCommand("""
            SELECT account_id,reviewer_id,policy_version,reason,begins_at,ends_before,required_completions
            FROM ranked_recovery_decisions_v1 WHERE decision_id=@decision
            """,c,tx))
        {
            read.Parameters.AddWithValue("decision",w.DecisionId);
            await using var r=await read.ExecuteReaderAsync(ct);
            if(await r.ReadAsync(ct))
                return r.GetGuid(0)==w.AccountId && r.GetGuid(1)==decision.ReviewerId &&
                    r.GetString(2)==w.PolicyVersion && r.GetString(3)==decision.Reason &&
                    r.GetFieldValue<DateTimeOffset>(4)==w.BeginsAt && r.GetFieldValue<DateTimeOffset>(5)==w.EndsBefore &&
                    r.GetInt32(6)==w.RequiredCompletions ? RankedRecoveryWrite.AlreadyRecorded : RankedRecoveryWrite.Conflict;
        }
        await using(var check=new NpgsqlCommand("""
            SELECT 1 FROM ranked_recovery_decisions_v1
            WHERE account_id=@account AND begins_at<@end AND ends_before>@begin LIMIT 1
            """,c,tx))
        {
            Bind(check,w);
            if(await check.ExecuteScalarAsync(ct) is not null) return RankedRecoveryWrite.Conflict;
        }
        await using(var insert=new NpgsqlCommand("""
            INSERT INTO ranked_recovery_decisions_v1(decision_id,account_id,reviewer_id,policy_version,reason,begins_at,ends_before,required_completions)
            VALUES(@decision,@account,@reviewer,@policy,@reason,@begin,@end,@required)
            ON CONFLICT DO NOTHING
            """,c,tx))
        {
            Bind(insert,w);
            insert.Parameters.AddWithValue("reviewer",decision.ReviewerId);
            insert.Parameters.AddWithValue("reason",decision.Reason);
            insert.Parameters.AddWithValue("policy",w.PolicyVersion);
            insert.Parameters.AddWithValue("required",w.RequiredCompletions);
            if(await insert.ExecuteNonQueryAsync(ct)!=1) return RankedRecoveryWrite.Conflict;
        }
        await tx.CommitAsync(ct);
        return RankedRecoveryWrite.Appended;
    }

    public async Task<RankedRecoveryWrite> RecordCompletionAsync(Guid account,Guid decisionId,Guid matchId,
        Guid adjudicationId,string policyVersion,CancellationToken ct=default)
    {
        if(account==Guid.Empty || decisionId==Guid.Empty || matchId==Guid.Empty || adjudicationId==Guid.Empty ||
            string.IsNullOrWhiteSpace(policyVersion)) return RankedRecoveryWrite.Conflict;
        await using var c=new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        // Hold the decision row for competing requests. Terminal time comes from DB.
        DateTimeOffset begin,end;
        await using(var decision=new NpgsqlCommand("""
            SELECT begins_at,ends_before FROM ranked_recovery_decisions_v1
            WHERE decision_id=@decision AND account_id=@account AND policy_version=@policy FOR UPDATE
            """,c,tx))
        {
            decision.Parameters.AddWithValue("decision",decisionId);
            decision.Parameters.AddWithValue("account",account);
            decision.Parameters.AddWithValue("policy",policyVersion);
            await using var r=await decision.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct)) return RankedRecoveryWrite.Conflict;
            begin=r.GetFieldValue<DateTimeOffset>(0);end=r.GetFieldValue<DateTimeOffset>(1);
        }
        await using(var existing=new NpgsqlCommand("""
            SELECT adjudication_id FROM ranked_recovery_completions_v1
            WHERE decision_id=@decision AND account_id=@account AND match_id=@match
            """,c,tx))
        {
            existing.Parameters.AddWithValue("decision",decisionId);
            existing.Parameters.AddWithValue("account",account);
            existing.Parameters.AddWithValue("match",matchId);
            if(await existing.ExecuteScalarAsync(ct) is Guid prior)
                return prior==adjudicationId ? RankedRecoveryWrite.AlreadyRecorded : RankedRecoveryWrite.Conflict;
        }
        await using(var insert=new NpgsqlCommand("""
            INSERT INTO ranked_recovery_completions_v1(decision_id,account_id,match_id,adjudication_id,completed_at)
            SELECT @decision,@account,m.id,@receipt,m.ended_at FROM recorded_matches m
            WHERE m.id=@match AND m.game_mode='free' AND m.ended_at>@begin AND m.ended_at<@end
              AND m.ended_at<=now() AND m.started_at>=@begin AND m.winning_team IS NOT NULL AND m.audit_checksum IS NOT NULL
              AND (SELECT count(*) FROM match_participants p WHERE p.match_id=m.id)=4
              AND (SELECT count(DISTINCT p.account_id) FROM match_participants p WHERE p.match_id=m.id)=4
              AND EXISTS(SELECT 1 FROM match_participants p WHERE p.match_id=m.id AND p.account_id=@account)
            ON CONFLICT DO NOTHING
            """,c,tx))
        {
            insert.Parameters.AddWithValue("decision",decisionId);
            insert.Parameters.AddWithValue("account",account);
            insert.Parameters.AddWithValue("match",matchId);
            insert.Parameters.AddWithValue("receipt",adjudicationId);
            insert.Parameters.AddWithValue("begin",begin);insert.Parameters.AddWithValue("end",end);
            if(await insert.ExecuteNonQueryAsync(ct)!=1) return RankedRecoveryWrite.Conflict;
        }
        await tx.CommitAsync(ct);
        return RankedRecoveryWrite.Appended;
    }

    // Subject-only view based on one consistent SQL snapshot. Unknown is not released.
    public async Task<RankedRecoveryView?> ReadAuthorizedAsync(Guid account,Guid decisionId,DateTimeOffset asOf,
        CancellationToken ct=default)
    {
        if(account==Guid.Empty || decisionId==Guid.Empty || asOf.Offset!=TimeSpan.Zero) return null;
        await using var c=new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand("""
            SELECT d.policy_version,d.reason,d.begins_at,d.ends_before,d.required_completions,c.match_id,c.completed_at
            FROM ranked_recovery_decisions_v1 d LEFT JOIN ranked_recovery_completions_v1 c
              ON c.decision_id=d.decision_id AND c.account_id=d.account_id AND c.completed_at<=@asof
            WHERE d.account_id=@account AND d.decision_id=@decision
            """,c);
        cmd.Parameters.AddWithValue("account",account);cmd.Parameters.AddWithValue("decision",decisionId);
        cmd.Parameters.AddWithValue("asof",asOf);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        RankedRecoveryWindow? window=null;string? reason=null;
        var completions=new List<RankedRecoveryCompletion>();
        while(await r.ReadAsync(ct))
        {
            window??=new(account,decisionId,r.GetString(0),r.GetFieldValue<DateTimeOffset>(2),r.GetFieldValue<DateTimeOffset>(3),r.GetInt32(4));
            reason=r.GetString(1);
            if(!r.IsDBNull(5)) completions.Add(new(account,r.GetGuid(5),decisionId,window.Value.PolicyVersion,r.GetFieldValue<DateTimeOffset>(6)));
        }
        if(window is not { } w) return null;
        var s=RankedRecoveryProgress.FromAuthorizedSnapshot(account,w,asOf,completions);
        if(s is not { } summary) return null;
        var status=summary.RequirementMet ? RankedRecoveryStatus.RequirementMet :
            summary.WindowExpired ? RankedRecoveryStatus.WindowExpired : RankedRecoveryStatus.Restricted;
        return new(decisionId,w.PolicyVersion,reason!,w.EndsBefore,w.RequiredCompletions,
            summary.ConfirmedCompletions,summary.RemainingCompletions,status);
    }

    private static void Bind(NpgsqlCommand cmd,RankedRecoveryWindow w)
    {
        cmd.Parameters.AddWithValue("decision",w.DecisionId);cmd.Parameters.AddWithValue("account",w.AccountId);
        cmd.Parameters.AddWithValue("begin",w.BeginsAt);cmd.Parameters.AddWithValue("end",w.EndsBefore);
    }
}
