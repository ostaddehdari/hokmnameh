using System.Security.Cryptography;
using System.Text.Json;
using Hokmnameh.Core;
using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

internal sealed record RankedTerminalFacts(Guid MatchId,DateTimeOffset StartedAt,DateTimeOffset EndedAt,int WinningTeam,
    long AuditSequence,string AuditChecksum,RoyalParticipationSeat[] Seats,bool BotEverControlledSeat);
internal sealed record RankedFinalPermit(Guid ApprovalEvidenceId,string ParticipationPolicy,DateTimeOffset AdjudicatedAt);
internal sealed record RankedMatchAdjudicated(RoyalAdjudicatedMatch Result,string ParticipationPolicy,bool BotEverControlledSeat,
    Guid ApprovalEvidenceId,long AuditSequence,string AuditChecksum)
{
    public string Event=>"RankedMatchAdjudicated";
}
internal interface IRankedFinalAdjudicationAuthority
{
    // Independent adjudication / integrity review must approve this exact
    // terminal event hash, outcome and derived participation. Pending or void -> null.
    Task<RankedFinalPermit?> ApproveAsync(RankedTerminalFacts facts,CancellationToken ct);
}
internal sealed class RankedTerminalProducer(string cs,PostgresMatchStore store,IRankedFinalAdjudicationAuthority authority)
{
    internal async Task<RankedMatchAdjudicated?> FinalizeAsync(Guid match,CancellationToken ct=default)
    {
        if(match==Guid.Empty||!store.IsRankedWorker)return null;
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        try
        {
            DateTimeOffset started;long seq;string commitment;string checksum;bool alreadyEnded;
            // Same lock order as Append and settlement: match first; checkpoint
            // and event-chain reads cannot race a durable command under this lock.
            await using(var guard=new NpgsqlCommand("""
                SELECT m.started_at,m.audit_sequence,s.first_commitment,encode(h.last_hash,'hex'),m.ended_at IS NOT NULL
                FROM recorded_matches m JOIN ranked_match_starts_v1 s ON s.match_id=m.id AND s.started_at=m.started_at
                JOIN match_room_checkpoints_v1 cp ON cp.match_id=m.id AND cp.state_version=m.audit_sequence
                JOIN match_event_chain_heads_v1 h ON h.match_id=m.id AND h.state_version=m.audit_sequence
                WHERE m.id=@m AND m.game_mode='ranked' AND cp.game_mode='ranked' AND cp.pending_round IS NULL
                  AND h.origin_sequence=0 AND m.audit_sequence>0 AND cp.requires_cut
                FOR UPDATE OF m
                """,c,tx))
            {
                guard.Parameters.AddWithValue("m",match);await using var row=await guard.ExecuteReaderAsync(ct);
                if(!await row.ReadAsync(ct))return null;
                started=row.GetFieldValue<DateTimeOffset>(0);seq=row.GetInt64(1);commitment=row.GetString(2);
                checksum=row.GetString(3);alreadyEnded=row.GetBoolean(4);
            }
            if(alreadyEnded)return Read(c,tx,match,out _);
            var accounts=new List<Guid>(4);
            await using(var roster=new NpgsqlCommand("""
                SELECT p.account_id,p.seat
                FROM match_participants p JOIN ranked_match_starts_v1 s ON s.match_id=p.match_id
                JOIN ranked_session_allocation_seats_v1 a ON a.candidate_id=s.candidate_id AND a.account_id=p.account_id AND a.seat=p.seat
                WHERE p.match_id=@m ORDER BY p.seat
                """,c,tx))
            {
                roster.Parameters.AddWithValue("m",match);await using var row=await roster.ExecuteReaderAsync(ct);
                while(await row.ReadAsync(ct))
                {
                    if(row.GetInt16(1)!=accounts.Count)return null;accounts.Add(row.GetGuid(0));
                }
            }
            if(accounts.Count!=4||accounts.Distinct().Count()!=4)return null;
            using var bundle=store.LoadRankedTerminalReplay(c,tx,match);
            if(bundle.AuditSequence!=seq||bundle.Rounds.Count==0||bundle.Rounds[0].Commitment!=commitment||
                bundle.Events[^1].Kind!="round-closed"||bundle.Events.Any(e=>e.Timestamp<started))return null;
            var check=MatchReplay.VerifyAudit(bundle);
            if(!check.Verified||!check.AllRoundsClosed||check.Sequence!=seq)return null;
            var replay=MatchReplay.Rebuild(bundle);
            if(replay.Game.Phase!=GamePhase.Finished||replay.Game.WinnerTeam is <0 or >1)return null;
            var ended=bundle.Events[^1].Timestamp;
            if(ended<=started||bundle.Events.Any(e=>e.Timestamp>ended))return null;
            // Every actual choice is one eligible action: cut, trump, and card.
            // E04 staged provenance identifies the fallback cutter through its
            // verified upcoming hakem (trump actor). No legacy unbound choices.
            var human=new int[4];var eligible=new int[4];var left=new bool[4];bool bot=false;
            string? cut=null;int cutter=-1;int roundChoices=0;
            void Choice(int seat,bool manual)
            {eligible[seat]++;if(manual)human[seat]++;else bot=true;}
            foreach(var e in bundle.Events)
            {
                switch(e.Kind)
                {
                    case "cut-selected":case "cut-fallback":
                        if(cut!=null)return null;cut=e.Kind;cutter=e.ActorSeat;break;
                    case "trump-staged":case "trump-staged-fallback":
                        if(cut==null)return null;
                        var expected=(e.ActorSeat+3)%4;
                        if(cut=="cut-selected"&&cutter!=expected)return null;
                        Choice(expected,cut=="cut-selected");Choice(e.ActorSeat,e.Kind=="trump-staged");cut=null;roundChoices++;break;
                    case "trump-selected":case "trump-fallback":return null;
                    case "card-played":case "card-auto-played":Choice(e.ActorSeat,e.Kind=="card-played");break;
                    case "seat-abandoned":left[e.ActorSeat]=true;bot=true;break;
                }
            }
            if(cut!=null||roundChoices!=bundle.Rounds.Count||eligible.Any(n=>n<=0))return null;
            var seats=accounts.Select((a,i)=>new RoyalParticipationSeat(a,human[i],eligible[i],left[i])).ToArray();
            var facts=new RankedTerminalFacts(match,started,ended,replay.Game.WinnerTeam,seq,checksum,seats.ToArray(),bot);
            var permit=await authority.ApproveAsync(facts,ct);
            if(permit==null||permit.ApprovalEvidenceId==Guid.Empty||string.IsNullOrWhiteSpace(permit.ParticipationPolicy)||
                permit.ParticipationPolicy.Length>128||permit.AdjudicatedAt.Offset!=TimeSpan.Zero||permit.AdjudicatedAt.Ticks%10!=0||
                permit.AdjudicatedAt<ended)return null;
            int bps;
            await using(var policy=new NpgsqlCommand("""
                SELECT minimum_basis_points FROM royal_participation_policies_v1
                WHERE version=@v AND approved_at<=@started AND @adjudicated<=now()
                """,c,tx))
            {
                policy.Parameters.AddWithValue("v",permit.ParticipationPolicy);policy.Parameters.AddWithValue("started",started);
                policy.Parameters.AddWithValue("adjudicated",permit.AdjudicatedAt);
                if(await policy.ExecuteScalarAsync(ct) is not int value)return null;bps=value;
            }
            var result=new RoyalAdjudicatedMatch(match,Guid.NewGuid(),RoyalMatchMode.Ranked,RoyalAdjudicationStatus.Final,started,
                permit.AdjudicatedAt,replay.Game.WinnerTeam,seats.Select((s,i)=>new RoyalResultSeat(s.AccountId,i%2,true,
                    RoyalParticipationStore.Qualifies(s,bps),s.DeliberateLeave)).OrderBy(s=>s.AccountId).ToArray());
            var receipt=new RankedMatchAdjudicated(result,permit.ParticipationPolicy,bot,permit.ApprovalEvidenceId,seq,checksum);
            await using(var finish=new NpgsqlCommand("""
                UPDATE recorded_matches SET ended_at=@ended,winning_team=@winner,audit_checksum=@checksum
                WHERE id=@m AND ended_at IS NULL AND audit_sequence=@seq
                """,c,tx))
            {
                finish.Parameters.AddWithValue("m",match);finish.Parameters.AddWithValue("ended",ended);
                finish.Parameters.AddWithValue("winner",(short)result.WinningTeam);finish.Parameters.AddWithValue("seq",seq);
                finish.Parameters.AddWithValue("checksum",checksum);if(await finish.ExecuteNonQueryAsync(ct)!=1)return null;
            }
            var proof=new RoyalParticipationProof(match,result.ResultId,Guid.NewGuid(),permit.ParticipationPolicy,seq,checksum,seats);
            if(await RoyalParticipationStore.RecordVerifiedInTransactionAsync(c,tx,proof,ct)!=RoyalPublicationDecision.InsertRevision)return null;
            await using(var add=new NpgsqlCommand("""
                INSERT INTO ranked_match_adjudications_v1(match_id,result_id,approval_evidence_id,participation_policy,audit_sequence,audit_checksum,body,body_sha256)
                VALUES(@m,@result,@approval,@policy,@seq,@checksum,@body,@hash)
                """,c,tx))
            {
                var json=JsonSerializer.SerializeToUtf8Bytes(receipt);
                add.Parameters.AddWithValue("m",match);add.Parameters.AddWithValue("result",result.ResultId);
                add.Parameters.AddWithValue("approval",permit.ApprovalEvidenceId);add.Parameters.AddWithValue("policy",permit.ParticipationPolicy);
                add.Parameters.AddWithValue("seq",seq);add.Parameters.AddWithValue("checksum",checksum);
                add.Parameters.Add("body",NpgsqlDbType.Jsonb).Value=System.Text.Encoding.UTF8.GetString(json);
                add.Parameters.AddWithValue("hash",SHA256.HashData(json));if(await add.ExecuteNonQueryAsync(ct)!=1)return null;
            }
            await tx.CommitAsync(ct);return receipt;
        }
        catch(Exception e) when(e is GameRuleException or CryptographicException or InvalidOperationException or OverflowException)
        {return null;}
        catch(PostgresException e) when(e.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.CheckViolation or
            PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure)
        {return null;}
    }
    // Legacy synthetic fixtures have no committed start. For real started rank
    // a trusted persisted adjudication is mandatory, even for standalone awards.
    internal static bool MatchesResult(NpgsqlConnection c,NpgsqlTransaction tx,RoyalAdjudicatedMatch result,
        string? policy=null,bool? bot=null,bool requirePolicy=false)
    {
        var prior=Read(c,tx,result.MatchId,out bool started);
        if(!started)return true;if(prior==null||requirePolicy&&policy==null||
            policy!=null&&prior.ParticipationPolicy!=policy||bot.HasValue&&prior.BotEverControlledSeat!=bot.Value)return false;
        var expected=prior.Result with{Seats=prior.Result.Seats.OrderBy(s=>s.AccountId).ToArray()};
        var actual=result with{Seats=result.Seats.OrderBy(s=>s.AccountId).ToArray()};
        return JsonSerializer.Serialize(expected)==JsonSerializer.Serialize(actual);
    }
    // Shadow/offline analysis cannot use the legacy fixture bypass.
    internal static RankedMatchAdjudicated? ReadForShadow(NpgsqlConnection c,NpgsqlTransaction tx,Guid match)
        =>match==Guid.Empty?null:Read(c,tx,match,out _);
    private static RankedMatchAdjudicated? Read(NpgsqlConnection c,NpgsqlTransaction tx,Guid match,out bool started)
    {
        using var cmd=new NpgsqlCommand("""
            SELECT a.body::text,a.body_sha256,a.result_id,a.approval_evidence_id,a.participation_policy,a.audit_sequence,a.audit_checksum
            FROM ranked_match_starts_v1 s JOIN recorded_matches m ON m.id=s.match_id
            LEFT JOIN ranked_match_adjudications_v1 a ON a.match_id=s.match_id AND a.audit_sequence=m.audit_sequence AND a.audit_checksum=m.audit_checksum
            WHERE s.match_id=@m
            """,c,tx);cmd.Parameters.AddWithValue("m",match);
        using var r=cmd.ExecuteReader();started=r.Read();
        if(!started||r.IsDBNull(0))return null;
        try
        {
            var value=JsonSerializer.Deserialize<RankedMatchAdjudicated>(r.GetString(0));
            if(value==null||value.Result==null||value.Result.Seats==null||value.Result.MatchId!=match||value.Result.ResultId!=r.GetGuid(2)||value.ApprovalEvidenceId!=r.GetGuid(3)||
                value.ParticipationPolicy!=r.GetString(4)||value.AuditSequence!=r.GetInt64(5)||value.AuditChecksum!=r.GetString(6)||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)),r.GetFieldValue<byte[]>(1)))return null;
            return value;
        }
        catch(JsonException){return null;}
    }
}
