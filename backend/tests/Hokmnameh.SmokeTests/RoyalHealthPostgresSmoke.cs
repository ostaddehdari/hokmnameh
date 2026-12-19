using Hokmnameh.Api;
using Npgsql;

internal static class RoyalHealthPostgresSmoke
{
    private sealed class Authority:IRoyalHealthEvidenceAuthority
    {
        internal HashSet<RoyalHealthFact> Approved=[];
        public Task<bool> VerifyAsync(RoyalHealthFact fact,CancellationToken ct)=>Task.FromResult(Approved.Contains(fact));
    }
    internal static async Task<RoyalHealthWindow> RunAsync(string cs,Action<bool,string> assert)
    {
        var first=DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-9);var window=new RoyalHealthWindow(first,first.AddDays(1));
        var at=new DateTimeOffset(first.ToDateTime(new TimeOnly(9,0),DateTimeKind.Utc));
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync();
        async Task Exec(string sql,params (string Name,object Value)[] args)
        {
            await using var cmd=new NpgsqlCommand(sql,c);
            foreach(var (name,value) in args)cmd.Parameters.AddWithValue(name,value);
            await cmd.ExecuteNonQueryAsync();
        }
        var user=Guid.NewGuid();var reviewer=Guid.NewGuid();await Exec("INSERT INTO accounts(id) VALUES(@a)",("a",user));
        var matches=new[]{Guid.NewGuid(),Guid.NewGuid()};
        var claims=new[]{"fixture-health-a","fixture-health-b"};
        for(int i=0;i<2;i++)
        {
            var m=matches[i];var result=Guid.NewGuid();var collection=claims[i];
            await Exec("""
                INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at,ended_at,winning_team,audit_checksum)
                VALUES(@m,'iranian-hokm-classic-v1','ranked',@start,@end,0,'synthetic-health-fixture');
                INSERT INTO royal_award_results_v1(match_id,result_id,adjudicated_at,evidence_fingerprint)
                VALUES(@m,@result,@end,@hash);
                INSERT INTO royal_piece_awards_v1(match_id,account_id,result_id,collection_id,collection_revision,piece_id,focus_version,created_at)
                VALUES(@m,@a,@result,@collection,'1','fixture-piece',1,@end);
                INSERT INTO royal_completions_v1(account_id,collection_id,collection_revision,completed_at)
                VALUES(@a,@collection,'1',@end);
                INSERT INTO royal_entitlements_v1(account_id,collection_id,collection_revision,reward_id,reward_revision,reward_kind,asset_key,entitled_at)
                VALUES(@a,@collection,'1',@collection,'1',4,'fixture_frame',@end);
                INSERT INTO royal_claims_v1(account_id,collection_id,collection_revision,first_request_id,requested_at)
                VALUES(@a,@collection,'1',@request,@end);
                INSERT INTO royal_grant_outbox_v1(account_id,collection_id,collection_revision,reward_id,reward_revision,enqueued_at)
                VALUES(@a,@collection,'1',@collection,'1',@end);
                """,("a",user),("m",m),("result",result),("hash",new byte[32]),("collection",collection),
                ("start",at.AddMinutes(-5)),("end",at),("request",Guid.NewGuid()));
        }
        await Exec("""
            INSERT INTO royal_cosmetic_inventory_v1(account_id,reward_id,reward_revision,reward_kind,asset_key,granted_at)
            VALUES(@a,@collection,'1',4,'fixture_frame',@time);
            INSERT INTO royal_grant_settlements_v1(account_id,collection_id,collection_revision,reward_id,reward_revision,settled_at)
            VALUES(@a,@collection,'1',@collection,'1',@time)
            """,("a",user),("collection",claims[0]),("time",at.AddMinutes(15)));
        // No independent review or consented receipt: unknown stays unknown.
        var empty=await RoyalHealthReadStore.ReadAsync(cs,window);
        assert(empty is {Counts.PiecesAwarded:2,Counts.Claims:2,Counts.ClaimsSettled:1,AwardAccuracy:null,ReviewHoldRate:null,NotificationAnnoyanceRate:null}
            &&empty.ClaimCompletionRate==0.5,"cohort counts are real, missing review or consent is not reported as zero");
        var authority=new Authority();var store=new RoyalHealthEvidenceStore(cs,authority);const string source="synthetic-health-authority-v1";
        var review1=new RoyalAwardHealthFact(Guid.NewGuid(),at.AddHours(1),source,matches[0],user,reviewer,true);
        var review2=new RoyalAwardHealthFact(Guid.NewGuid(),at.AddHours(2),source,matches[1],user,reviewer,false);
        var claim1=new RoyalClaimHealthFact(Guid.NewGuid(),at.AddHours(1),source,new(user,claims[0],"1"),reviewer,false);
        var claim2=new RoyalClaimHealthFact(Guid.NewGuid(),at.AddHours(2),source,new(user,claims[1],"1"),reviewer,true);
        var notices=Enumerable.Range(0,3).Select(_=>new RoyalNoticeDeliveryFact(Guid.NewGuid(),at,source,Guid.NewGuid())).ToArray();
        var feedback1=new RoyalNoticeFeedbackFact(Guid.NewGuid(),at.AddHours(1),source,notices[0].EvidenceId,false);
        var feedback2=new RoyalNoticeFeedbackFact(Guid.NewGuid(),at.AddHours(2),source,notices[1].EvidenceId,true);
        var later=new RoyalNoticeFeedbackFact(Guid.NewGuid(),at.AddDays(1),source,notices[2].EvidenceId,true);
        assert(await store.RecordAsync(review1)==RoyalHealthFactWrite.Unavailable&&
            await store.RecordAsync(notices[0])==RoyalHealthFactWrite.Unavailable,"no trusted review or consented delivery receipt, no write");
        foreach(RoyalHealthFact f in new RoyalHealthFact[]{review1,review2,claim1,claim2,feedback1,feedback2,later}.Concat(notices))
            authority.Approved.Add(f);
        // Feedback cannot predate its delivery or assert an unknown delivery.
        assert(await store.RecordAsync(feedback1)==RoyalHealthFactWrite.Conflict,"orphan feedback cannot be recorded");
        var race=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>store.RecordAsync(review1)));
        assert(race.Count(x=>x==RoyalHealthFactWrite.Appended)==1&&race.Count(x=>x==RoyalHealthFactWrite.Replay)==3,
            "one independent review receipt under concurrent retries");
        var changed=review1 with{Accurate=false};authority.Approved.Add(changed);
        assert(await store.RecordAsync(changed)==RoyalHealthFactWrite.Conflict,"cannot rewrite an independent review");
        foreach(RoyalHealthFact f in new RoyalHealthFact[]{review2,claim1,claim2}.Concat(notices).Concat(new RoyalHealthFact[]{feedback1,feedback2,later}))
            assert(await store.RecordAsync(f)==RoyalHealthFactWrite.Appended,"approved canonical evidence appended");
        var own=review2 with{EvidenceId=Guid.NewGuid(),ReviewerId=user};authority.Approved.Add(own);
        assert(await store.RecordAsync(own)==RoyalHealthFactWrite.Unavailable,"self review rejected");
        var noConsent=new RoyalNoticeDeliveryFact(Guid.NewGuid(),at,source,Guid.Empty);authority.Approved.Add(noConsent);
        assert(await store.RecordAsync(noConsent)==RoyalHealthFactWrite.Unavailable,"missing consent receipt rejected even by permissive test authority");
        var second=feedback1 with{EvidenceId=Guid.NewGuid(),Annoyed=true};authority.Approved.Add(second);
        assert(await store.RecordAsync(second)==RoyalHealthFactWrite.Conflict,"one response per consented delivery");
        var report=await RoyalHealthReadStore.ReadAsync(cs,window);
        assert(report is{AwardAccuracy:0.5,ClaimCompletionRate:0.5,ReviewHoldRate:0.5,
            Notifications.ConsentedDeliveries:3,Notifications.FeedbackResponses:2,NotificationAnnoyanceRate:0.5}&&
            report.NotificationFeedbackCoverage==2.0/3,"exact four health rates, feedback coverage and closed-day cutoff use durable receipts");
        Console.WriteLine("PASS: S12-W06-T04 durable reviewed/consented health cohorts, replay, unknown denominators and closed-day cutoff");
        return window;
    }
}
