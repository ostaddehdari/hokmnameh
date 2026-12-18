using Hokmnameh.Api;
using Npgsql;

internal static class RankedBehaviorPostgresSmoke
{
    internal static async Task RunAsync(string connectionString,Action<bool,string> assert)
    {
        var cs=new NpgsqlConnectionStringBuilder(connectionString);
        if(cs.Database!="hokmnameh_ci" || (cs.Host!="127.0.0.1" && cs.Host!="localhost"))
        {
            Console.WriteLine("NOT EXECUTED: behavior fixture requires disposable loopback hokmnameh_ci DB.");
            return;
        }
        var match=Guid.NewGuid();var player=Guid.NewGuid();var other=Guid.NewGuid();
        var result=Guid.NewGuid();var reviewer=Guid.NewGuid();var caseId=Guid.NewGuid();
        await using var c=new NpgsqlConnection(connectionString);
        await c.OpenAsync();
        async Task Exec(string sql,params (string Name,object Value)[] values)
        {
            await using var cmd=new NpgsqlCommand(sql,c);
            foreach(var value in values)cmd.Parameters.AddWithValue(value.Name,value.Value);
            await cmd.ExecuteNonQueryAsync();
        }
        foreach(var account in new[]{player,other})
            await Exec("INSERT INTO accounts(id) VALUES(@id)",("id",account));
        await Exec("""
            INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at,ended_at,winning_team,audit_checksum)
            VALUES(@id,'iranian-hokm-classic-v1','ranked',now()-interval '5 minutes',now(),0,'synthetic-fixture')
            """,("id",match));
        await Exec("INSERT INTO match_participants(match_id,account_id,seat) VALUES(@match,@a,0),(@match,@b,1)",
            ("match",match),("a",player),("b",other));
        var ledger=new PostgresRankedBehaviorLedger(connectionString);
        var leave=RankedBehaviorLedgerReceipt.FromAdjudicatedMatch("ranked",match,player,0,result,30,10,false);
        var attempts=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>ledger.ApplyAsync(leave)));
        assert(attempts.Count(x=>x==RankedBehaviorWriteDecision.AppendOrigin)==1 &&
            attempts.Count(x=>x==RankedBehaviorWriteDecision.AlreadyRecorded)==3,"four concurrent behavior receipts append one origin");
        var changed=RankedBehaviorLedgerReceipt.FromAdjudicatedMatch("ranked",match,player,0,Guid.NewGuid(),30,null,true);
        assert(await ledger.ApplyAsync(changed)==RankedBehaviorWriteDecision.Conflict,"renamed result cannot change fact");
        var correction=RankedBehaviorLedgerReceipt.FromHumanCorrection(leave.Original,reviewer,Guid.NewGuid(),
            RankedBehaviorCorrectionReason.ReviewOverturned);
        var corrections=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>ledger.ApplyAsync(correction)));
        assert(corrections.Count(x=>x==RankedBehaviorWriteDecision.AppendCorrection)==1 &&
            corrections.Count(x=>x==RankedBehaviorWriteDecision.AlreadyRecorded)==3,"four concurrent human corrections append one correction");
        assert(await ledger.ApplyAsync(leave)==RankedBehaviorWriteDecision.AlreadyRecorded,"exact origin retry after correction stays no-op");
        var report=RankedBehaviorLedgerReceipt.FromVerifiedReport("ranked",match,player,0,caseId,Guid.NewGuid(),reviewer);
        assert(await ledger.ApplyAsync(report)==RankedBehaviorWriteDecision.AppendOrigin,"canonical verified report appended");
        var reassigned=RankedBehaviorLedgerReceipt.FromVerifiedReport("ranked",match,other,1,caseId,Guid.NewGuid(),reviewer);
        assert(await ledger.ApplyAsync(reassigned)==RankedBehaviorWriteDecision.Conflict,"same report key cannot change subject");
        var summary=await ledger.ReadAuthorizedAccountAsync(player);
        assert(summary is { ExplicitLeaves:0, VerifiedReports:1, CorrectedOrigins:1 },"correction removes effect without deleting origin");
        var otherSummary=await ledger.ReadAuthorizedAccountAsync(other);
        assert(otherSummary is { ExplicitLeaves:0,VerifiedReports:0,CorrectedOrigins:0 },"other-account report not exposed");
    }
}
