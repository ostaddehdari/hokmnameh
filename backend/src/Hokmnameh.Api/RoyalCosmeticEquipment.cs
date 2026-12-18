using System.Data;
using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

internal sealed record RoyalOwnedCosmetic(string RewardId,string RewardRevision,RoyalCosmeticKind Kind,string AssetKey,DateTimeOffset GrantedAt);
internal sealed record RoyalCosmeticSlot(RoyalCosmeticKind Kind,long Version,string? RewardId,string? RewardRevision);
internal sealed record RoyalCosmeticPage(IReadOnlyList<RoyalOwnedCosmetic> Items,IReadOnlyList<RoyalCosmeticSlot> Slots,RoyalContentRevision? Next);
internal enum RoyalEquipmentStatus { Changed, Unchanged, Stale, Unavailable, Invalid }
internal sealed record RoyalEquipmentResult(RoyalEquipmentStatus Status,RoyalCosmeticSlot? Slot);

// Purely cosmetic selection. No wallet, ranked rules, award, advertising or
// transfer adapter is called. Ownership survives unequip and registry archive.
internal sealed class RoyalCosmeticEquipment(string cs,TimeProvider? clock=null)
{
    private readonly TimeProvider _clock=clock??TimeProvider.System;
    internal static bool ValidRef(string? id,string? revision)=>
        id is null&&revision is null||
        id is {Length:>0 and <=256}&&revision is {Length:>0 and <=256}&&
        !string.IsNullOrWhiteSpace(id)&&!string.IsNullOrWhiteSpace(revision);

    internal async Task<RoyalCosmeticPage> ReadAsync(Guid account,int limit,string? afterId,string? afterRevision,CancellationToken ct=default)
    {
        if(account==Guid.Empty||limit is <1 or >100||!ValidRef(afterId,afterRevision))throw new ArgumentException("Invalid inventory query.");
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
        var items=new List<RoyalOwnedCosmetic>();
        var sql="""
            SELECT reward_id,reward_revision,reward_kind,asset_key,granted_at
            FROM royal_cosmetic_inventory_v1 WHERE account_id=@a
            """;
        if(afterId!=null)sql+=" AND (reward_id COLLATE \"C\",reward_revision COLLATE \"C\") > (@id,@revision)";
        sql+=" ORDER BY reward_id COLLATE \"C\",reward_revision COLLATE \"C\" LIMIT @lim";
        await using(var cmd=new NpgsqlCommand(sql,c,tx))
        {
            cmd.Parameters.AddWithValue("a",account);cmd.Parameters.AddWithValue("lim",limit+1);
            if(afterId!=null){cmd.Parameters.AddWithValue("id",afterId);cmd.Parameters.AddWithValue("revision",afterRevision!);}
            await using var r=await cmd.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))items.Add(new(r.GetString(0),r.GetString(1),(RoyalCosmeticKind)r.GetInt16(2),r.GetString(3),r.GetFieldValue<DateTimeOffset>(4)));
        }
        var slots=new List<RoyalCosmeticSlot>();
        await using(var cmd=new NpgsqlCommand("""
            SELECT reward_kind,slot_version,reward_id,reward_revision
            FROM royal_cosmetic_equipment_v1 WHERE account_id=@a ORDER BY reward_kind
            """,c,tx))
        {
            cmd.Parameters.AddWithValue("a",account);
            await using var r=await cmd.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))slots.Add(ReadSlot(r));
        }
        RoyalContentRevision? next=null;
        if(items.Count>limit){items.RemoveAt(limit);next=new(items[^1].RewardId,items[^1].RewardRevision);}
        await tx.CommitAsync(ct);return new(items,slots,next);
    }

    internal async Task<RoyalEquipmentResult> SetAsync(Guid account,RoyalCosmeticKind kind,long expectedVersion,string? id,string? revision,CancellationToken ct=default)
    {
        if(account==Guid.Empty||!Enum.IsDefined(kind)||expectedVersion<0||expectedVersion==long.MaxValue||!ValidRef(id,revision))
            return new(RoyalEquipmentStatus.Invalid,null);
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await using(var locked=new NpgsqlCommand("SELECT id FROM accounts WHERE id=@a FOR UPDATE",c,tx))
        {
            locked.Parameters.AddWithValue("a",account);
            if(await locked.ExecuteScalarAsync(ct)==null)return new(RoyalEquipmentStatus.Unavailable,null);
        }
        RoyalCosmeticSlot current=new(kind,0,null,null);
        await using(var read=new NpgsqlCommand("""
            SELECT reward_kind,slot_version,reward_id,reward_revision FROM royal_cosmetic_equipment_v1
            WHERE account_id=@a AND reward_kind=@k
            """,c,tx))
        {
            read.Parameters.AddWithValue("a",account);read.Parameters.AddWithValue("k",(short)kind);
            await using var r=await read.ExecuteReaderAsync(ct);if(await r.ReadAsync(ct))current=ReadSlot(r);
        }
        if(expectedVersion!=current.Version)return new(RoyalEquipmentStatus.Stale,current);
        if(id is not null)
        {
            await using var check=new NpgsqlCommand("""
                SELECT 1 FROM royal_cosmetic_inventory_v1
                WHERE account_id=@a AND reward_id=@id AND reward_revision=@rev AND reward_kind=@k
                """,c,tx);
            check.Parameters.AddWithValue("a",account);check.Parameters.AddWithValue("id",id);
            check.Parameters.AddWithValue("rev",revision!);check.Parameters.AddWithValue("k",(short)kind);
            if(await check.ExecuteScalarAsync(ct)==null)return new(RoyalEquipmentStatus.Unavailable,current);
        }
        if(current.RewardId==id&&current.RewardRevision==revision)return new(RoyalEquipmentStatus.Unchanged,current);
        await using(var write=new NpgsqlCommand("""
            INSERT INTO royal_cosmetic_equipment_v1(account_id,reward_kind,slot_version,reward_id,reward_revision,changed_at)
            VALUES(@a,@k,@v,@id,@rev,@now)
            ON CONFLICT(account_id,reward_kind) DO UPDATE SET slot_version=EXCLUDED.slot_version,
                reward_id=EXCLUDED.reward_id,reward_revision=EXCLUDED.reward_revision,changed_at=EXCLUDED.changed_at
            """,c,tx))
        {
            write.Parameters.AddWithValue("a",account);write.Parameters.AddWithValue("k",(short)kind);
            write.Parameters.AddWithValue("v",current.Version+1);
            write.Parameters.Add("id",NpgsqlDbType.Text).Value=(object?)id??DBNull.Value;
            write.Parameters.Add("rev",NpgsqlDbType.Text).Value=(object?)revision??DBNull.Value;
            write.Parameters.AddWithValue("now",_clock.GetUtcNow());
            if(await write.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Equipment write lost.");
        }
        await tx.CommitAsync(ct);
        return new(RoyalEquipmentStatus.Changed,new(kind,current.Version+1,id,revision));
    }
    private static RoyalCosmeticSlot ReadSlot(NpgsqlDataReader r)=>new((RoyalCosmeticKind)r.GetInt16(0),r.GetInt64(1),
        r.IsDBNull(2)?null:r.GetString(2),r.IsDBNull(3)?null:r.GetString(3));
}
