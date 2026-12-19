using System.Text.Json;
using Npgsql;

namespace Hokmnameh.Api;

internal enum RankedCaseOperation:short { Clarify,Close,Appeal,AcceptAppeal,DeclineAppeal }
internal sealed record RankedCaseCommand(Guid RequestId,Guid Actor,int ExpectedRevision,RankedCaseOperation Operation);
internal sealed record RankedCaseApply(bool Recorded,bool Replay,int? Revision);
internal sealed record RankedStaffCase(RankedIntegrityReviewView View,RankedReviewBatch Evidence);

// Authority must bind subject/reviewer identity before invoking the store. No
// punishment, rating change, wallet mutation, or admission flag is written.
internal sealed class PostgresRankedIntegrityStore(string connectionString)
{
    internal static async Task RecordSettlementAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        RoyalAdjudicatedMatch result,bool eligible,CancellationToken ct)
    {
        var a=result.Seats.Where(s=>s.Team==0).OrderBy(s=>s.AccountId).ToArray();
        var b=result.Seats.Where(s=>s.Team==1).OrderBy(s=>s.AccountId).ToArray();
        await using var cmd=new NpgsqlCommand("""
            INSERT INTO ranked_integrity_match_receipts_v1(match_id,result_id,finished_at,team0_first,team0_second,
              team1_first,team1_second,winning_team,eligible)
            VALUES(@m,@r,@at,@a,@b,@c,@d,@w,@eligible)
            """,c,tx);
        cmd.Parameters.AddWithValue("m",result.MatchId);cmd.Parameters.AddWithValue("r",result.ResultId);
        cmd.Parameters.AddWithValue("at",result.AdjudicatedAt);cmd.Parameters.AddWithValue("a",a[0].AccountId);
        cmd.Parameters.AddWithValue("b",a[1].AccountId);cmd.Parameters.AddWithValue("c",b[0].AccountId);
        cmd.Parameters.AddWithValue("d",b[1].AccountId);cmd.Parameters.AddWithValue("w",(short)result.WinningTeam);
        cmd.Parameters.AddWithValue("eligible",eligible);
        if(await cmd.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Settlement review evidence not recorded.");
    }

    internal async Task<Guid?> EvaluateAndOpenAsync(Guid caseId,Guid subject,RankedIntegrityReview policy,
        DateTimeOffset end,CancellationToken ct=default)
    {
        if(caseId==Guid.Empty||subject==Guid.Empty||end.Offset!=TimeSpan.Zero||end.Ticks%10!=0||end< DateTimeOffset.MinValue+policy.Window)
            throw new ArgumentException("Invalid review scope.");
        var start=end-policy.Window;var matches=new List<RankedReviewMatch>();var declines=new List<RankedReviewDecline>();
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
        await using(var cmd=new NpgsqlCommand("""
            SELECT match_id,result_id,finished_at,team0_first,team0_second,team1_first,team1_second,winning_team
            FROM ranked_integrity_match_receipts_v1
            WHERE eligible AND finished_at>=@start AND finished_at<=@end
              AND @subject IN(team0_first,team0_second,team1_first,team1_second)
            ORDER BY finished_at,match_id LIMIT @limit
            """,c,tx))
        {
            Scope(cmd);await using var r=await cmd.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))matches.Add(new(r.GetGuid(0),r.GetGuid(1),r.GetFieldValue<DateTimeOffset>(2),
                r.GetGuid(3),r.GetGuid(4),r.GetGuid(5),r.GetGuid(6),r.GetInt16(7)));
        }
        await using(var cmd=new NpgsqlCommand("""
            SELECT reservation_id,revision,account_id,ticket_id,receipt_id,answered_at
            FROM ranked_ready_answers_v1 WHERE decision=1 AND account_id=@subject AND answered_at>=@start AND answered_at<=@end
            ORDER BY answered_at,reservation_id LIMIT @limit
            """,c,tx))
        {
            Scope(cmd);await using var r=await cmd.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))declines.Add(new(r.GetGuid(0),new(r.GetInt32(1),r.GetGuid(2),r.GetGuid(3),
                r.GetGuid(4),RankedReadyDecision.Decline,r.GetFieldValue<DateTimeOffset>(5))));
        }
        // Evaluator rejects an oversized window rather than silently sampling evidence.
        var batch=policy.Evaluate(subject,end,matches,declines);
        if(batch.Signals.Count==0){await tx.CommitAsync(ct);return null;}
        var json=JsonSerializer.Serialize(batch);
        await using(var cmd=new NpgsqlCommand("""
            INSERT INTO ranked_integrity_cases_v1(case_id,subject_id,policy_version,window_start,window_end,evidence)
              VALUES(@case,@subject,@policy,@start,@end,@evidence::jsonb) ON CONFLICT DO NOTHING
            """,c,tx))
        {
            cmd.Parameters.AddWithValue("case",caseId);cmd.Parameters.AddWithValue("subject",subject);
            cmd.Parameters.AddWithValue("policy",batch.PolicyVersion);cmd.Parameters.AddWithValue("start",start);
            cmd.Parameters.AddWithValue("end",end);cmd.Parameters.AddWithValue("evidence",json);
            if(await cmd.ExecuteNonQueryAsync(ct)==1){await tx.CommitAsync(ct);return caseId;}
        }
        await using var existing=new NpgsqlCommand("""
            SELECT case_id FROM ranked_integrity_cases_v1 WHERE subject_id=@subject AND policy_version=@policy
              AND window_start=@start AND window_end=@end AND evidence=@evidence::jsonb
            """,c,tx);
        existing.Parameters.AddWithValue("subject",subject);existing.Parameters.AddWithValue("policy",batch.PolicyVersion);
        existing.Parameters.AddWithValue("start",start);existing.Parameters.AddWithValue("end",end);existing.Parameters.AddWithValue("evidence",json);
        var value=await existing.ExecuteScalarAsync(ct);await tx.CommitAsync(ct);return value is Guid id?id:null;
        void Scope(NpgsqlCommand cmd)
        {cmd.Parameters.AddWithValue("subject",subject);cmd.Parameters.AddWithValue("start",start);cmd.Parameters.AddWithValue("end",end);
            cmd.Parameters.AddWithValue("limit",RankedIntegrityReview.MaximumReceipts+1);}
    }

    private sealed record Journal(int Revision,RankedCaseCommand Command);
    private sealed record Loaded(RankedIntegrityCase Case,RankedReviewBatch Batch,List<Journal> Events);
    private static async Task<Loaded?> LoadAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid caseId,CancellationToken ct)
    {
        RankedReviewBatch batch;int revision;
        await using(var cmd=new NpgsqlCommand("SELECT evidence::text,revision FROM ranked_integrity_cases_v1 WHERE case_id=@case FOR UPDATE",c,tx))
        {
            cmd.Parameters.AddWithValue("case",caseId);await using var row=await cmd.ExecuteReaderAsync(ct);
            if(!await row.ReadAsync(ct))return null;
            batch=JsonSerializer.Deserialize<RankedReviewBatch>(row.GetString(0))??throw new InvalidOperationException("Corrupt case receipt.");
            revision=row.GetInt32(1);
        }
        var model=RankedIntegrityCase.Open(caseId,batch);var events=new List<Journal>();
        await using(var cmd=new NpgsqlCommand("""
            SELECT revision,request_id,actor_id,operation FROM ranked_integrity_case_events_v1
            WHERE case_id=@case ORDER BY revision
            """,c,tx))
        {
            cmd.Parameters.AddWithValue("case",caseId);await using var r=await cmd.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))
            {
                int v=r.GetInt32(0);if(v!=model.Revision+1)throw new InvalidOperationException("Corrupt review journal.");
                var command=new RankedCaseCommand(r.GetGuid(1),r.GetGuid(2),v-1,(RankedCaseOperation)r.GetInt16(3));
                model=Transition(model,command);events.Add(new(v,command));
            }
        }
        if(model.Revision!=revision)throw new InvalidOperationException("Corrupt case revision.");
        return new(model,batch,events);
    }
    private static RankedIntegrityCase Transition(RankedIntegrityCase model,RankedCaseCommand command)=>command.Operation switch
    {
        RankedCaseOperation.Clarify=>model.Review(command.Actor,command.ExpectedRevision,true),
        RankedCaseOperation.Close=>model.Review(command.Actor,command.ExpectedRevision,false),
        RankedCaseOperation.Appeal=>model.Appeal(command.Actor,command.RequestId,command.ExpectedRevision),
        RankedCaseOperation.AcceptAppeal=>model.ResolveAppeal(command.Actor,command.ExpectedRevision,true),
        RankedCaseOperation.DeclineAppeal=>model.ResolveAppeal(command.Actor,command.ExpectedRevision,false),
        _=>throw new InvalidOperationException("Invalid review operation.")
    };
    internal async Task<RankedIntegrityReviewView?> ReadOwnAsync(Guid caseId,Guid actor,CancellationToken ct=default)
    {
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        var loaded=await LoadAsync(c,tx,caseId,ct);var view=loaded?.Case.ReadOwn(actor);await tx.CommitAsync(ct);return view;
    }
    internal async Task<RankedStaffCase?> ReadStaffAsync(Guid caseId,Guid actor,CancellationToken ct=default)
    {
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        var loaded=await LoadAsync(c,tx,caseId,ct);await tx.CommitAsync(ct);
        if(loaded==null||actor==Guid.Empty||actor==loaded.Batch.Subject)return null;
        return new(loaded.Case.ReadOwn(loaded.Batch.Subject)!,loaded.Batch);
    }
    internal async Task<RankedCaseApply> ApplyAsync(Guid caseId,RankedCaseCommand command,bool staffAuthorized,CancellationToken ct=default)
    {
        if(command.Actor==Guid.Empty||command.RequestId==Guid.Empty||command.ExpectedRevision<0||
            !Enum.IsDefined(command.Operation)||(command.Operation!=RankedCaseOperation.Appeal&&!staffAuthorized))return new(false,false,null);
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        var loaded=await LoadAsync(c,tx,caseId,ct);
        if(loaded==null||(command.Operation==RankedCaseOperation.Appeal?command.Actor!=loaded.Batch.Subject:command.Actor==loaded.Batch.Subject))
            return new(false,false,null);
        var prior=loaded.Events.SingleOrDefault(e=>e.Command.RequestId==command.RequestId);
        if(prior!=null){await tx.CommitAsync(ct);return prior.Command==command?new(true,true,loaded.Case.Revision):new(false,false,null);}
        RankedIntegrityCase next;
        try{next=Transition(loaded.Case,command);}catch(InvalidOperationException){return new(false,false,null);}
        if(next.Revision!=loaded.Case.Revision+1)return new(false,false,null);
        await using(var append=new NpgsqlCommand("""
            INSERT INTO ranked_integrity_case_events_v1(case_id,revision,request_id,actor_id,operation)
            VALUES(@case,@revision,@request,@actor,@operation)
            """,c,tx))
        {
            append.Parameters.AddWithValue("case",caseId);append.Parameters.AddWithValue("revision",next.Revision);
            append.Parameters.AddWithValue("request",command.RequestId);append.Parameters.AddWithValue("actor",command.Actor);
            append.Parameters.AddWithValue("operation",(short)command.Operation);
            if(await append.ExecuteNonQueryAsync(ct)!=1)return new(false,false,null);
        }
        await using(var update=new NpgsqlCommand("UPDATE ranked_integrity_cases_v1 SET revision=@next WHERE case_id=@case AND revision=@old",c,tx))
        {
            update.Parameters.AddWithValue("next",next.Revision);update.Parameters.AddWithValue("case",caseId);update.Parameters.AddWithValue("old",loaded.Case.Revision);
            if(await update.ExecuteNonQueryAsync(ct)!=1)return new(false,false,null);
        }
        await tx.CommitAsync(ct);return new(true,false,next.Revision);
    }
}
