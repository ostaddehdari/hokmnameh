using System.Net.Http.Json;
using System.Text.Json;
using Hokmnameh.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static class RoyalEquipmentPostgresSmoke
{
    internal static async Task RunAsync(string cs,GuestIdentity[] identities,RoyalCosmeticDefinition gift,Action<bool,string> assert)
    {
        var account=identities[0].AccountId;var other=identities[2].AccountId;
        var store=new RoyalCosmeticEquipment(cs);
        var inv=await store.ReadAsync(account,100,null,null);
        assert(inv.Items.Any(x=>x.RewardId==gift.Reference.Id&&x.RewardRevision==gift.Reference.Revision&&x.Kind==gift.Kind),
            "earned Hall cosmetic is present in permanent own inventory");
        assert(!(await store.ReadAsync(other,100,null,null)).Items.Any(x=>x.RewardId==gift.Reference.Id),
            "another account cannot see earned cosmetic");
        var wrong=await store.SetAsync(account,RoyalCosmeticKind.Table,0,gift.Reference.Id,gift.Reference.Revision);
        assert(wrong.Status==RoyalEquipmentStatus.Unavailable&&
            (await store.SetAsync(other,gift.Kind,0,gift.Reference.Id,gift.Reference.Revision)).Status==RoyalEquipmentStatus.Unavailable&&
            (await store.SetAsync(account,gift.Kind,0,"unowned-piece","1")).Status==RoyalEquipmentStatus.Unavailable,
            "wrong kind, other owner and piece-shaped counterfeit cannot equip");
        await using var db=new NpgsqlConnection(cs);await db.OpenAsync();
        async Task<(long Pieces,long Inventory,long Settlements)> Totals()
        {
            await using var cmd=new NpgsqlCommand("""
                SELECT (SELECT count(*) FROM royal_player_pieces_v1 WHERE account_id=@a),
                       (SELECT count(*) FROM royal_cosmetic_inventory_v1 WHERE account_id=@a),
                       (SELECT count(*) FROM royal_grant_settlements_v1 WHERE account_id=@a)
                """,db);cmd.Parameters.AddWithValue("a",account);
            await using var row=await cmd.ExecuteReaderAsync();await row.ReadAsync();return(row.GetInt64(0),row.GetInt64(1),row.GetInt64(2));
        }
        var before=await Totals();var walletBefore=(await new PostgresWalletLedger(cs).ReadAuthorizedAsync(account)).Count;
        var race=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>store.SetAsync(account,gift.Kind,0,gift.Reference.Id,gift.Reference.Revision)));
        assert(race.Count(x=>x.Status==RoyalEquipmentStatus.Changed)==1&&race.Count(x=>x.Status==RoyalEquipmentStatus.Stale)==3,
            "concurrent equipment writes yield one slot update; stale devices resync");
        var replay=await store.SetAsync(account,gift.Kind,1,gift.Reference.Id,gift.Reference.Revision);
        assert(replay is {Status:RoyalEquipmentStatus.Unchanged,Slot.Version:1},"same equipped preference does not mint a new version");
        assert((await store.SetAsync(account,gift.Kind,1,null,null)) is {Status:RoyalEquipmentStatus.Changed,Slot.Version:2},
            "unequip advances CAS without deleting permanent cosmetic");
        var after=await store.ReadAsync(account,100,null,null);
        assert(after.Items.Count==inv.Items.Count&&after.Slots.Single(x=>x.Kind==gift.Kind) is {Version:2,RewardId:null},
            "unequipped item remains owned after reload");
        var page=await store.ReadAsync(account,1,null,null);
        if(page.Next is { } cursor)
        {
            var next=await store.ReadAsync(account,100,cursor.Id,cursor.Revision);
            assert(next.Items.All(x=>x.RewardId!=page.Items[0].RewardId||x.RewardRevision!=page.Items[0].RewardRevision)&&
                next.Items.Count+1==after.Items.Count,"inventory cursor has no overlap or omissions");
        }
        var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Development"});
        b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{["ConnectionStrings:Postgres"]=cs,["Hokm:Royal:DevelopmentEquipmentEnabled"]="true"});
        b.Services.AddSingleton<AuthService>();b.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("authenticated-command",l=>{l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
        await using var host=b.Build();host.UseRouting();host.UseRateLimiter();
        assert(host.MapGroup("/hokmnameh").MapDevelopmentRoyalEquipment(host),"explicit Development equipment routes");
        await host.StartAsync();
        try
        {
            using var http=new HttpClient{BaseAddress=new Uri(host.Urls.Single())};
            const string path="/hokmnameh/api/v1/royal/cosmetics/own";
            using var denied=await http.GetAsync(path);assert((int)denied.StatusCode==401,"equipment inventory requires authenticated owner");
            async Task<HttpResponseMessage> Send(GuestIdentity owner,HttpMethod method,string uri,object? body=null)
            {
                using var req=new HttpRequestMessage(method,uri);req.Headers.Authorization=new("Bearer",owner.AccessToken);
                if(body!=null)req.Content=JsonContent.Create(body);return await http.SendAsync(req);
            }
            string slot=path+"/slots/"+(int)gift.Kind;
            using var spoof=await Send(identities[2],HttpMethod.Put,slot,new{expectedVersion=0,rewardId=gift.Reference.Id,rewardRevision=gift.Reference.Revision,accountId=account});
            assert((int)spoof.StatusCode==404,"body account spoof cannot equip another collector's reward");
            using var list=await Send(identities[2],HttpMethod.Get,path+"?accountId="+account);
            using var listBody=JsonDocument.Parse(await list.Content.ReadAsStringAsync());
            assert(list.IsSuccessStatusCode&&list.Headers.CacheControl?.NoStore==true&&
                !listBody.RootElement.GetProperty("items").EnumerateArray().Any(x=>x.GetProperty("rewardId").GetString()==gift.Reference.Id),
                "query account spoof cannot expose owner inventory");
            using var equip=await Send(identities[0],HttpMethod.Put,slot,new{expectedVersion=2,rewardId=gift.Reference.Id,rewardRevision=gift.Reference.Revision});
            using var equipBody=JsonDocument.Parse(await equip.Content.ReadAsStringAsync());
            assert(equip.IsSuccessStatusCode&&equipBody.RootElement.GetProperty("version").GetInt64()==3,"authorized equip persisted");
            using var stale=await Send(identities[0],HttpMethod.Put,slot,new{expectedVersion=2,rewardId=(string?)null,rewardRevision=(string?)null});
            assert((int)stale.StatusCode==409,"stale client cannot clear newer equipment");
            using var transfer=await Send(identities[0],HttpMethod.Post,path+"/transfer",new{accountId=other,rewardId=gift.Reference.Id});
            using var buy=await Send(identities[0],HttpMethod.Post,path+"/purchase",new{rewardId=gift.Reference.Id});
            using var ad=await Send(identities[0],HttpMethod.Post,path+"/ad-grant",new{rewardId=gift.Reference.Id});
            assert((int)transfer.StatusCode==404&&(int)buy.StatusCode==404&&(int)ad.StatusCode==404,"no trade, purchase or ad-grant routes in cosmetic surface");
        }
        finally{await host.StopAsync();}
        assert(await Totals()==before&&(await new PostgresWalletLedger(cs).ReadAuthorizedAsync(account)).Count==walletBefore,
            "cosmetic selection never changes pieces, permanent ownership, reward claims or wallet");
        Console.WriteLine("PASS: S08-W06-T03 permanent own cosmetics, CAS equipment, pagination and no competitive or trade effects");
    }
}
