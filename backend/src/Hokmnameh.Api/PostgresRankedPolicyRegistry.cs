using Npgsql;
using NpgsqlTypes;
using System.Security.Cryptography;
using System.Text;

namespace Hokmnameh.Api;

internal enum RankedPolicyWrite { Appended, AlreadyRecorded, Conflict }
internal sealed record RankedPolicyRehearsalSnapshot(long Revision,string Version,string Body)
{
    internal RankedPolicyDraft Definition=>RankedPolicyDraft.Thaw(Body);
}

// Internal author/reviewer identities must already be authorized. The only pointer
// is a rehearsal pointer; this store cannot turn on ranked or affect active games.
// Published body is immutable by version; returned snapshot survives later rollback.
internal sealed class PostgresRankedPolicyRegistry(string connectionString)
{
    public async Task<RankedPolicyWrite> RegisterAsync(RankedPolicyDraft draft,Guid author,CancellationToken ct=default)
    {
        if(author==Guid.Empty||string.IsNullOrWhiteSpace(draft.Version)||draft.Version.Length>64) return RankedPolicyWrite.Conflict;
        string body;
        try{body=draft.Freeze();}catch(ArgumentException){return RankedPolicyWrite.Conflict;}
        if(body.Length>32768) return RankedPolicyWrite.Conflict;
        var hash=SHA256.HashData(Encoding.UTF8.GetBytes(body));
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await using(var add=new NpgsqlCommand("""
            INSERT INTO ranked_policy_rehearsal_versions_v1(version,body,author_id,body_hash)
            VALUES(@version,@body,@author,@hash) ON CONFLICT DO NOTHING
            """,c,tx))
        {
            add.Parameters.AddWithValue("version",draft.Version);add.Parameters.AddWithValue("body",body);
            add.Parameters.AddWithValue("author",author);add.Parameters.AddWithValue("hash",hash);
            if(await add.ExecuteNonQueryAsync(ct)==1){await tx.CommitAsync(ct);return RankedPolicyWrite.Appended;}
        }
        await using var read=new NpgsqlCommand("SELECT author_id,body_hash FROM ranked_policy_rehearsal_versions_v1 WHERE version=@version",c,tx);
        read.Parameters.AddWithValue("version",draft.Version);await using var r=await read.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)&&r.GetGuid(0)==author&&CryptographicOperations.FixedTimeEquals((byte[])r.GetValue(1),hash)
            ?RankedPolicyWrite.AlreadyRecorded:RankedPolicyWrite.Conflict;
    }

    // Trusted completed synthetic run receipt, not a field supplied by a player.
    public async Task<RankedPolicyWrite> RecordDryRunAsync(string version,Guid receipt,int executedCases,CancellationToken ct=default)
    {
        if(receipt==Guid.Empty||executedCases is <1 or >100000) return RankedPolicyWrite.Conflict;
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await using(var read=new NpgsqlCommand("""
            SELECT body,dry_run_id,dry_run_cases FROM ranked_policy_rehearsal_versions_v1 WHERE version=@version FOR UPDATE
            """,c,tx))
        {
            read.Parameters.AddWithValue("version",version);await using var r=await read.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct)||RankedPolicyDraft.Thaw(r.GetString(0)).Build() is null) return RankedPolicyWrite.Conflict;
            if(!r.IsDBNull(1)) return r.GetGuid(1)==receipt&&r.GetInt32(2)==executedCases
                ?RankedPolicyWrite.AlreadyRecorded:RankedPolicyWrite.Conflict;
        }
        try
        {
            await using var add=new NpgsqlCommand("""
                UPDATE ranked_policy_rehearsal_versions_v1 SET dry_run_id=@receipt,dry_run_cases=@cases
                WHERE version=@version AND dry_run_id IS NULL
                """,c,tx);
            add.Parameters.AddWithValue("version",version);add.Parameters.AddWithValue("receipt",receipt);
            add.Parameters.AddWithValue("cases",executedCases);
            if(await add.ExecuteNonQueryAsync(ct)!=1) return RankedPolicyWrite.Conflict;
            await tx.CommitAsync(ct);return RankedPolicyWrite.Appended;
        }
        catch(PostgresException e) when(e.SqlState==PostgresErrorCodes.UniqueViolation){return RankedPolicyWrite.Conflict;}
    }

    public async Task<RankedPolicyWrite> MoveRehearsalPointerAsync(Guid receipt,Guid reviewer,long expectedRevision,
        string version,bool rollback,CancellationToken ct=default)
    {
        if(receipt==Guid.Empty||reviewer==Guid.Empty||expectedRevision<0||expectedRevision==long.MaxValue) return RankedPolicyWrite.Conflict;
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        long revision;string? prior;
        await using(var row=new NpgsqlCommand("SELECT revision,version FROM ranked_policy_rehearsal_pointer_v1 WHERE singleton FOR UPDATE",c,tx))
        {
            await using var r=await row.ExecuteReaderAsync(ct);if(!await r.ReadAsync(ct)) return RankedPolicyWrite.Conflict;
            revision=r.GetInt64(0);prior=r.IsDBNull(1)?null:r.GetString(1);
        }
        var action=rollback?"rollback-rehearsal":"publish-rehearsal";
        await using(var retry=new NpgsqlCommand("""
            SELECT revision,to_version,action,reviewer_id FROM ranked_policy_rehearsal_transitions_v1 WHERE receipt_id=@receipt
            """,c,tx))
        {
            retry.Parameters.AddWithValue("receipt",receipt);await using var r=await retry.ExecuteReaderAsync(ct);
            if(await r.ReadAsync(ct)) return r.GetInt64(0)==expectedRevision+1&&r.GetString(1)==version&&
                r.GetString(2)==action&&r.GetGuid(3)==reviewer?RankedPolicyWrite.AlreadyRecorded:RankedPolicyWrite.Conflict;
        }
        if(revision!=expectedRevision||prior==version) return RankedPolicyWrite.Conflict;
        await using(var target=new NpgsqlCommand("""
            SELECT author_id,body,dry_run_id FROM ranked_policy_rehearsal_versions_v1 WHERE version=@version
            """,c,tx))
        {
            target.Parameters.AddWithValue("version",version);await using var r=await target.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct)||r.GetGuid(0)==reviewer||r.IsDBNull(2)||RankedPolicyDraft.Thaw(r.GetString(1)).Build() is null)
                return RankedPolicyWrite.Conflict;
        }
        if(rollback)
        {
            await using var check=new NpgsqlCommand("""
                SELECT 1 FROM ranked_policy_rehearsal_transitions_v1 WHERE to_version=@version LIMIT 1
                """,c,tx);check.Parameters.AddWithValue("version",version);
            if(await check.ExecuteScalarAsync(ct) is null) return RankedPolicyWrite.Conflict;
        }
        await using(var add=new NpgsqlCommand("""
            INSERT INTO ranked_policy_rehearsal_transitions_v1(receipt_id,revision,from_version,to_version,action,reviewer_id)
            VALUES(@receipt,@next,@prior,@version,@action,@reviewer);
            UPDATE ranked_policy_rehearsal_pointer_v1 SET revision=@next,version=@version WHERE singleton AND revision=@expected
            """,c,tx))
        {
            add.Parameters.AddWithValue("receipt",receipt);add.Parameters.AddWithValue("next",revision+1);
            add.Parameters.Add("prior",NpgsqlDbType.Text).Value=(object?)prior??DBNull.Value;
            add.Parameters.AddWithValue("version",version);add.Parameters.AddWithValue("action",action);
            add.Parameters.AddWithValue("reviewer",reviewer);add.Parameters.AddWithValue("expected",revision);
            if(await add.ExecuteNonQueryAsync(ct)!=2) return RankedPolicyWrite.Conflict;
        }
        await tx.CommitAsync(ct);return RankedPolicyWrite.Appended;
    }

    internal async Task<RankedPolicyDraft?> ReadVersionAsync(string version,CancellationToken ct=default)
    {
        if(string.IsNullOrWhiteSpace(version)||version.Length>64)return null;
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand("SELECT body FROM ranked_policy_rehearsal_versions_v1 WHERE version=@version",c);
        cmd.Parameters.AddWithValue("version",version);
        return await cmd.ExecuteScalarAsync(ct) is string body?RankedPolicyDraft.Thaw(body):null;
    }

    public async Task<RankedPolicyRehearsalSnapshot?> ReadPointerAsync(CancellationToken ct=default)
    {
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand("""
            SELECT p.revision,v.version,v.body FROM ranked_policy_rehearsal_pointer_v1 p
            JOIN ranked_policy_rehearsal_versions_v1 v ON v.version=p.version WHERE p.singleton
            """,c);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)?new(r.GetInt64(0),r.GetString(1),r.GetString(2)):null;
    }
}
