using Hokmnameh.Api;
using Npgsql;

internal static class LuckyCardPostgresSmoke
{
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var parsed=new NpgsqlConnectionStringBuilder(cs);
        if(parsed.Database!="hokmnameh_ci"||(parsed.Host!="localhost"&&parsed.Host!="127.0.0.1"))
        {Console.WriteLine("NOT EXECUTED: lucky card fixture requires disposable loopback hokmnameh_ci.");return;}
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
        var store=new PostgresLuckyCardStore(cs);var inventory=new PostgresCosmeticInventory(cs);
        var wallet=new PostgresWalletLedger(cs);var other=players[1];
        var practice=await Game("practice",RoyalMatchMode.Practice);
        var first=await Game("free",RoyalMatchMode.Casual);
        assert((await store.ChargeAsync(account,practice,"fixture-v1",2)).Decision==LuckyChargeDecision.NotEligible&&
            (await store.ChargeAsync(account,first with {BotEverControlledSeat=true},"fixture-v1",2)).Decision==LuckyChargeDecision.NotEligible&&
            (await store.ChargeAsync(account,first with {BotEverControlledSeat=null},"fixture-v1",2)).Decision==LuckyChargeDecision.NotEligible&&
            await store.ReadAuthorizedAsync(account)==null,"practice, bots and unknown bot history never charge");
        var attempts=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>store.ChargeAsync(account,first,"fixture-v1",2)));
        assert(attempts.Count(x=>x.Decision==LuckyChargeDecision.Applied)==1&&attempts.Count(x=>x.Decision==LuckyChargeDecision.Replay)==3,
            "concurrent duplicate match charges exactly once");
        assert((await store.ChargeAsync(account,first with {Result=first.Result with {ResultId=Guid.NewGuid()}},"fixture-v1",2)).Decision==LuckyChargeDecision.Conflict&&
            (await store.ChargeAsync(account,first,"fixture-v2",2)).Decision==LuckyChargeDecision.Conflict,"changed result and revision rejected");
        var second=await Game("ranked",RoyalMatchMode.Ranked);var third=await Game("free",RoyalMatchMode.Casual);
        assert((await store.ChargeAsync(account,second,"fixture-v2",3)).Decision==LuckyChargeDecision.Conflict,"active cycle policy immutable");
        var ready=await store.ChargeAsync(account,second,"fixture-v1",2);
        assert(ready.Decision==LuckyChargeDecision.Applied&&ready.State is {Charged:2,Required:2,ReadyAt:not null},"second valid match makes ready");
        assert((await store.ChargeAsync(account,third,"fixture-v1",2)).Decision==LuckyChargeDecision.CycleFull,"full cycle does not bank charge");
        await store.ChargeAsync(other,first,"fixture-v1",2);
        var otherReady=await store.ChargeAsync(other,second,"fixture-v1",2);
        var date=new DateTimeOffset(now.UtcDateTime.Date,TimeSpan.Zero);
        var pool=new LuckyPoolDefinition(Guid.NewGuid(),date,"lucky-fixture","lucky-table","table",1);
        assert(await store.RegisterPoolAsync(pool)==CosmeticWrite.Conflict,"unlisted cosmetic cannot enter pool");
        assert(await inventory.RegisterAsync(pool.Revision,new("lucky-table","table","fixture-art",false,null,null))==CosmeticWrite.Appended,"register cosmetic");
        assert(await store.RegisterPoolAsync(pool)==CosmeticWrite.Appended&&await store.RegisterPoolAsync(pool)==CosmeticWrite.AlreadyRecorded&&
            await store.RegisterPoolAsync(pool with {PoolId=Guid.NewGuid()})==CosmeticWrite.Conflict,"immutable one pool per UTC day");
        assert((await store.ClaimAsync(other,ready.State!.CycleId,pool.PoolId)).Decision==LuckyCardClaimDecision.Conflict,"foreign cycle refused");
        var claims=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>store.ClaimAsync(account,ready.State!.CycleId,pool.PoolId)));
        assert(claims.Count(x=>x.Decision==LuckyCardClaimDecision.Applied)==1&&claims.Count(x=>x.Decision==LuckyCardClaimDecision.Replay)==3,
            "concurrent claim creates one entitlement; exact replay");
        var grant=claims.Single(x=>x.Decision==LuckyCardClaimDecision.Applied).Grant!.Value;
        assert(grant.ExpiresBefore==grant.ClaimedAt.AddHours(24)&&
            (await inventory.ReadAuthorizedAsync(account,grant.ClaimedAt)).Single().EvidenceId==grant.CycleId&&
            (await inventory.ReadAuthorizedAsync(account,grant.ExpiresBefore)).Count==0,"entitlement available exactly 24 hours");
        assert((await store.ClaimAsync(other,otherReady.State!.CycleId,pool.PoolId)).Decision==LuckyCardClaimDecision.Exhausted&&
            (await store.ReadPoolAsync(pool.PoolId))?.Remaining==0,"global pool capacity enforced");
        assert(await store.ReadAuthorizedAsync(account)==null&&(await inventory.ReadAuthorizedAsync(other,grant.ClaimedAt)).Count==0&&
            (await wallet.ReadAuthorizedAsync(account)).Count==0,"cycle closed atomically; no foreign inventory or currency");
        assert((await store.ChargeAsync(account,first,"fixture-v1",2)).Decision==LuckyChargeDecision.Replay&&
            (await store.ChargeAsync(account,third,"fixture-v1",2)).Decision==LuckyChargeDecision.Conflict,"old receipt cannot refill new cycle");
        var plan=LuckyCardCosmeticClaim.Plan(other,new(other,otherReady.State!.CycleId,otherReady.State.ReadyAt!.Value),
            new(pool.PoolId,date,pool.CosmeticId,1),date.AddDays(1),[],[]);
        assert(plan.Decision==LuckyCardClaimDecision.Closed,"pool closes at UTC midnight");
    }
}
