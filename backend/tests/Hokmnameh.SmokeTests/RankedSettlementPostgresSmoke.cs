using Hokmnameh.Api;
using Npgsql;

internal static class RankedSettlementPostgresSmoke
{
    internal static async Task RunAsync(string cs,RoyalContentRevision published,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        var now=DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var season=RankedSeasonPolicy.WindowContaining(now);
        // Same current synthetic season policy used by the club settlement fixture.
        const string ratingPolicy="synthetic-club-rating-v1",coinPolicy="fixture-settlement-coin-v1",royalPolicy="fixture-settlement-review-v1";
        var accounts=Enumerable.Range(0,4).Select(_=>Guid.NewGuid()).ToArray();
        using var db=new NpgsqlConnection(cs);db.Open();
        void Exec(string sql,params (string Name,object Value)[] values)
        {
            using var q=new NpgsqlCommand(sql,db);foreach(var v in values)q.Parameters.AddWithValue(v.Name,v.Value);
            q.ExecuteNonQuery();
        }
        Exec("INSERT INTO ranked_rating_seasons_v1(season_id,starts_at,ends_before,policy_version) VALUES(@s,@at,@end,@policy) ON CONFLICT DO NOTHING",
            ("s",season.Id),("at",season.StartsAt),("end",season.EndsBefore),("policy",ratingPolicy));
        var registry=new PostgresRoyalRegistry(cs);
        for(int i=0;i<4;i++)
        {
            Exec("INSERT INTO accounts(id) VALUES(@a)",("a",accounts[i]));
            Exec("INSERT INTO ranked_rating_ladders_v1(season_id,account_id,cups) VALUES(@s,@a,100)",("s",season.Id),("a",accounts[i]));
            if(i%2==0)assert(registry.Select(accounts[i],0,published).Status==RoyalFocusStatus.Proposed,"synthetic winner focus selected");
        }
        async Task<RankedSettlementInput> Result(int before,int after,bool snapshot,bool bot)
        {
            var match=Guid.NewGuid();var started=DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using(var tx=db.BeginTransaction())
            {
                using(var q=new NpgsqlCommand("""
                    INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at)
                    VALUES(@m,'iranian-hokm-classic-v1','ranked',@at)
                    """,db,tx))
                {q.Parameters.AddWithValue("m",match);q.Parameters.AddWithValue("at",started);q.ExecuteNonQuery();}
                for(short s=0;s<4;s++)
                {
                    using var q=new NpgsqlCommand("INSERT INTO match_participants(match_id,account_id,seat) VALUES(@m,@a,@s)",db,tx);
                    q.Parameters.AddWithValue("m",match);q.Parameters.AddWithValue("a",accounts[s]);q.Parameters.AddWithValue("s",s);q.ExecuteNonQuery();
                }
                if(snapshot)assert(PostgresRoyalRegistry.FreezeInStartTransaction(db,tx,match,started)?.Count==4,"authoritative synthetic start focus roster frozen");
                tx.Commit();
            }
            await Task.Delay(20);
            var end=DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var result=new RoyalAdjudicatedMatch(match,Guid.NewGuid(),RoyalMatchMode.Ranked,RoyalAdjudicationStatus.Final,started,end,0,
                accounts.Select((a,i)=>new RoyalResultSeat(a,i%2,true,true,false)).ToArray());
            Exec("UPDATE recorded_matches SET ended_at=@at,winning_team=0,audit_checksum='synthetic-settlement' WHERE id=@m",("at",end),("m",match));
            var rating=RankedRatingReceipt.FromAdjudicatedMatch(match,result.ResultId,season,ratingPolicy,
                accounts.Select(a=>new RankedRatingChange(a,before,after)).ToArray());
            var evidence=accounts.Select(a=>new RankedSettlementSeatEvidence(a,Guid.NewGuid(),
                new(Guid.NewGuid(),match,result.ResultId,a,royalPolicy,bot?RoyalReviewSignal.BotSubstitution:RoyalReviewSignal.None,
                    RoyalReviewDisposition.Cleared,end))).ToArray();
            return new(result,bot,rating,coinPolicy,3,30,royalPolicy,evidence);
        }
        long Count(string sql,Guid match)
        {
            using var q=new NpgsqlCommand(sql,db);q.Parameters.AddWithValue("m",match);q.Parameters.AddWithValue("accounts",accounts);
            q.Parameters.AddWithValue("s",season.Id);return (long)q.ExecuteScalar()!;
        }
        var coordinator=new RankedSettlementCoordinator(cs);
        var incomplete=await Result(100,110,false,false);
        assert((await coordinator.ApplyAsync(incomplete)).Status==RankedSettlementStatus.Conflict&&
            Count("SELECT count(*) FROM ranked_rating_history_v1 WHERE match_id=@m",incomplete.Result.MatchId)==0&&
            Count("SELECT count(*) FROM match_soft_coin_budget_v1 WHERE match_id=@m",incomplete.Result.MatchId)==0&&
            Count("SELECT count(*) FROM wallet_ledger_v1 WHERE account_id=ANY(@accounts)",incomplete.Result.MatchId)==0&&
            Count("SELECT count(*) FROM ranked_rating_ladders_v1 WHERE account_id=ANY(@accounts) AND season_id=@s AND cups=100",incomplete.Result.MatchId)==4,
            "missing committed Focus late in transaction rolls back rating and all wallet grants");
        var good=await Result(100,110,true,false);
        var pending=good with {Result=good.Result with {Status=RoyalAdjudicationStatus.PendingReview}};
        assert((await coordinator.ApplyAsync(pending)).Status==RankedSettlementStatus.Conflict,"pending adjudication never crosses settlement boundary");
        var outcomes=await Task.WhenAll(Enumerable.Range(0,5).Select(_=>Task.Run(()=>new RankedSettlementCoordinator(cs).ApplyAsync(good))));
        assert(outcomes.Count(x=>x.Status==RankedSettlementStatus.Committed)==1&&
            outcomes.Count(x=>x.Status==RankedSettlementStatus.Replay)==4&&
            outcomes.All(x=>x.WalletPosts==4&&x.RoyalAwards==2),"five independent cross-domain retries commit one four-coin/two-piece batch");
        assert(Count("SELECT count(*) FROM ranked_settlement_batches_v1 WHERE match_id=@m",good.Result.MatchId)==1&&
            Count("SELECT count(*) FROM ranked_rating_history_v1 WHERE match_id=@m",good.Result.MatchId)==4&&
            Count("SELECT count(*) FROM match_soft_coin_budget_v1 WHERE match_id=@m",good.Result.MatchId)==4&&
            Count("SELECT count(*) FROM royal_piece_awards_v1 WHERE match_id=@m",good.Result.MatchId)==2&&
            Count("SELECT count(*) FROM royal_award_outbox_v1 WHERE match_id=@m AND kind='piece-awarded'",good.Result.MatchId)==2,
            "all domains and outbox share one durable transaction");
        assert((await coordinator.ApplyAsync(good with {CoinAmount=4})).Status==RankedSettlementStatus.Conflict&&
            (await new PostgresMatchSoftCoinBudget(cs).ApplyAsync(accounts[0],new(good.Result,false),good.Evidence[0].WalletEvidenceId,coinPolicy,3,30)).Decision==MatchSoftCoinDecision.Conflict&&
            new RoyalAwardLedger(cs).ApplyCommittedReviewed(accounts[0],good.Result,royalPolicy,good.Evidence[0].Review).AwardOutcome?.Status==RoyalAwardStatus.Conflict,
            "changed input or standalone reward adapter cannot reopen a coordinated result");
        var bot=await Result(110,120,true,true);
        var botResult=await coordinator.ApplyAsync(bot);
        assert(botResult is {Status:RankedSettlementStatus.Committed,WalletPosts:0,RoyalAwards:0}&&
            Count("SELECT count(*) FROM match_soft_coin_budget_v1 WHERE match_id=@m",bot.Result.MatchId)==0&&
            Count("SELECT count(*) FROM royal_piece_awards_v1 WHERE match_id=@m",bot.Result.MatchId)==0&&
            Count("SELECT count(*) FROM wallet_ledger_v1 WHERE account_id=ANY(@accounts)",bot.Result.MatchId)==4,
            "bot substitution never creates coin; completed fixtures do not mint another piece");
        assert((await coordinator.ApplyAsync(good)).Status==RankedSettlementStatus.Replay,
            "old exact settlement replay remains no-op after later match");
        assert(Count("SELECT count(*) FROM ranked_integrity_match_receipts_v1 WHERE match_id=@m AND eligible",good.Result.MatchId)==1&&
            Count("SELECT count(*) FROM ranked_integrity_match_receipts_v1 WHERE match_id=@m AND NOT eligible",bot.Result.MatchId)==1&&
            Count("SELECT count(*) FROM ranked_integrity_match_receipts_v1 WHERE match_id=@m",incomplete.Result.MatchId)==0,
            "committed settlement records review evidence exactly once; bot substitution explicitly excluded and failed settlement absent");
        Console.WriteLine("PASS: S07-W06-T05 actual atomic PostgreSQL cups, soft coin, Royal piece/outbox, conflict rollback, concurrency and replay");
    }
}
