using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

internal enum CosmeticWrite { Appended, AlreadyRecorded, Conflict }
internal sealed record AuthorizedCosmeticGrant(Guid EvidenceId,Guid AccountId,string Revision,string ItemId,string Kind,
    DateTimeOffset GrantedAt,DateTimeOffset? ExpiresAt);
internal sealed record CosmeticInventoryItem(Guid EvidenceId,string Revision,string ItemId,string Kind,string AssetKey,
    DateTimeOffset GrantedAt,DateTimeOffset? ExpiresAt,bool Equipped);

// Internal, already authorized decorative entitlements. A catalog listing alone is
// not ownership. This adapter cannot charge, grant gameplay benefits or affect queues.
internal sealed class PostgresCosmeticInventory(string connectionString)
{
    private static bool Key(string? s)=>SponsoredSkinSnapshot.ValidSkinId(s);
    private static bool Time(DateTimeOffset t)=>t!=default&&t.Offset==TimeSpan.Zero&&t.Ticks%10==0;
    private static bool OptionalTime(DateTimeOffset? t)=>!t.HasValue||Time(t.Value);

    public async Task<CosmeticWrite> RegisterAsync(string revision,CosmeticCatalogItem item,CancellationToken ct=default)
    {
        if(!Key(revision)||!Key(item.Id)||!Key(item.AssetKey)||item.StarterSelectable||
            item.Kind is not(CosmeticCatalog.Avatar or CosmeticCatalog.CardBack or CosmeticCatalog.Table)||
            !OptionalTime(item.AvailableFrom)||!OptionalTime(item.AvailableUntil)||
            (item.AvailableFrom is { } from&&item.AvailableUntil is { } until&&until<=from)) return CosmeticWrite.Conflict;
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await using(var add=new NpgsqlCommand("""
            INSERT INTO cosmetic_catalog_versions_v1(revision,item_id,kind,asset_key,available_from,available_until)
            VALUES(@revision,@item,@kind,@asset,@from,@until) ON CONFLICT DO NOTHING
            """,c,tx))
        {
            add.Parameters.AddWithValue("revision",revision);add.Parameters.AddWithValue("item",item.Id);
            add.Parameters.AddWithValue("kind",item.Kind);add.Parameters.AddWithValue("asset",item.AssetKey);
            add.Parameters.Add("from",NpgsqlDbType.TimestampTz).Value=(object?)item.AvailableFrom??DBNull.Value;
            add.Parameters.Add("until",NpgsqlDbType.TimestampTz).Value=(object?)item.AvailableUntil??DBNull.Value;
            if(await add.ExecuteNonQueryAsync(ct)==1){await tx.CommitAsync(ct);return CosmeticWrite.Appended;}
        }
        await using var read=new NpgsqlCommand("""
            SELECT kind,asset_key,available_from,available_until FROM cosmetic_catalog_versions_v1 WHERE revision=@revision AND item_id=@item
            """,c,tx);read.Parameters.AddWithValue("revision",revision);read.Parameters.AddWithValue("item",item.Id);
        await using var r=await read.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct)) return CosmeticWrite.Conflict;
        DateTimeOffset? fromDb=r.IsDBNull(2)?null:r.GetFieldValue<DateTimeOffset>(2);
        DateTimeOffset? untilDb=r.IsDBNull(3)?null:r.GetFieldValue<DateTimeOffset>(3);
        return r.GetString(0)==item.Kind&&r.GetString(1)==item.AssetKey&&fromDb==item.AvailableFrom&&untilDb==item.AvailableUntil
            ?CosmeticWrite.AlreadyRecorded:CosmeticWrite.Conflict;
    }

    public async Task<CosmeticWrite> GrantAsync(AuthorizedCosmeticGrant grant,CancellationToken ct=default)
    {
        if(grant.EvidenceId==Guid.Empty||grant.AccountId==Guid.Empty||!Key(grant.Revision)||!Key(grant.ItemId)||
            grant.Kind is not(CosmeticCatalog.Avatar or CosmeticCatalog.CardBack or CosmeticCatalog.Table)||
            !Time(grant.GrantedAt)||!OptionalTime(grant.ExpiresAt)||(grant.ExpiresAt is { } end&&end<=grant.GrantedAt))
            return CosmeticWrite.Conflict;
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await using(var l=new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key,0))",c,tx))
        {l.Parameters.AddWithValue("key",$"cosmetic-v1:{grant.EvidenceId:N}");await l.ExecuteNonQueryAsync(ct);}
        await using(var read=new NpgsqlCommand("""
            SELECT account_id,revision,item_id,kind,granted_at,expires_at FROM cosmetic_entitlements_v1 WHERE evidence_id=@evidence
            """,c,tx))
        {
            read.Parameters.AddWithValue("evidence",grant.EvidenceId);await using var r=await read.ExecuteReaderAsync(ct);
            if(await r.ReadAsync(ct))
            {
                var prior=new AuthorizedCosmeticGrant(grant.EvidenceId,r.GetGuid(0),r.GetString(1),r.GetString(2),r.GetString(3),
                    r.GetFieldValue<DateTimeOffset>(4),r.IsDBNull(5)?null:r.GetFieldValue<DateTimeOffset>(5));
                return prior==grant?CosmeticWrite.AlreadyRecorded:CosmeticWrite.Conflict;
            }
        }
        await using(var add=new NpgsqlCommand("""
            INSERT INTO cosmetic_entitlements_v1(evidence_id,account_id,revision,item_id,kind,granted_at,expires_at)
            SELECT @evidence,a.id,c.revision,c.item_id,c.kind,@granted,@expires
            FROM cosmetic_catalog_versions_v1 c CROSS JOIN accounts a
            WHERE a.id=@account AND c.revision=@revision AND c.item_id=@item AND c.kind=@kind
              AND (c.available_from IS NULL OR c.available_from<=@granted)
              AND (c.available_until IS NULL OR c.available_until>@granted)
            ON CONFLICT DO NOTHING
            """,c,tx))
        {
            add.Parameters.AddWithValue("evidence",grant.EvidenceId);add.Parameters.AddWithValue("account",grant.AccountId);
            add.Parameters.AddWithValue("revision",grant.Revision);add.Parameters.AddWithValue("item",grant.ItemId);
            add.Parameters.AddWithValue("kind",grant.Kind);add.Parameters.AddWithValue("granted",grant.GrantedAt);
            add.Parameters.Add("expires",NpgsqlDbType.TimestampTz).Value=(object?)grant.ExpiresAt??DBNull.Value;
            if(await add.ExecuteNonQueryAsync(ct)!=1) return CosmeticWrite.Conflict;
        }
        await tx.CommitAsync(ct);return CosmeticWrite.Appended;
    }

    // Only an authenticated account may reach this method. The expiry check is
    // authoritative at selection and again at presentation, even after restart.
    public async Task<bool> EquipAsync(Guid account,Guid evidence,DateTimeOffset now,CancellationToken ct=default)
    {
        if(account==Guid.Empty||evidence==Guid.Empty||!Time(now)) return false;
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand("""
            INSERT INTO cosmetic_equipment_v1(account_id,kind,evidence_id,equipped_at)
            SELECT account_id,kind,evidence_id,@now FROM cosmetic_entitlements_v1
            WHERE account_id=@account AND evidence_id=@evidence AND granted_at<=@now AND (expires_at IS NULL OR expires_at>@now)
            ON CONFLICT(account_id,kind) DO UPDATE SET evidence_id=excluded.evidence_id,equipped_at=excluded.equipped_at
            WHERE cosmetic_equipment_v1.equipped_at<=excluded.equipped_at
            """,c);
        cmd.Parameters.AddWithValue("account",account);cmd.Parameters.AddWithValue("evidence",evidence);
        cmd.Parameters.AddWithValue("now",now);return await cmd.ExecuteNonQueryAsync(ct)==1;
    }

    public async Task<IReadOnlyList<CosmeticInventoryItem>> ReadAuthorizedAsync(Guid account,DateTimeOffset now,CancellationToken ct=default)
    {
        if(account==Guid.Empty||!Time(now)) return [];
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand("""
            SELECT e.evidence_id,e.revision,e.item_id,e.kind,c.asset_key,e.granted_at,e.expires_at,
              COALESCE(q.evidence_id=e.evidence_id AND q.equipped_at<=@now,false)
            FROM cosmetic_entitlements_v1 e JOIN cosmetic_catalog_versions_v1 c USING(revision,item_id,kind)
            LEFT JOIN cosmetic_equipment_v1 q ON q.account_id=e.account_id AND q.kind=e.kind
            WHERE e.account_id=@account AND e.granted_at<=@now AND (e.expires_at IS NULL OR e.expires_at>@now)
            ORDER BY e.kind,e.item_id,e.evidence_id
            """,c);cmd.Parameters.AddWithValue("account",account);cmd.Parameters.AddWithValue("now",now);
        var items=new List<CosmeticInventoryItem>();await using var r=await cmd.ExecuteReaderAsync(ct);
        while(await r.ReadAsync(ct)) items.Add(new(r.GetGuid(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),
            r.GetFieldValue<DateTimeOffset>(5),r.IsDBNull(6)?null:r.GetFieldValue<DateTimeOffset>(6),r.GetBoolean(7)));
        return items.AsReadOnly();
    }
}
