using Hokmnameh.Api;
using Hokmnameh.Core;
using Npgsql;

internal static class WalletPostgresSmoke
{
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var parsed=new NpgsqlConnectionStringBuilder(cs);
        if(parsed.Database!="hokmnameh_ci"||(parsed.Host!="localhost"&&parsed.Host!="127.0.0.1"))
        {Console.WriteLine("NOT EXECUTED: wallet fixture requires disposable loopback hokmnameh_ci.");return;}
        var account=Guid.NewGuid();var other=Guid.NewGuid();var evidence=Guid.NewGuid();
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync();
        foreach(var id in new[]{account,other})
        {
            await using var add=new NpgsqlCommand("INSERT INTO accounts(id) VALUES(@id)",c);
            add.Parameters.AddWithValue("id",id);await add.ExecuteNonQueryAsync();
        }
        var ledger=new PostgresWalletLedger(cs);
        assert((await ledger.ReadAuthorizedAsync(account)).Count==0,"unknown wallet is not fabricated");
        const string policy="synthetic-wallet";
        var grant=WalletLedgerReceipt.FromAuthorizedGrant(evidence,account,WalletCurrency.Soft,200,policy);
        var first=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>ledger.ApplyAsync(grant)));
        assert(first.Count(x=>x.Decision==WalletLedgerWriteDecision.Append)==1&&
            first.Count(x=>x.Decision==WalletLedgerWriteDecision.AlreadyRecorded)==3,"parallel grant posts once");
        var original=first.Single(x=>x.Decision==WalletLedgerWriteDecision.Append).Row!.Value;
        assert((await ledger.ApplyAsync(WalletLedgerReceipt.FromAuthorizedGrant(evidence,other,WalletCurrency.Soft,200,policy))).Decision==WalletLedgerWriteDecision.Conflict&&
            (await ledger.ApplyAsync(WalletLedgerReceipt.FromAuthorizedGrant(evidence,account,WalletCurrency.Hard,200,policy))).Decision==WalletLedgerWriteDecision.Conflict&&
            (await ledger.ReadAuthorizedAsync(other)).Count==0,"global evidence cannot cross account or currency; rejected initialization rolls back");
        var independent=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>ledger.ApplyAsync(
            WalletLedgerReceipt.FromAuthorizedGrant(Guid.NewGuid(),account,WalletCurrency.Soft,50,policy))));
        assert(independent.All(x=>x.Decision==WalletLedgerWriteDecision.Append),"different trusted events serialize one locked balance");
        long? Balance(WalletCurrency currency,IReadOnlyList<WalletLockedBalance> rows)
        {var row=rows.SingleOrDefault(x=>x.Currency==currency);return row.AccountId==account?row.Balance:null;}
        assert(Balance(WalletCurrency.Soft,await ledger.ReadAuthorizedAsync(account))==400,"no lost balance update");
        assert((await ledger.ApplyAsync(WalletLedgerReceipt.FromAuthorizedGrant(Guid.NewGuid(),account,WalletCurrency.Hard,10,policy))).Decision==WalletLedgerWriteDecision.Append,
            "separate hard-currency unit ledger");
        var debit=await ledger.ApplyAsync(WalletLedgerReceipt.FromAuthorizedDebit(Guid.NewGuid(),account,WalletCurrency.Soft,100,policy));
        assert(debit.Decision==WalletLedgerWriteDecision.Append&&
            (await ledger.ApplyAsync(WalletLedgerReceipt.FromAuthorizedDebit(Guid.NewGuid(),account,WalletCurrency.Soft,301,policy))).Decision==WalletLedgerWriteDecision.Conflict,
            "insufficient balance cannot debit or go negative");
        var correction=WalletLedgerReceipt.FromAuthorizedCompensation(original,Guid.NewGuid(),policy);
        var reversals=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>ledger.ApplyAsync(correction)));
        assert(reversals.Count(x=>x.Decision==WalletLedgerWriteDecision.Append)==1&&
            reversals.Count(x=>x.Decision==WalletLedgerWriteDecision.AlreadyRecorded)==3&&
            (await ledger.ApplyAsync(grant)).Decision==WalletLedgerWriteDecision.AlreadyRecorded,
            "parallel compensation is exact once and original retry cannot mint again");
        assert((await ledger.ApplyAsync(WalletLedgerReceipt.FromAuthorizedCompensation(original,Guid.NewGuid(),policy))).Decision==WalletLedgerWriteDecision.Conflict&&
            (await ledger.ApplyAsync(WalletLedgerReceipt.FromAuthorizedCompensation(debit.Row!.Value,Guid.NewGuid(),policy))).Decision==WalletLedgerWriteDecision.Append,
            "conflicting correction rejected, debit compensation restores once");
        var before=await ledger.ReadAuthorizedAsync(account);
        assert(Balance(WalletCurrency.Soft,before)==200&&Balance(WalletCurrency.Hard,before)==10,"audited soft/hard balances after exact inverses");
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var queue=new PostgresRankedQueueStore(cs);var net=new RankedNetworkPolicy("fixture",TimeSpan.FromSeconds(30),3,100,25,.05);
        async Task CheckFreeQueue(Guid id)
        {
            var ticket=Guid.NewGuid();
            var subject=new RankedAdmissionSubject(id,true,true,true,false,new RankedSkill(100,.1),RankedParticipation.None,true);
            var measurement=new RankedNetworkSnapshot(id,"fixture",now,5,40,5,.01);
            assert(await queue.EnqueueAsync(id,ticket,null,null,[subject],[measurement],net,"fixture",now)==RankedQueueWrite.Appended&&
                await queue.CancelQueuedAsync(id,ticket),"internal free-entry ranked queue accepted without wallet");
            _=new GameRoom(Guid.NewGuid(),"FREEFIX","free",id,30,ClassicRules.ImmutableId);
        }
        await CheckFreeQueue(account);await CheckFreeQueue(other);
        assert(before.SequenceEqual(await ledger.ReadAuthorizedAsync(account))&&(await ledger.ReadAuthorizedAsync(other)).Count==0,
            "funded and unknown-wallet account enter free or internal ranked queue without debit or balance initialization");
        await using var audit=new NpgsqlCommand("""
            SELECT count(*),sum(delta) FROM wallet_ledger_v1 WHERE account_id=@account AND currency=1
            """,c);audit.Parameters.AddWithValue("account",account);
        await using var r=await audit.ExecuteReaderAsync();
        assert(await r.ReadAsync()&&r.GetInt64(0)==8&&r.GetDecimal(1)==200,"ledger sum reconciles to durable balance");
    }
}
