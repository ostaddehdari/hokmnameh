using Hokmnameh.Api;
using Npgsql;

internal static class MatchSoftCoinPostgresSmoke
{
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var parsed=new NpgsqlConnectionStringBuilder(cs);
        if(parsed.Database!="hokmnameh_ci"||(parsed.Host!="localhost"&&parsed.Host!="127.0.0.1"))
        {Console.WriteLine("NOT EXECUTED: match soft coin fixture requires disposable loopback hokmnameh_ci.");return;}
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
        var store=new PostgresMatchSoftCoinBudget(cs);var wallet=new PostgresWalletLedger(cs);
        var practice=await Game("practice",RoyalMatchMode.Practice);
        assert((await store.ApplyAsync(account,practice,Guid.NewGuid(),"fixture-cap",40,100)).Decision==MatchSoftCoinDecision.NotEligible&&
            (await wallet.ReadAuthorizedAsync(account)).Count==0,"practice never mints coin");
        var game=await Game("free",RoyalMatchMode.Casual);
        assert((await store.ApplyAsync(account,game with {BotEverControlledSeat=true},Guid.NewGuid(),"fixture-cap",40,100)).Decision==MatchSoftCoinDecision.NotEligible&&
            (await store.ApplyAsync(account,game with {BotEverControlledSeat=null},Guid.NewGuid(),"fixture-cap",40,100)).Decision==MatchSoftCoinDecision.NotEligible,
            "bot fill or unknown bot history cannot mint");
        var receipt=Guid.NewGuid();
        var results=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>store.ApplyAsync(account,game,receipt,"fixture-cap",40,100)));
        assert(results.Count(x=>x.Decision==MatchSoftCoinDecision.Applied)==1&&
            results.Count(x=>x.Decision==MatchSoftCoinDecision.AlreadyRecorded)==3,"four concurrent grant receipts settle budget and wallet once");
        assert((await store.ApplyAsync(account,game,Guid.NewGuid(),"fixture-cap",40,100)).Decision==MatchSoftCoinDecision.Conflict&&
            (await store.ApplyAsync(account,game with {Result=game.Result with {ResultId=Guid.NewGuid()}},receipt,"fixture-cap",40,100)).Decision==MatchSoftCoinDecision.Conflict,
            "changed receipt or result cannot mint a second time");
        var b=await Game("ranked",RoyalMatchMode.Ranked);var d=await Game("free",RoyalMatchMode.Casual);
        var competing=await Task.WhenAll(store.ApplyAsync(account,b,Guid.NewGuid(),"fixture-cap",60,100),
            store.ApplyAsync(account,d,Guid.NewGuid(),"fixture-cap",60,100));
        assert(competing.Count(x=>x.Decision==MatchSoftCoinDecision.Applied)==1&&
            competing.Count(x=>x.Decision==MatchSoftCoinDecision.CapReached)==1,"concurrent different matches cannot exceed daily limit");
        var e=await Game("free",RoyalMatchMode.Casual);
        assert((await store.ApplyAsync(account,e,Guid.NewGuid(),"changed-cap",1,1000)).Decision==MatchSoftCoinDecision.Conflict,
            "daily policy cannot silently increase existing cap");
        assert((await wallet.ReadAuthorizedAsync(account)).Single() is {Currency:WalletCurrency.Soft,Balance:100},
            "durable wallet contains exactly capped grants, no hard currency");
        await using var audit=new NpgsqlCommand("""
            SELECT count(*),sum(amount) FROM match_soft_coin_budget_v1 WHERE account_id=@account
            """,c);audit.Parameters.AddWithValue("account",account);
        await using var r=await audit.ExecuteReaderAsync();
        assert(await r.ReadAsync()&&r.GetInt64(0)==2&&r.GetDecimal(1)==100,"budget and wallet reconcile atomically");
    }
}
