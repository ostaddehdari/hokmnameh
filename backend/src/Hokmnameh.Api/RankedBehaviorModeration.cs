using Npgsql;

namespace Hokmnameh.Api;

internal sealed record RankedApprovedRecovery(RankedRecoveryDecision Decision,RankedBehaviorLedgerKey Source,Guid ApprovalEvidenceId);
internal sealed record RankedVerifiedRecoveryCompletion(Guid AccountId,Guid DecisionId,Guid MatchId,Guid AdjudicationId,string PolicyVersion);

// Authority verifies actual terminal/explicit-leave evidence, a canonical
// independently reviewed report or correction, an approved decision policy
// and full-human recovery play. This interface is absent in the default host;
// no automatic sanctions, client-provided facts or fabricated thresholds.
internal interface IRankedBehaviorAuthority
{
    Task<bool> VerifyBehaviorAsync(RankedBehaviorLedgerReceipt receipt,CancellationToken ct);
    Task<bool> VerifyDecisionAsync(RankedApprovedRecovery decision,CancellationToken ct);
    Task<bool> VerifyFullHumanCompletionAsync(RankedVerifiedRecoveryCompletion completion,CancellationToken ct);
}
internal sealed class RankedBehaviorModeration(string cs,IRankedBehaviorAuthority authority)
{
    internal async Task<RankedBehaviorWriteDecision> ApplyAsync(RankedBehaviorLedgerReceipt receipt,CancellationToken ct=default)=>
        await authority.VerifyBehaviorAsync(receipt,ct)?await new PostgresRankedBehaviorLedger(cs).ApplyAsync(receipt,ct):
            RankedBehaviorWriteDecision.Conflict;
    internal async Task<RankedRecoveryWrite> RestrictAsync(RankedApprovedRecovery decision,CancellationToken ct=default)=>
        await authority.VerifyDecisionAsync(decision,ct)?await new PostgresRankedRecoveryStore(cs).RegisterApprovedAsync(decision,ct):
            RankedRecoveryWrite.Conflict;
    internal async Task<RankedRecoveryWrite> CompleteAsync(RankedVerifiedRecoveryCompletion completion,CancellationToken ct=default)=>
        await authority.VerifyFullHumanCompletionAsync(completion,ct)?await new PostgresRankedRecoveryStore(cs).RecordApprovedCompletionAsync(
            completion.AccountId,completion.DecisionId,completion.MatchId,completion.AdjudicationId,completion.PolicyVersion,ct):
            RankedRecoveryWrite.Conflict;
}

// Recovery decisions written without a bound approved origin never enforce
// restrictions. Corrected origins release the gate, retaining all history.
internal static class RankedRecoveryGate
{
    internal static async Task<bool> IsRestrictedAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid[] accounts,DateTimeOffset now,CancellationToken ct=default)
    {
        await using var cmd=new NpgsqlCommand("""
            SELECT EXISTS(
                SELECT 1 FROM ranked_recovery_approved_bindings_v1 b JOIN ranked_recovery_decisions_v1 d USING(decision_id,account_id)
                WHERE b.account_id=ANY(@ids) AND d.begins_at<=@now AND d.ends_before>@now
                  AND NOT EXISTS(SELECT 1 FROM ranked_behavior_corrections_v1 x WHERE
                      (x.is_report,x.source_id,x.key_account_id)=(b.is_report,b.source_id,b.key_account_id))
                  AND (SELECT count(*) FROM ranked_recovery_completions_v1 f
                      WHERE f.decision_id=d.decision_id AND f.account_id=d.account_id AND f.completed_at<=@now)<d.required_completions)
            """,c,tx);
        cmd.Parameters.AddWithValue("ids",accounts);cmd.Parameters.AddWithValue("now",now.ToUniversalTime());
        return await cmd.ExecuteScalarAsync(ct) is true;
    }
}

internal sealed record RankedRecoveryOwn(RankedBehaviorAccountSummary? Behavior,RankedRecoveryView? Recovery,bool AppealRequested);
internal sealed class RankedRecoveryOwnStore(string cs)
{
    internal async Task<RankedRecoveryOwn> ReadAsync(Guid account,DateTimeOffset now,CancellationToken ct)
    {
        var summary=await new PostgresRankedBehaviorLedger(cs).ReadAuthorizedAccountAsync(account,ct);
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);
        Guid? decision=null;bool appealed=false;
        await using(var cmd=new NpgsqlCommand("""
            SELECT b.decision_id,EXISTS(SELECT 1 FROM ranked_recovery_appeals_v1 a WHERE a.decision_id=b.decision_id)
            FROM ranked_recovery_approved_bindings_v1 b JOIN ranked_recovery_decisions_v1 d USING(decision_id,account_id)
            WHERE b.account_id=@a AND d.begins_at<=@now ORDER BY d.begins_at DESC,d.decision_id LIMIT 1
            """,c))
        {
            cmd.Parameters.AddWithValue("a",account);cmd.Parameters.AddWithValue("now",now.ToUniversalTime());
            await using var r=await cmd.ExecuteReaderAsync(ct);
            if(await r.ReadAsync(ct)){decision=r.GetGuid(0);appealed=r.GetBoolean(1);}
        }
        var recovery=decision is Guid id?await new PostgresRankedRecoveryStore(cs).ReadAuthorizedAsync(account,id,now.ToUniversalTime(),ct):null;
        return new(summary,recovery,appealed);
    }
    internal async Task<RankedRecoveryWrite> AppealAsync(Guid account,Guid decision,Guid request,string reason,DateTimeOffset now,CancellationToken ct)
    {
        if(account==Guid.Empty||decision==Guid.Empty||request==Guid.Empty||reason is not("evidence" or "identity" or "other"))
            return RankedRecoveryWrite.Conflict;
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        await using(var add=new NpgsqlCommand("""
            INSERT INTO ranked_recovery_appeals_v1(decision_id,account_id,request_id,reason,requested_at)
            SELECT @d,@a,@r,@reason,@now FROM ranked_recovery_approved_bindings_v1
            WHERE decision_id=@d AND account_id=@a ON CONFLICT DO NOTHING
            """,c,tx))
        {
            Bind(add);
            add.Parameters.AddWithValue("now",now.ToUniversalTime());
            if(await add.ExecuteNonQueryAsync(ct)==1){await tx.CommitAsync(ct);return RankedRecoveryWrite.Appended;}
        }
        await using var read=new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM ranked_recovery_appeals_v1
            WHERE decision_id=@d AND account_id=@a AND request_id=@r AND reason=@reason)
            """,c,tx);Bind(read);
        return await read.ExecuteScalarAsync(ct) is true?RankedRecoveryWrite.AlreadyRecorded:RankedRecoveryWrite.Conflict;
        void Bind(NpgsqlCommand cmd)
        {
            cmd.Parameters.AddWithValue("d",decision);cmd.Parameters.AddWithValue("a",account);
            cmd.Parameters.AddWithValue("r",request);cmd.Parameters.AddWithValue("reason",reason);
        }
    }
}
