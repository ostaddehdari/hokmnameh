using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

// Trusted, already authorized game-currency postings only. No payment provider,
// public mutation, automatic grant, exchange, withdrawal or real money.
// Canonical evidence lock protects cross-account/currency collisions. The balance
// and immutable posting change together; a failed or replayed write does not mint.
internal sealed class PostgresWalletLedger(string connectionString)
{
    public async Task<WalletLedgerPlan> ApplyAsync(WalletLedgerReceipt receipt,CancellationToken ct=default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        try
        {
            var plan=await AppendInTransactionAsync(c,tx,receipt,ct);
            if(plan.Decision==WalletLedgerWriteDecision.Append) await tx.CommitAsync(ct);
            return plan;
        }
        catch(PostgresException e) when(e.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation)
        {return new(WalletLedgerWriteDecision.Conflict);}
    }

    // Caller owns transaction and must roll it back on any non-Append result or
    // exception. Enables atomic budget+ledger settlement without a commit gap.
    internal static async Task<WalletLedgerPlan> AppendInTransactionAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        WalletLedgerReceipt receipt,CancellationToken ct)
    {
        await using(var l=new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key,0))",c,tx))
        {
            l.Parameters.AddWithValue("key",$"wallet-v1:{receipt.Key.EvidenceId:N}");await l.ExecuteNonQueryAsync(ct);
        }
        var history=await Rows(c,tx,receipt.Key,ct);
        var original=receipt.Key.IsCompensation?await Rows(c,tx,new(receipt.Key.EvidenceId,false),ct):null;
        // Lazy zero initialization is confined to the same transaction, not a grant.
        await using(var init=new NpgsqlCommand("""
            INSERT INTO wallet_balances_v1(account_id,currency)
            SELECT id,@currency FROM accounts WHERE id=@account ON CONFLICT DO NOTHING
            """,c,tx))
        {
            Bind(init,receipt.AccountId,receipt.Currency);await init.ExecuteNonQueryAsync(ct);
        }
        WalletLockedBalance? wallet=null;long version=0;
        await using(var read=new NpgsqlCommand("""
            SELECT balance,version FROM wallet_balances_v1 WHERE account_id=@account AND currency=@currency FOR UPDATE
            """,c,tx))
        {
            Bind(read,receipt.AccountId,receipt.Currency);await using var r=await read.ExecuteReaderAsync(ct);
            if(await r.ReadAsync(ct)){wallet=new(receipt.AccountId,receipt.Currency,r.GetInt64(0));version=r.GetInt64(1);}
        }
        var plan=receipt.CompareLockedState(history,wallet,original);
        if(plan.Decision!=WalletLedgerWriteDecision.Append) return plan;
        if(plan.Row is not { } row||version==long.MaxValue||row.PolicyVersion.Length>128) return new(WalletLedgerWriteDecision.Conflict);
        await using(var add=new NpgsqlCommand("""
            INSERT INTO wallet_ledger_v1(evidence_id,is_compensation,account_id,currency,delta,policy_version,
                correction_evidence_id,balance_before,balance_after,balance_version)
            VALUES(@evidence,@compensation,@account,@currency,@delta,@policy,@correction,@before,@after,@next)
            """,c,tx))
        {
            add.Parameters.AddWithValue("evidence",row.Key.EvidenceId);add.Parameters.AddWithValue("compensation",row.Key.IsCompensation);
            Bind(add,row.AccountId,row.Currency);add.Parameters.AddWithValue("delta",row.Delta);
            add.Parameters.AddWithValue("policy",row.PolicyVersion);
            add.Parameters.Add("correction",NpgsqlDbType.Uuid).Value=(object?)row.CorrectionEvidenceId??DBNull.Value;
            add.Parameters.AddWithValue("before",row.BalanceBefore);add.Parameters.AddWithValue("after",row.BalanceAfter);
            add.Parameters.AddWithValue("next",version+1);
            if(await add.ExecuteNonQueryAsync(ct)!=1) return new(WalletLedgerWriteDecision.Conflict);
        }
        await using(var update=new NpgsqlCommand("""
            UPDATE wallet_balances_v1 SET balance=@after,version=@next
            WHERE account_id=@account AND currency=@currency AND balance=@before AND version=@prior
            """,c,tx))
        {
            Bind(update,row.AccountId,row.Currency);update.Parameters.AddWithValue("after",row.BalanceAfter);
            update.Parameters.AddWithValue("next",version+1);update.Parameters.AddWithValue("before",row.BalanceBefore);
            update.Parameters.AddWithValue("prior",version);
            if(await update.ExecuteNonQueryAsync(ct)!=1) return new(WalletLedgerWriteDecision.Conflict);
        }
        return plan;
    }

    // Account authorization precedes this call; missing rows are unknown, not
    // a fabricated balance. Never return another account's wallet.
    public async Task<IReadOnlyList<WalletLockedBalance>> ReadAuthorizedAsync(Guid account,CancellationToken ct=default)
    {
        if(account==Guid.Empty) return [];
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand("""
            SELECT currency,balance FROM wallet_balances_v1 WHERE account_id=@account ORDER BY currency
            """,c);cmd.Parameters.AddWithValue("account",account);
        var result=new List<WalletLockedBalance>();await using var r=await cmd.ExecuteReaderAsync(ct);
        while(await r.ReadAsync(ct)) result.Add(new(account,(WalletCurrency)r.GetInt16(0),r.GetInt64(1)));
        return result.AsReadOnly();
    }

    private static async Task<List<WalletLedgerRow>> Rows(NpgsqlConnection c,NpgsqlTransaction tx,WalletLedgerKey key,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("""
            SELECT account_id,currency,delta,policy_version,correction_evidence_id,balance_before,balance_after
            FROM wallet_ledger_v1 WHERE evidence_id=@evidence AND is_compensation=@compensation
            """,c,tx);
        cmd.Parameters.AddWithValue("evidence",key.EvidenceId);cmd.Parameters.AddWithValue("compensation",key.IsCompensation);
        var result=new List<WalletLedgerRow>();await using var r=await cmd.ExecuteReaderAsync(ct);
        while(await r.ReadAsync(ct)) result.Add(new(key,r.GetGuid(0),(WalletCurrency)r.GetInt16(1),r.GetInt64(2),
            r.GetString(3),r.IsDBNull(4)?null:r.GetGuid(4),r.GetInt64(5),r.GetInt64(6)));
        return result;
    }

    private static void Bind(NpgsqlCommand cmd,Guid account,WalletCurrency currency)
    {cmd.Parameters.AddWithValue("account",account);cmd.Parameters.AddWithValue("currency",(short)currency);}
}
