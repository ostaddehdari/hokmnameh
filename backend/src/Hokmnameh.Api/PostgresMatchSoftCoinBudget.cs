using Npgsql;

namespace Hokmnameh.Api;

// Trusted adjudication and versioned, pre-authorized game-unit policy only.
// Zero default grant: no practice/LAN/private/sponsor/bot-assisted payout.
internal sealed class PostgresMatchSoftCoinBudget(string connectionString)
{
    private sealed record Stored(MatchSoftCoinPosting Posting,Guid Evidence,string Policy,long Limit);

    public async Task<MatchSoftCoinPlan> ApplyAsync(Guid account,LuckyCardMatchEvidence evidence,Guid ledgerEvidence,
        string policyVersion,long authorizedAmount,long authorizedDailyLimit,CancellationToken ct=default)
    {
        var qualified=LuckyCardChargeEligibility.Evaluate(account,evidence);
        if(qualified is null) return new(MatchSoftCoinDecision.NotEligible);
        if(ledgerEvidence==Guid.Empty||string.IsNullOrWhiteSpace(policyVersion)||policyVersion.Length>128||
            authorizedAmount<=0||authorizedDailyLimit<=0||qualified.AdjudicatedAt.Ticks%10!=0)
            return new(MatchSoftCoinDecision.Conflict);
        var day=DateOnly.FromDateTime(qualified.AdjudicatedAt.UtcDateTime);
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        try
        {
            // Account-scoped serialization covers every UTC day and canonical match
            // together, including conflicting replay with a changed adjudication time.
            await using(var l=new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key,0))",c,tx))
            {
                l.Parameters.AddWithValue("key",$"match-soft-budget-v1:{account:N}");await l.ExecuteNonQueryAsync(ct);
            }
            if(!RankedTerminalProducer.MatchesResult(c,tx,evidence.Result,bot:evidence.BotEverControlledSeat)||!await MatchVerified(c,tx,evidence.Result,ct)) return new(MatchSoftCoinDecision.Conflict);
            var history=new List<Stored>();
            await using(var read=new NpgsqlCommand("""
                SELECT match_id,result_id,adjudicated_at,amount,ledger_evidence_id,policy_version,daily_limit
                FROM match_soft_coin_budget_v1 WHERE account_id=@account AND (day_utc=@day OR match_id=@match)
                """,c,tx))
            {
                read.Parameters.AddWithValue("account",account);read.Parameters.AddWithValue("day",day);
                read.Parameters.AddWithValue("match",qualified.Key.MatchId);
                await using var r=await read.ExecuteReaderAsync(ct);
                while(await r.ReadAsync(ct)) history.Add(new(new(account,r.GetGuid(0),r.GetGuid(1),r.GetFieldValue<DateTimeOffset>(2),r.GetInt64(3)),
                    r.GetGuid(4),r.GetString(5),r.GetInt64(6)));
            }
            if(history.Any(x=>DateOnly.FromDateTime(x.Posting.AdjudicatedAt.UtcDateTime)==day&&
                (x.Policy!=policyVersion||x.Limit!=authorizedDailyLimit))) return new(MatchSoftCoinDecision.Conflict);
            var forDay=history.Where(x=>DateOnly.FromDateTime(x.Posting.AdjudicatedAt.UtcDateTime)==day).Select(x=>x.Posting).ToArray();
            var forMatch=history.Where(x=>x.Posting.MatchId==qualified.Key.MatchId).ToArray();
            var plan=MatchSoftCoinBudget.Plan(account,evidence,authorizedAmount,authorizedDailyLimit,forDay,forMatch.Select(x=>x.Posting).ToArray());
            if(plan.Decision==MatchSoftCoinDecision.AlreadyRecorded)
                return forMatch.Length==1&&forMatch[0].Evidence==ledgerEvidence&&forMatch[0].Policy==policyVersion&&forMatch[0].Limit==authorizedDailyLimit
                    ?plan:new(MatchSoftCoinDecision.Conflict);
            if(plan.Decision!=MatchSoftCoinDecision.Proposed||plan.Posting is not { } grant) return plan;
            var receipt=WalletLedgerReceipt.FromAuthorizedGrant(ledgerEvidence,account,WalletCurrency.Soft,grant.Amount,policyVersion);
            var wallet=await PostgresWalletLedger.AppendInTransactionAsync(c,tx,receipt,ct);
            if(wallet.Decision!=WalletLedgerWriteDecision.Append) return new(MatchSoftCoinDecision.Conflict);
            await using(var write=new NpgsqlCommand("""
                INSERT INTO match_soft_coin_budget_v1(account_id,match_id,result_id,adjudicated_at,day_utc,
                  amount,daily_limit,policy_version,ledger_evidence_id)
                VALUES(@account,@match,@result,@at,@day,@amount,@limit,@policy,@evidence)
                """,c,tx))
            {
                write.Parameters.AddWithValue("account",account);write.Parameters.AddWithValue("match",grant.MatchId);
                write.Parameters.AddWithValue("result",grant.ResultId);write.Parameters.AddWithValue("at",grant.AdjudicatedAt);
                write.Parameters.AddWithValue("day",day);write.Parameters.AddWithValue("amount",grant.Amount);
                write.Parameters.AddWithValue("limit",authorizedDailyLimit);write.Parameters.AddWithValue("policy",policyVersion);
                write.Parameters.AddWithValue("evidence",ledgerEvidence);
                if(await write.ExecuteNonQueryAsync(ct)!=1) return new(MatchSoftCoinDecision.Conflict);
            }
            await tx.CommitAsync(ct);return new(MatchSoftCoinDecision.Applied,grant);
        }
        catch(PostgresException e) when(e.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation)
        {return new(MatchSoftCoinDecision.Conflict);}
    }

    internal static async Task<bool> MatchVerified(NpgsqlConnection c,NpgsqlTransaction tx,RoyalAdjudicatedMatch match,CancellationToken ct)
    {
        var gameMode=match.Mode==RoyalMatchMode.Ranked?"ranked":"free";
        await using(var guard=new NpgsqlCommand("""
            SELECT started_at,ended_at,winning_team FROM recorded_matches
            WHERE id=@match AND game_mode=@mode AND ended_at IS NOT NULL AND audit_checksum IS NOT NULL AND winning_team IS NOT NULL AND @adjudicated<=now()
            FOR SHARE
            """,c,tx))
        {
            guard.Parameters.AddWithValue("match",match.MatchId);guard.Parameters.AddWithValue("mode",gameMode);
            guard.Parameters.AddWithValue("adjudicated",match.AdjudicatedAt);
            await using var r=await guard.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct)||r.GetFieldValue<DateTimeOffset>(0)!=match.StartedAt||
                r.GetFieldValue<DateTimeOffset>(1)>match.AdjudicatedAt||r.GetInt16(2)!=match.WinningTeam) return false;
        }
        await using(var roster=new NpgsqlCommand("""
            SELECT account_id,seat FROM match_participants WHERE match_id=@match FOR SHARE
            """,c,tx))
        {
            roster.Parameters.AddWithValue("match",match.MatchId);await using var r=await roster.ExecuteReaderAsync(ct);
            int count=0;var seen=new HashSet<Guid>();
            while(await r.ReadAsync(ct))
            {
                if(r.IsDBNull(0)) return false;
                Guid account=r.GetGuid(0);int team=r.GetInt16(1)%2;
                if(!seen.Add(account)||!match.Seats.Any(s=>s.AccountId==account&&s.Team==team)) return false;
                count++;
            }
            return count==4;
        }
    }
}
