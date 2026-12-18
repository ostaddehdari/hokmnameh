using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

namespace Hokmnameh.Api;

internal sealed record RankedSettlementSeatEvidence(Guid AccountId,Guid WalletEvidenceId,RoyalAwardReviewReceipt Review);
internal sealed record RankedSettlementInput(RoyalAdjudicatedMatch Result,bool? BotEverControlledSeat,
    RankedRatingReceipt Rating,string CoinPolicy,long CoinAmount,long CoinDailyLimit,string RoyalPolicy,
    IReadOnlyList<RankedSettlementSeatEvidence> Evidence,string? VictoryPolicy=null,string? ParticipationPolicy=null);
internal enum RankedSettlementStatus { Committed, Replay, Conflict }
internal sealed record RankedSettlementOutcome(RankedSettlementStatus Status,int WalletPosts=0,int RoyalAwards=0,int RoyalVictories=0);

// Internal transaction adapter for an already authenticated adjudication authority.
// No DI registration, event ingestion, public mutation or production approval.
// Caller supplies a FINAL trusted result, existing season policy and committed
// review receipts. No wallet/royal inputs come from a player, and the adapter
// refuses any pre-existing partial legacy settlement rather than "repairing" it.
internal sealed class RankedSettlementCoordinator(string connectionString)
{
    internal async Task<RankedSettlementOutcome> ApplyAsync(RankedSettlementInput input,CancellationToken ct=default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if(input.Result is not { } result||input.Rating is null||input.Evidence is null||result.Seats is null||
            result.Mode!=RoyalMatchMode.Ranked||result.Status!=RoyalAdjudicationStatus.Final||
            result.MatchId==Guid.Empty||result.ResultId==Guid.Empty||result.StartedAt==default||
            result.StartedAt.Offset!=TimeSpan.Zero||result.AdjudicatedAt.Offset!=TimeSpan.Zero||
            result.StartedAt.Ticks%10!=0||result.AdjudicatedAt.Ticks%10!=0||result.AdjudicatedAt<=result.StartedAt||
            result.WinningTeam is <0 or >1||input.BotEverControlledSeat is null||
            !Valid(input.CoinPolicy)||!Valid(input.RoyalPolicy)||(input.VictoryPolicy!=null&&!Valid(input.VictoryPolicy))||(input.ParticipationPolicy!=null&&!Valid(input.ParticipationPolicy))||input.CoinAmount<=0||input.CoinDailyLimit<=0)
            return new(RankedSettlementStatus.Conflict);
        var seats=result.Seats.ToArray();
        var evidence=input.Evidence.ToArray();
        if(seats.Length!=4||seats.Any(s=>s is null||s.AccountId==Guid.Empty||!s.OriginalHuman||s.Team is <0 or >1)||
            seats.Select(s=>s.AccountId).Distinct().Count()!=4||seats.Count(s=>s.Team==0)!=2||
            evidence.Length!=4||evidence.Any(e=>e is null||e.AccountId==Guid.Empty||e.WalletEvidenceId==Guid.Empty||e.Review is null)||
            !seats.Select(s=>s.AccountId).ToHashSet().SetEquals(evidence.Select(e=>e.AccountId))||
            evidence.Select(e=>e.WalletEvidenceId).Distinct().Count()!=4||
            evidence.Select(e=>e.Review.EvidenceId).Distinct().Count()!=4||
            evidence.Any(e=>RoyalAwardReviewGate.Evaluate(e.AccountId,result,input.RoyalPolicy,e.Review)!=RoyalReviewGateStatus.Clear))
            return new(RankedSettlementStatus.Conflict);
        var rows=input.Rating.Rows;
        if(rows.Count!=4||!seats.Select(s=>s.AccountId).ToHashSet().SetEquals(rows.Select(r=>r.AccountId))||
            rows.Any(r=>r.MatchId!=result.MatchId||r.ResultId!=result.ResultId||
                r.SeasonId!=RankedSeasonPolicy.WindowContaining(result.StartedAt).Id||!Valid(r.PolicyVersion)))
            return new(RankedSettlementStatus.Conflict);
        result=result with {Seats=seats.OrderBy(s=>s.AccountId).ToArray()};
        evidence=evidence.OrderBy(e=>e.AccountId).ToArray();
        var digest=input.ParticipationPolicy!=null?
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {version="ranked-settlement-v3",result,input.BotEverControlledSeat,
                rating=rows.OrderBy(r=>r.AccountId).ToArray(),input.CoinPolicy,input.CoinAmount,input.CoinDailyLimit,input.RoyalPolicy,evidence,input.VictoryPolicy,input.ParticipationPolicy})):
            input.VictoryPolicy==null?
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {version="ranked-settlement-v1",result,input.BotEverControlledSeat,
                rating=rows.OrderBy(r=>r.AccountId).ToArray(),input.CoinPolicy,input.CoinAmount,input.CoinDailyLimit,input.RoyalPolicy,evidence})):
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {version="ranked-settlement-v2",result,input.BotEverControlledSeat,
                rating=rows.OrderBy(r=>r.AccountId).ToArray(),input.CoinPolicy,input.CoinAmount,input.CoinDailyLimit,input.RoyalPolicy,evidence,input.VictoryPolicy}));
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        try
        {
            // Match first: all legacy standalone store paths also respect this order.
            await using(var guard=new NpgsqlCommand("SELECT id FROM recorded_matches WHERE id=@m AND game_mode='ranked' FOR UPDATE",c,tx))
            {
                guard.Parameters.AddWithValue("m",result.MatchId);
                if(await guard.ExecuteScalarAsync(ct) is not Guid)return new(RankedSettlementStatus.Conflict);
            }
            if(!RankedTerminalProducer.MatchesResult(c,tx,result,input.ParticipationPolicy,input.BotEverControlledSeat,requirePolicy:true)||
                !await PostgresMatchSoftCoinBudget.MatchVerified(c,tx,result,ct)||
                input.ParticipationPolicy is { } participation&&!await RoyalParticipationStore.MatchesAsync(c,tx,result,participation,ct))
                return new(RankedSettlementStatus.Conflict);
            Guid? oldResult=null;byte[]? oldDigest=null;int oldWallet=0,oldRoyal=0,oldVictory=0;string? oldVictoryPolicy=null;
            await using(var prior=new NpgsqlCommand("""
                SELECT result_id,request_sha256,wallet_posts,royal_awards,royal_victories,victory_policy FROM ranked_settlement_batches_v1 WHERE match_id=@m
                """,c,tx))
            {
                prior.Parameters.AddWithValue("m",result.MatchId);
                await using var reader=await prior.ExecuteReaderAsync(ct);
                if(await reader.ReadAsync(ct))
                {oldResult=reader.GetGuid(0);oldDigest=reader.GetFieldValue<byte[]>(1);oldWallet=reader.GetInt32(2);oldRoyal=reader.GetInt32(3);oldVictory=reader.GetInt32(4);oldVictoryPolicy=reader.IsDBNull(5)?null:reader.GetString(5);}
            }
            if(oldResult.HasValue)
            {
                if(oldResult!=result.ResultId||oldVictoryPolicy!=input.VictoryPolicy||oldDigest==null||!CryptographicOperations.FixedTimeEquals(oldDigest,digest)||
                    await PostgresRankedRatingStore.ApplyInTransactionAsync(c,tx,input.Rating,ct)!=RankedRatingWriteDecision.AlreadyRecorded||
                    !await ChildrenAgree(c,tx,result.MatchId,result.ResultId,oldWallet,oldRoyal,oldVictory,oldVictoryPolicy,ct))
                    return new(RankedSettlementStatus.Conflict);
                return new(RankedSettlementStatus.Replay,oldWallet,oldRoyal,oldVictory);
            }
            // Refuse earlier partial/standalone results. An authorized migration
            // or manual reviewed repair is a separate operation, not a retry.
            if(!await ChildrenAgree(c,tx,result.MatchId,result.ResultId,0,0,0,null,ct)||
                await PostgresRankedRatingStore.ApplyInTransactionAsync(c,tx,input.Rating,ct)!=RankedRatingWriteDecision.InsertWholeBatch)
                return new(RankedSettlementStatus.Conflict);
            if(input.VictoryPolicy is { } approved&&!PostgresRoyalVictoryLedger.PolicyPublished(c,tx,approved,result.StartedAt))return new(RankedSettlementStatus.Conflict);
            int wallet=0,royal=0,victories=0;
            var coin=new LuckyCardMatchEvidence(result,input.BotEverControlledSeat);
            foreach(var e in evidence)
            {
                var plan=await PostgresMatchSoftCoinBudget.ApplyInTransactionAsync(c,tx,e.AccountId,coin,e.WalletEvidenceId,
                    input.CoinPolicy,input.CoinAmount,input.CoinDailyLimit,ct,coordinated:true);
                if(plan.Decision==MatchSoftCoinDecision.Applied)wallet++;
                else if(plan.Decision is not(MatchSoftCoinDecision.NotEligible or MatchSoftCoinDecision.CapReached))
                    return new(RankedSettlementStatus.Conflict);
            }
            foreach(var e in evidence)
            {
                var plan=RoyalAwardLedger.ApplyCommittedReviewedInTransaction(c,tx,e.AccountId,result,input.RoyalPolicy,e.Review);
                if(plan.Review!=RoyalReviewGateStatus.Clear||plan.AwardOutcome is not { } award)return new(RankedSettlementStatus.Conflict);
                if(award.Status==RoyalAwardStatus.Proposed)royal++;
                else if(award.Status is not(RoyalAwardStatus.NotEligible or RoyalAwardStatus.NoFocus or RoyalAwardStatus.AlreadyComplete))
                    return new(RankedSettlementStatus.Conflict);
                // A match that awarded a piece cannot also award a victory to
                // that account. Bot-substitution and unapproved policy never
                // generate a victory. Ownership and review are checked under
                // the same account/match locks as the cross-domain batch.
                if(input.VictoryPolicy is { } victory&&input.BotEverControlledSeat==false&&
                    award.Status is RoyalAwardStatus.NoFocus or RoyalAwardStatus.AlreadyComplete)
                {
                    var outcome=PostgresRoyalVictoryLedger.RecordInTransaction(c,tx,e.AccountId,result,input.RoyalPolicy,e.Review,victory,true);
                    if(outcome==RoyalVictoryDecision.Recorded)victories++;
                    else if(outcome is not(RoyalVictoryDecision.Incomplete or RoyalVictoryDecision.NotEligible))
                        return new(RankedSettlementStatus.Conflict);
                }
            }
            if(!await ChildrenAgree(c,tx,result.MatchId,result.ResultId,wallet,royal,victories,input.VictoryPolicy,ct))return new(RankedSettlementStatus.Conflict);
            await using(var insert=new NpgsqlCommand("""
                INSERT INTO ranked_settlement_batches_v1(match_id,result_id,request_sha256,wallet_posts,royal_awards,royal_victories,victory_policy)
                VALUES(@m,@r,@digest,@wallet,@royal,@victories,@policy)
                """,c,tx))
            {
                insert.Parameters.AddWithValue("m",result.MatchId);insert.Parameters.AddWithValue("r",result.ResultId);
                insert.Parameters.AddWithValue("digest",digest);insert.Parameters.AddWithValue("wallet",wallet);
                insert.Parameters.AddWithValue("royal",royal);insert.Parameters.AddWithValue("victories",victories);
                insert.Parameters.Add("policy",NpgsqlTypes.NpgsqlDbType.Text).Value=(object?)input.VictoryPolicy??DBNull.Value;
                if(await insert.ExecuteNonQueryAsync(ct)!=1)return new(RankedSettlementStatus.Conflict);
            }
            await PostgresRankedIntegrityStore.RecordSettlementAsync(c,tx,result,input.BotEverControlledSeat==false,ct);
            if(!await RetireCompletedReservation(c,tx,result.MatchId,ct))return new(RankedSettlementStatus.Conflict);
            await tx.CommitAsync(ct);
            return new(RankedSettlementStatus.Committed,wallet,royal,victories);
        }
        catch(PostgresException e) when(e.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.CheckViolation or
            PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure)
        {return new(RankedSettlementStatus.Conflict);}
    }

    // Leave immutable start, Ready and allocation history intact. Only
    // successful atomic settlement releases the four active claims; no refund
    // or cancellation path can reuse the completed reservation.
    private static async Task<bool> RetireCompletedReservation(NpgsqlConnection c,NpgsqlTransaction tx,Guid match,CancellationToken ct)
    {
        Guid candidate,reservation;
        await using(var find=new NpgsqlCommand("SELECT candidate_id,reservation_id FROM ranked_match_starts_v1 WHERE match_id=@m",c,tx))
        {
            find.Parameters.AddWithValue("m",match);await using var r=await find.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct))return true; // historical synthetic receipts only
            candidate=r.GetGuid(0);reservation=r.GetGuid(1);
        }
        int expectedTickets;
        await using(var count=new NpgsqlCommand("""
            SELECT count(DISTINCT queue_ticket_id) FROM ranked_session_allocation_seats_v1 WHERE candidate_id=@c
            """,c,tx))
        {
            count.Parameters.AddWithValue("c",candidate);
            if(await count.ExecuteScalarAsync(ct) is not long n||n is <2 or >4)return false;
            expectedTickets=(int)n;
        }
        await using(var update=new NpgsqlCommand("""
            UPDATE ranked_queue_tickets_v1 t SET state='completed'
            WHERE t.state='reserved' AND t.reservation_id=@r
              AND t.ticket_id IN(SELECT queue_ticket_id FROM ranked_session_allocation_seats_v1 WHERE candidate_id=@c)
            """,c,tx))
        {
            update.Parameters.AddWithValue("r",reservation);update.Parameters.AddWithValue("c",candidate);
            if(await update.ExecuteNonQueryAsync(ct)!=expectedTickets)return false;
        }
        await using(var drop=new NpgsqlCommand("""
            DELETE FROM ranked_queue_claims_v1 q USING ranked_session_allocation_seats_v1 s
            WHERE s.candidate_id=@c AND q.account_id=s.account_id AND q.ticket_id=s.queue_ticket_id
            """,c,tx))
        {
            drop.Parameters.AddWithValue("c",candidate);if(await drop.ExecuteNonQueryAsync(ct)!=4)return false;
        }
        await using(var release=new NpgsqlCommand("DELETE FROM ranked_active_allocation_claims_v1 WHERE candidate_id=@c",c,tx))
        {
            release.Parameters.AddWithValue("c",candidate);return await release.ExecuteNonQueryAsync(ct)==4;
        }
    }
    private static bool Valid(string? value)=>!string.IsNullOrWhiteSpace(value)&&value.Length<=128;
    private static async Task<bool> ChildrenAgree(NpgsqlConnection c,NpgsqlTransaction tx,Guid match,Guid result,int wallet,int royal,int victories,string? policy,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT
              (SELECT count(*) FROM match_soft_coin_budget_v1 WHERE match_id=@m),
              (SELECT count(*) FROM match_soft_coin_budget_v1 b JOIN wallet_ledger_v1 w
                ON w.evidence_id=b.ledger_evidence_id AND NOT w.is_compensation AND w.account_id=b.account_id
                AND w.currency=@soft AND w.delta=b.amount WHERE b.match_id=@m AND b.result_id=@r),
              (SELECT count(*) FROM royal_piece_awards_v1 WHERE match_id=@m),
              (SELECT count(*) FROM royal_piece_awards_v1 a JOIN royal_player_pieces_v1 p USING(match_id,account_id)
                JOIN royal_award_outbox_v1 o ON o.match_id=a.match_id AND o.account_id=a.account_id AND o.kind='piece-awarded'
                WHERE a.match_id=@m AND a.result_id=@r AND a.collection_id=p.collection_id
                AND a.collection_revision=p.collection_revision AND a.piece_id=p.piece_id),
              (SELECT count(*) FROM royal_victory_records_v1 WHERE match_id=@m),
              (SELECT count(*) FROM royal_victory_records_v1 v WHERE v.match_id=@m AND v.result_id=@r AND v.policy_revision=@policy
                  AND NOT EXISTS(SELECT 1 FROM royal_piece_awards_v1 a WHERE a.match_id=v.match_id AND a.account_id=v.account_id))
            """,c,tx);
        q.Parameters.AddWithValue("m",match);q.Parameters.AddWithValue("r",result);q.Parameters.AddWithValue("soft",(short)WalletCurrency.Soft);
        q.Parameters.Add("policy",NpgsqlTypes.NpgsqlDbType.Text).Value=(object?)policy??DBNull.Value;
        await using var r=await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)&&r.GetInt64(0)==wallet&&r.GetInt64(1)==wallet&&r.GetInt64(2)==royal&&
            r.GetInt64(3)==royal&&r.GetInt64(4)==victories&&r.GetInt64(5)==victories;
    }
}
