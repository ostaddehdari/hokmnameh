using Hokmnameh.Api;
using Npgsql;

internal static class CosmeticInventoryPostgresSmoke
{
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var parsed=new NpgsqlConnectionStringBuilder(cs);
        if(parsed.Database!="hokmnameh_ci"||(parsed.Host!="localhost"&&parsed.Host!="127.0.0.1"))
        {Console.WriteLine("NOT EXECUTED: cosmetic fixture requires disposable loopback hokmnameh_ci.");return;}
        var account=Guid.NewGuid();var other=Guid.NewGuid();var version=$"fixture-{Guid.NewGuid():N}";
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync();
        foreach(var id in new[]{account,other})
        {
            await using var add=new NpgsqlCommand("INSERT INTO accounts(id) VALUES(@id)",c);
            add.Parameters.AddWithValue("id",id);await add.ExecuteNonQueryAsync();
        }
        var store=new PostgresCosmeticInventory(cs);
        var item=new CosmeticCatalogItem("table-fixture",CosmeticCatalog.Table,"fixture-art",false,now.AddMinutes(-1),now.AddMinutes(10));
        assert(await store.RegisterAsync(version,item)==CosmeticWrite.Appended&&
            await store.RegisterAsync(version,item)==CosmeticWrite.AlreadyRecorded&&
            await store.RegisterAsync(version,item with {AssetKey="changed"})==CosmeticWrite.Conflict,
            "immutable versioned cosmetic listing");
        assert((await store.ReadAuthorizedAsync(account,now)).Count==0,"listing alone is not entitlement");
        var grant=new AuthorizedCosmeticGrant(Guid.NewGuid(),account,version,item.Id,item.Kind,now,now.AddHours(1));
        var receipts=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>store.GrantAsync(grant)));
        assert(receipts.Count(x=>x==CosmeticWrite.Appended)==1&&receipts.Count(x=>x==CosmeticWrite.AlreadyRecorded)==3,
            "four concurrent grants create one entitlement");
        assert(await store.GrantAsync(grant with {AccountId=other})==CosmeticWrite.Conflict&&
            await store.GrantAsync(grant with {ExpiresAt=now.AddHours(2)})==CosmeticWrite.Conflict&&
            !await store.EquipAsync(other,grant.EvidenceId,now),"foreign account and altered expiry rejected");
        assert(await store.GrantAsync(grant with {EvidenceId=Guid.NewGuid(),GrantedAt=now.AddMinutes(10)})==CosmeticWrite.Conflict,
            "listing end is exclusive");
        assert(!await store.EquipAsync(account,grant.EvidenceId,now.AddSeconds(-1))&&
            await store.EquipAsync(account,grant.EvidenceId,now),"only current owned cosmetic can be equipped");
        var view=await store.ReadAuthorizedAsync(account,now.AddMinutes(30));
        assert(view.Count==1&&view[0] is {Kind:CosmeticCatalog.Table,AssetKey:"fixture-art",Equipped:true},
            "owned entitlement survives listing close until its own expiry");
        assert((await store.ReadAuthorizedAsync(account,now.AddHours(1))).Count==0&&
            !await store.EquipAsync(account,grant.EvidenceId,now.AddHours(1))&&
            (await store.ReadAuthorizedAsync(other,now)).Count==0,
            "expired equipment invisible at exclusive expiry boundary after restart-safe read");
        var wallet=new PostgresWalletLedger(cs);
        assert((await wallet.ReadAuthorizedAsync(account)).Count==0&&(await wallet.ReadAuthorizedAsync(other)).Count==0,
            "authorized cosmetic fixture does not invoke wallet or payment");
    }
}
