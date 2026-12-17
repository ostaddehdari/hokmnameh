using Npgsql;

namespace Hokmnameh.Api;

// Internal trust boundary: the caller must independently verify terminal evidence,
// report case and reviewer authority. This storage never sanctions or admits a player.
internal sealed class PostgresRankedBehaviorLedger(string connectionString)
{
    private const string SelectRows = """
        SELECT o.is_report,o.source_id,o.key_account_id,o.match_id,o.account_id,o.seat,o.fact,o.evidence_id,
               o.terminal_sequence,o.leave_sequence,o.reviewer_id,c.reviewer_id,c.decision_id,c.reason
        FROM ranked_behavior_origins_v1 o LEFT JOIN ranked_behavior_corrections_v1 c
          USING(is_report,source_id,key_account_id)
        """;

    public async Task<RankedBehaviorWriteDecision> ApplyAsync(RankedBehaviorLedgerReceipt receipt, CancellationToken ct=default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var original=receipt.Original;
        var key=original.Key;
        await using var c=new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        try
        {
            // Lock the canonical key across processes; report keys exclude subject.
            // Hash collisions only serialize extra work, never change identity.
            await using(var lockCmd=new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key,0))",c,tx))
            {
                lockCmd.Parameters.AddWithValue("key",$"ranked-behavior-v1:{key.IsReport}:{key.SourceId:N}:{key.AccountId:N}");
                await lockCmd.ExecuteNonQueryAsync(ct);
            }
            await using(var guard=new NpgsqlCommand("""
                SELECT m.id FROM recorded_matches m JOIN match_participants p ON p.match_id=m.id
                WHERE m.id=@match AND m.game_mode='ranked' AND m.ended_at IS NOT NULL
                  AND m.audit_checksum IS NOT NULL AND p.seat=@seat AND p.account_id=@account
                FOR SHARE OF m,p
                """,c,tx))
            {
                guard.Parameters.AddWithValue("match",original.MatchId);
                guard.Parameters.AddWithValue("seat",original.Seat);
                guard.Parameters.AddWithValue("account",original.AccountId);
                if(await guard.ExecuteScalarAsync(ct) is null) return RankedBehaviorWriteDecision.Conflict;
            }
            (List<RankedBehaviorOrigin> origins,List<RankedBehaviorCorrection> corrections) history;
            await using(var cmd=new NpgsqlCommand(SelectRows+
                " WHERE o.is_report=@report AND o.source_id=@source AND o.key_account_id=@keyaccount",c,tx))
            {
                BindKey(cmd,key);
                history=await ReadAsync(cmd,ct);
            }
            var decision=receipt.CompareCommittedHistory(history.origins,history.corrections);
            if(decision==RankedBehaviorWriteDecision.AppendOrigin)
            {
                await using var cmd=new NpgsqlCommand("""
                    INSERT INTO ranked_behavior_origins_v1(is_report,source_id,key_account_id,match_id,account_id,seat,
                      fact,evidence_id,terminal_sequence,leave_sequence,reviewer_id)
                    VALUES(@report,@source,@keyaccount,@match,@account,@seat,@fact,@evidence,@terminal,@leave,@reviewer)
                    """,c,tx);
                BindKey(cmd,key);
                cmd.Parameters.AddWithValue("match",original.MatchId);
                cmd.Parameters.AddWithValue("account",original.AccountId);
                cmd.Parameters.AddWithValue("seat",original.Seat);
                cmd.Parameters.AddWithValue("fact",(int)original.Fact);
                cmd.Parameters.AddWithValue("evidence",original.EvidenceId);
                cmd.Parameters.Add("terminal",NpgsqlTypes.NpgsqlDbType.Bigint).Value=(object?)original.TerminalSequence??DBNull.Value;
                cmd.Parameters.Add("leave",NpgsqlTypes.NpgsqlDbType.Bigint).Value=(object?)original.ExplicitLeaveSequence??DBNull.Value;
                cmd.Parameters.Add("reviewer",NpgsqlTypes.NpgsqlDbType.Uuid).Value=(object?)original.ReviewerId??DBNull.Value;
                if(await cmd.ExecuteNonQueryAsync(ct)!=1) throw new InvalidOperationException("Expected one behavior origin");
            }
            else if(decision==RankedBehaviorWriteDecision.AppendCorrection)
            {
                var correction=receipt.Correction??throw new InvalidOperationException("Missing correction");
                await using var cmd=new NpgsqlCommand("""
                    INSERT INTO ranked_behavior_corrections_v1(is_report,source_id,key_account_id,reviewer_id,decision_id,reason)
                    VALUES(@report,@source,@keyaccount,@reviewer,@decision,@reason)
                    """,c,tx);
                BindKey(cmd,key);
                cmd.Parameters.AddWithValue("reviewer",correction.ReviewerId);
                cmd.Parameters.AddWithValue("decision",correction.DecisionId);
                cmd.Parameters.AddWithValue("reason",(int)correction.Reason);
                if(await cmd.ExecuteNonQueryAsync(ct)!=1) throw new InvalidOperationException("Expected one correction");
            }
            else return decision;
            await tx.CommitAsync(ct);
            return decision;
        }
        catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.UniqueViolation)
        { return RankedBehaviorWriteDecision.Conflict; }
    }

    // Only an already authenticated caller can supply the authorized account.
    // Query yields origin and correction in one database snapshot; no external API.
    public async Task<RankedBehaviorAccountSummary?> ReadAuthorizedAccountAsync(Guid account,CancellationToken ct=default)
    {
        if(account==Guid.Empty) return null;
        await using var c=new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand(SelectRows+" WHERE o.account_id=@account",c);
        cmd.Parameters.AddWithValue("account",account);
        var history=await ReadAsync(cmd,ct);
        return RankedBehaviorLedgerReceipt.ProjectCommittedAccount(account,history.origins,history.corrections);
    }

    private static void BindKey(NpgsqlCommand cmd,RankedBehaviorLedgerKey key)
    {
        cmd.Parameters.AddWithValue("report",key.IsReport);
        cmd.Parameters.AddWithValue("source",key.SourceId);
        cmd.Parameters.AddWithValue("keyaccount",key.AccountId);
    }

    private static async Task<(List<RankedBehaviorOrigin> origins,List<RankedBehaviorCorrection> corrections)>
        ReadAsync(NpgsqlCommand cmd,CancellationToken ct)
    {
        var origins=new List<RankedBehaviorOrigin>();var corrections=new List<RankedBehaviorCorrection>();
        await using var r=await cmd.ExecuteReaderAsync(ct);
        while(await r.ReadAsync(ct))
        {
            var origin=new RankedBehaviorOrigin(new(r.GetBoolean(0),r.GetGuid(1),r.GetGuid(2)),
                r.GetGuid(3),r.GetGuid(4),r.GetInt32(5),(RankedBehaviorFact)r.GetInt32(6),r.GetGuid(7),
                r.IsDBNull(8)?null:r.GetInt64(8),r.IsDBNull(9)?null:r.GetInt64(9),r.IsDBNull(10)?null:r.GetGuid(10));
            origins.Add(origin);
            if(!r.IsDBNull(11))
                corrections.Add(new(origin,r.GetGuid(11),r.GetGuid(12),(RankedBehaviorCorrectionReason)r.GetInt32(13)));
        }
        return(origins,corrections);
    }
}
