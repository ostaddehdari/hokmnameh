using Hokmnameh.Api;
using Npgsql;

internal static class RoyalLedgerPostgresSmoke
{
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var parsed=new NpgsqlConnectionStringBuilder(cs);
        if(parsed.Database!="hokmnameh_ci"||(parsed.Host!="localhost"&&parsed.Host!="127.0.0.1"))
        {Console.WriteLine("NOT EXECUTED: royal ledger fixture requires disposable loopback hokmnameh_ci.");return;}
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var players=Enumerable.Range(0,4).Select(_=>Guid.NewGuid()).ToArray();var account=players[0];
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync();
        async Task Exec(string sql,params (string Name,object Value)[] values)
        {
            await using var cmd=new NpgsqlCommand(sql,c);
            foreach(var v in values)cmd.Parameters.AddWithValue(v.Name,v.Value);
            await cmd.ExecuteNonQueryAsync();
        }
        foreach(var p in players) await Exec("INSERT INTO accounts(id) VALUES(@account)",("account",p));
        async Task<LuckyCardMatchEvidence> Game(string mode,RoyalMatchMode classification)
        {
            var id=Guid.NewGuid();var begin=now.AddMinutes(-10);
            await Exec("""
                INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at,ended_at,winning_team,audit_checksum)
                VALUES(@id,'iranian-hokm-classic-v1',@mode,@begin,@end,0,'synthetic-fixture')
                """,("id",id),("mode",mode),("begin",begin),("end",now.AddMinutes(-1)));
            for(short i=0;i<4;i++)
                await Exec("INSERT INTO match_participants(match_id,account_id,seat) VALUES(@id,@account,@seat)",("id",id),("account",players[i]),("seat",i));
            return new(new(id,Guid.NewGuid(),classification,RoyalAdjudicationStatus.Final,begin,now,0,
                players.Select((p,i)=>new RoyalResultSeat(p,i%2,true,true,false)).ToArray()),false);
        }
        const string policy="fixture-review-v1";
        var ledger=new RoyalAwardLedger(cs);
        var rewards=new RoyalRewardLedger(cs,(_,_,_)=>false);
        var collection=new RoyalPublishedCollection("CROWN_GOLD_01","fixture-v1",["base","jewel"],new("fixture-story","1"),new("fixture-frame","1"));
        var newer=new RoyalPublishedCollection("CROWN_GOLD_01","fixture-v2",["base","jewel"],new("fixture-story","2"),new("fixture-frame","2"));
        var cosmetic=new RoyalCosmeticDefinition(collection.CosmeticReward,RoyalCosmeticKind.Frame,"fixture_frame");
        var cosmetic2=new RoyalCosmeticDefinition(newer.CosmeticReward,RoyalCosmeticKind.Frame,"fixture_frame_two");
        RoyalFocusAtStart Focus(Guid player,RoyalAdjudicatedMatch m,RoyalPublishedCollection d)=>new(m.MatchId,player,d.Collection.CollectionId,d.Collection.Revision,1,m.StartedAt);
        RoyalAwardReviewReceipt Review(Guid player,RoyalAdjudicatedMatch m)=>new(Guid.NewGuid(),m.MatchId,m.ResultId,player,policy,RoyalReviewSignal.None,RoyalReviewDisposition.Cleared,m.AdjudicatedAt);
        RoyalReviewedAward Apply(Guid player,RoyalAdjudicatedMatch m,RoyalPublishedCollection d)=>ledger.ApplyReviewed(player,m,Focus(player,m,d),d,policy,Review(player,m));
        var casual=(await Game("free",RoyalMatchMode.Casual)).Result;
        assert(Apply(account,casual,collection).Review==RoyalReviewGateStatus.Ineligible,"free win not eligible");
        var practice=(await Game("practice",RoyalMatchMode.Practice)).Result;
        assert(Apply(account,practice,collection).Review==RoyalReviewGateStatus.Ineligible,"practice not eligible");
        var match=(await Game("ranked",RoyalMatchMode.Ranked)).Result;
        assert(ledger.ApplyReviewed(account,match,Focus(account,match,collection),collection,policy,null).Review==RoyalReviewGateStatus.AwaitingReview,
            "missing review cannot award");
        assert(Apply(players[1],match,collection).AwardOutcome?.Status==RoyalAwardStatus.NotEligible,"losing player no piece");
        var incorrect=match with {Seats=match.Seats.Select((s,i)=>i==0?s with {ParticipationApproved=false}:s).ToArray()};
        assert(Apply(account,incorrect,collection).AwardOutcome?.Status==RoyalAwardStatus.NotEligible,"failed participation not eligible");
        var missingAudit=(await Game("ranked",RoyalMatchMode.Ranked)).Result;
        await Exec("UPDATE recorded_matches SET audit_checksum=NULL WHERE id=@id",("id",missingAudit.MatchId));
        assert(Apply(account,missingAudit,collection).AwardOutcome?.Status==RoyalAwardStatus.Conflict,"no terminal audit blocks award");
        var attempts=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Task.Run(()=>Apply(account,match,collection))));
        assert(attempts.Count(x=>x.AwardOutcome?.NewlyCommitted==true)==1&&attempts.Count(x=>x.AwardOutcome?.Status==RoyalAwardStatus.Replay)==3,
            "four concurrent devices award exactly one piece");
        assert(Apply(account,match,newer).AwardOutcome?.Status==RoyalAwardStatus.Conflict&&
            Apply(account,match with {ResultId=Guid.NewGuid()},collection).AwardOutcome?.Status==RoyalAwardStatus.Conflict,
            "replaying same win with changed season revision or result fails closed");
        assert(rewards.RecordCompletion(account,collection,cosmetic)==RoyalCompletionStatus.Incomplete,"incomplete collection cannot create entitlement");
        var m2=(await Game("ranked",RoyalMatchMode.Ranked)).Result;var m3=(await Game("ranked",RoyalMatchMode.Ranked)).Result;
        var pair=await Task.WhenAll(Task.Run(()=>Apply(account,m2,collection)),Task.Run(()=>Apply(account,m3,collection)));
        assert(pair.Count(x=>x.AwardOutcome?.NewlyCommitted==true)==1&&pair.Count(x=>x.AwardOutcome?.Status==RoyalAwardStatus.AlreadyComplete)==1,
            "parallel wins allocate last distinct piece only");
        assert(rewards.RecordCompletion(account,collection,cosmetic)==RoyalCompletionStatus.Proposed&&
            rewards.RecordCompletion(account,collection,cosmetic)==RoyalCompletionStatus.Replay,"completion is idempotent");
        // Completion committed before an outbox acknowledgement models the
        // durable crash boundary. The consumer resolves the exact revision.
        var consumer=new RoyalAwardCompletionConsumer(cs,rewards,(id,rev)=>id==collection.Collection.CollectionId&&rev==collection.Collection.Revision?new(collection,cosmetic):null);
        var notification=consumer.ReadPending(200).First(n=>n.AccountId==account);
        var unavailableConsumer=new RoyalAwardCompletionConsumer(cs,rewards,(_,_)=>null);
        assert(unavailableConsumer.Process(notification)==RoyalAwardConsumption.Pending&&
            consumer.Process(notification)==RoyalAwardConsumption.Acknowledged&&consumer.Process(notification)==RoyalAwardConsumption.Replay,
            "award completion outbox recovers missing resolver and replay after completion commit");
        var request=Guid.NewGuid();var req2=Guid.NewGuid();
        assert(rewards.RequestClaim(players[1],collection,cosmetic,request)==RoyalClaimStatus.Unavailable,"account switch cannot use another player's entitlement");
        var claims=await Task.WhenAll(Task.Run(()=>rewards.RequestClaim(account,collection,cosmetic,request)),
            Task.Run(()=>rewards.RequestClaim(account,collection,cosmetic,req2)));
        assert(claims.All(x=>x==RoyalClaimStatus.Pending)&&rewards.RequestClaim(account,newer,cosmetic2,request)==RoyalClaimStatus.Conflict,
            "multiple devices share one pending grant and cannot reuse request for another season revision");
        var pending=rewards.ReadPending(200).Single(x=>x.Key.AccountId==account);
        var held=new RoyalRewardLedger(cs,(_,_,_)=>null);
        assert(held.Deliver(pending,collection,cosmetic)==RoyalReconciliationStatus.Held,"unknown review holds delivery");
        var deliver=await Task.WhenAll(Task.Run(()=>rewards.Deliver(pending,collection,cosmetic)),
            Task.Run(()=>rewards.Deliver(pending,collection,cosmetic)));
        assert(deliver.Count(x=>x==RoyalReconciliationStatus.Settled)==1&&deliver.Count(x=>x==RoyalReconciliationStatus.AlreadySettled)==1&&
            rewards.RequestClaim(account,collection,cosmetic,request)==RoyalClaimStatus.Claimed,"worker retries settle only once");
        var currentSeason=(await Game("ranked",RoyalMatchMode.Ranked)).Result;
        assert(Apply(account,currentSeason,newer).AwardOutcome?.NewlyCommitted==true&&
            rewards.RecordCompletion(account,newer,cosmetic2)==RoyalCompletionStatus.Incomplete,
            "new season revision starts separate ownership and completion");
        using var verify=new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM royal_player_pieces_v1 WHERE account_id=@a AND collection_revision='fixture-v1' AND compensation_id IS NULL),
                   (SELECT count(*) FROM royal_player_pieces_v1 WHERE account_id=@a AND collection_revision='fixture-v2' AND compensation_id IS NULL),
                   (SELECT count(*) FROM royal_cosmetic_inventory_v1 WHERE account_id=@a),
                   (SELECT count(*) FROM royal_cosmetic_inventory_v1 WHERE account_id=@b)
            """,c);
        verify.Parameters.AddWithValue("a",account);verify.Parameters.AddWithValue("b",players[1]);
        using var rows=verify.ExecuteReader();assert(rows.Read()&&rows.GetInt64(0)==2&&rows.GetInt64(1)==1&&rows.GetInt64(2)==1&&rows.GetInt64(3)==0,
            "durable ownership separated by revision and account; one cosmetic only");
    }
}
