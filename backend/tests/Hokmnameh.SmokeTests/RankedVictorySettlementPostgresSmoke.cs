using System.Text.Json;
using Hokmnameh.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static class RankedVictorySettlementPostgresSmoke
{
    private sealed class ParticipationAuthority:IRoyalParticipationAuthority
    {
        internal HashSet<RoyalParticipationPolicy> Policies=[];
        internal HashSet<RoyalParticipationProof> Proofs=[];
        public Task<bool> VerifyPolicyAsync(RoyalParticipationPolicy p,CancellationToken ct)=>Task.FromResult(Policies.Contains(p));
        public Task<bool> VerifyProofAsync(RoyalParticipationProof p,CancellationToken ct)=>Task.FromResult(Proofs.Contains(p));
    }
    internal static async Task RunAsync(string cs,GuestIdentity[] identities,string policy,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        var accounts=identities.Select(x=>x.AccountId).ToArray();var player=accounts[0];var victory=new PostgresRoyalVictoryLedger(cs);
        var beforeCount=victory.ReadAuthorized(player).Count;
        var season=RankedSeasonPolicy.WindowContaining(DateTimeOffset.UtcNow);const string ratingPolicy="synthetic-club-rating-v1",review="fixture-coordinated-victory",coin="fixture-victory-coin-v1";
        using var db=new NpgsqlConnection(cs);db.Open();
        void Exec(string sql,params (string Name,object Value)[] args)
        {using var q=new NpgsqlCommand(sql,db);foreach(var a in args)q.Parameters.AddWithValue(a.Name,a.Value);q.ExecuteNonQuery();}
        long Count(string sql,Guid match)
        {using var q=new NpgsqlCommand(sql,db);q.Parameters.AddWithValue("m",match);return (long)q.ExecuteScalar()!;}
        Exec("INSERT INTO ranked_rating_seasons_v1(season_id,starts_at,ends_before,policy_version) VALUES(@s,@at,@end,@policy) ON CONFLICT DO NOTHING",
            ("s",season.Id),("at",season.StartsAt),("end",season.EndsBefore),("policy",ratingPolicy));
        foreach(var a in accounts)Exec("INSERT INTO ranked_rating_ladders_v1(season_id,account_id,cups) VALUES(@s,@a,100) ON CONFLICT DO NOTHING",("s",season.Id),("a",a));
        async Task<RankedSettlementInput> Make(bool bot)
        {
            Guid match=Guid.NewGuid();var started=DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using(var tx=db.BeginTransaction())
            {
                using(var q=new NpgsqlCommand("INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at) VALUES(@m,'iranian-hokm-classic-v1','ranked',@at)",db,tx))
                {q.Parameters.AddWithValue("m",match);q.Parameters.AddWithValue("at",started);q.ExecuteNonQuery();}
                for(short i=0;i<4;i++)
                {using var q=new NpgsqlCommand("INSERT INTO match_participants(match_id,account_id,seat) VALUES(@m,@a,@s)",db,tx);
                    q.Parameters.AddWithValue("m",match);q.Parameters.AddWithValue("a",accounts[i]);q.Parameters.AddWithValue("s",i);q.ExecuteNonQuery();}
                assert(PostgresRoyalRegistry.FreezeInStartTransaction(db,tx,match,started)?.Count==4,"coordinated victory uses committed four-seat Focus");
                tx.Commit();
            }
            await Task.Delay(25);var end=DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Exec("UPDATE recorded_matches SET ended_at=@at,winning_team=0,audit_checksum='synthetic-atomic-victory' WHERE id=@m",("at",end),("m",match));
            var result=new RoyalAdjudicatedMatch(match,Guid.NewGuid(),RoyalMatchMode.Ranked,RoyalAdjudicationStatus.Final,started,end,0,
                accounts.Select((a,i)=>new RoyalResultSeat(a,i%2,true,true,false)).ToArray());
            var changes=accounts.Select(a=>
            {
                using var q=new NpgsqlCommand("SELECT cups FROM ranked_rating_ladders_v1 WHERE season_id=@s AND account_id=@a",db);
                q.Parameters.AddWithValue("s",season.Id);q.Parameters.AddWithValue("a",a);var cups=(int)q.ExecuteScalar()!;
                return new RankedRatingChange(a,cups,cups+5);
            }).ToArray();
            return new(result,bot,RankedRatingReceipt.FromAdjudicatedMatch(match,result.ResultId,season,ratingPolicy,changes),coin,2,30,review,
                accounts.Select(a=>new RankedSettlementSeatEvidence(a,Guid.NewGuid(),new(Guid.NewGuid(),match,result.ResultId,a,review,
                    bot?RoyalReviewSignal.BotSubstitution:RoyalReviewSignal.None,RoyalReviewDisposition.Cleared,end))).ToArray(),policy);
        }
        var trusted=new ParticipationAuthority();var participation=new RoyalParticipationStore(cs,trusted);
        var threshold=new RoyalParticipationPolicy("fixture-85-not-production",8500,Guid.NewGuid(),
            DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddSeconds(-1));
        assert(await participation.PublishAsync(threshold)==RoyalPublicationDecision.Conflict,"unapproved participation policy unavailable");
        trusted.Policies.Add(threshold);
        assert(await participation.PublishAsync(threshold)==RoyalPublicationDecision.InsertRevision&&
            await participation.PublishAsync(threshold)==RoyalPublicationDecision.ExactReplay,"fixture threshold version immutable");
        var changed=threshold with{MinimumBasisPoints=9000};trusted.Policies.Add(changed);
        assert(await participation.PublishAsync(changed)==RoyalPublicationDecision.Conflict&&
            RoyalParticipationStore.Qualifies(new(player,85,100,false),8500)&&
            !RoyalParticipationStore.Qualifies(new(player,84,100,false),8500)&&
            !RoyalParticipationStore.Qualifies(new(player,85,100,false),9000)&&
            !RoyalParticipationStore.Qualifies(new(player,100,100,true),8500),
            "threshold configurable, exact boundary and deliberate leave tested");
        var input=await Make(false);var coordinator=new RankedSettlementCoordinator(cs);
        async Task<RoyalParticipationProof> Prove(RankedSettlementInput batch,int playerActions)
        {
            Exec("UPDATE recorded_matches SET audit_sequence=8 WHERE id=@m",("m",batch.Result.MatchId));
            var proof=new RoyalParticipationProof(batch.Result.MatchId,batch.Result.ResultId,Guid.NewGuid(),threshold.Version,8,
                "synthetic-atomic-victory",accounts.Select(a=>new RoyalParticipationSeat(a,a==player?playerActions:100,100,false)).ToArray());
            assert(await participation.RecordAsync(proof)==RoyalPublicationDecision.Conflict,"missing trusted participation telemetry rejected");
            trusted.Proofs.Add(proof);
            assert(await participation.RecordAsync(proof)==RoyalPublicationDecision.InsertRevision&&
                await participation.RecordAsync(proof)==RoyalPublicationDecision.ExactReplay,"verified terminal participation proof durable and idempotent");
            return proof;
        }
        input=input with{ParticipationPolicy=threshold.Version};
        assert((await coordinator.ApplyAsync(input)).Status==RankedSettlementStatus.Conflict,"missing participation proof holds entire settlement");
        await Prove(input,85);
        assert((await coordinator.ApplyAsync(input with{VictoryPolicy="unapproved-fixture"})).Status==RankedSettlementStatus.Conflict&&
            Count("SELECT count(*) FROM ranked_rating_history_v1 WHERE match_id=@m",input.Result.MatchId)==0&&
            Count("SELECT count(*) FROM royal_victory_records_v1 WHERE match_id=@m",input.Result.MatchId)==0,
            "unknown victory policy rolls back whole rating and reward batch");
        var results=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Task.Run(()=>new RankedSettlementCoordinator(cs).ApplyAsync(input))));
        assert(results.Count(x=>x.Status==RankedSettlementStatus.Committed)==1&&results.Count(x=>x.Status==RankedSettlementStatus.Replay)==3&&
            results.All(x=>x.RoyalVictories==1&&x.RoyalAwards==0),"one eligible completed collector receives exactly one coordinated victory");
        assert(victory.ReadAuthorized(player).Count==beforeCount+1&&
            Count("SELECT count(*) FROM ranked_settlement_batches_v1 WHERE match_id=@m AND royal_victories=1",input.Result.MatchId)==1&&
            Count("SELECT count(*) FROM royal_piece_awards_v1 WHERE match_id=@m",input.Result.MatchId)==0&&
            Count("SELECT count(*) FROM ranked_rating_history_v1 WHERE match_id=@m",input.Result.MatchId)==4,
            "victory is nonspendable separate history with rating committed once");
        assert(victory.Record(player,input.Result,review,input.Evidence[0].Review,policy)==RoyalVictoryDecision.Conflict&&
            (await coordinator.ApplyAsync(input with{VictoryPolicy=null})).Status==RankedSettlementStatus.Conflict,
            "standalone or changed policy cannot reopen coordinated victory");
        var bot=await Make(true);var botOutcome=await coordinator.ApplyAsync(bot);
        assert(botOutcome is {Status:RankedSettlementStatus.Committed,RoyalVictories:0,WalletPosts:0}&&
            victory.ReadAuthorized(player).Count==beforeCount+1,"bot substitution does not mint coordinated victory or coin");
        var under=await Make(false);under=under with{ParticipationPolicy=threshold.Version};
        await Prove(under,84);
        assert((await coordinator.ApplyAsync(under)).Status==RankedSettlementStatus.Conflict,
            "caller cannot assert approved participation below the bound policy threshold");
        under=under with{Result=under.Result with{Seats=under.Result.Seats.Select(s=>s.AccountId==player?s with{ParticipationApproved=false}:s).ToArray()}};
        assert((await coordinator.ApplyAsync(under)) is {Status:RankedSettlementStatus.Committed,RoyalVictories:0}&&
            victory.ReadAuthorized(player).Count==beforeCount+1,"below-threshold collector receives no Royal victory");
        Console.WriteLine("PASS: S08-W05-T04 versioned participation, missing or forged proof held, exact threshold and no ineligible victory");
        var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Development"});
        b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{["ConnectionStrings:Postgres"]=cs,["Hokm:Royal:DevelopmentVictoryEnabled"]="true"});
        b.Services.AddSingleton<AuthService>();b.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("authenticated-command",l=>{l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
        await using var host=b.Build();host.UseRouting();host.UseRateLimiter();host.MapGroup("/hokmnameh").MapDevelopmentRoyalVictory(host);await host.StartAsync();
        try
        {
            using var http=new HttpClient{BaseAddress=new Uri(host.Urls.Single())};const string path="/hokmnameh/api/v1/royal/victory";
            using var denied=await http.GetAsync(path);assert((int)denied.StatusCode==401,"victory history is own-account authenticated");
            async Task<long> Own(GuestIdentity identity)
            {
                using var req=new HttpRequestMessage(HttpMethod.Get,path+"?accountId="+player);req.Headers.Authorization=new("Bearer",identity.AccessToken);
                using var res=await http.SendAsync(req);using var json=JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                assert(res.IsSuccessStatusCode&&res.Headers.CacheControl?.NoStore==true,"noncacheable authenticated victory projection");
                return json.RootElement.GetProperty("count").GetInt64();
            }
            assert(await Own(identities[0])==beforeCount+1&&await Own(identities[2])==0,"caller query cannot read another collector's victory count");
        }
        finally{await host.StopAsync();}
        Console.WriteLine("PASS: S08-W04-T05 / S08-W05-T01 atomic coordinated victory, policy rollback, replay and own authenticated history");
    }
}
