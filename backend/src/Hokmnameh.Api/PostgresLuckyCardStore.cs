using Npgsql;
namespace Hokmnameh.Api;

internal enum LuckyChargeDecision { Applied, Replay, NotEligible, CycleFull, Conflict }
internal sealed record LuckyChargeView(Guid CycleId,int Charged,int Required,string Policy,DateTimeOffset? ReadyAt);
internal readonly record struct LuckyChargeResult(LuckyChargeDecision Decision,LuckyChargeView? State=null);
internal sealed record LuckyPoolDefinition(Guid PoolId,DateTimeOffset OpensAt,string Revision,string CosmeticId,string Kind,int Capacity);
internal sealed record LuckyPoolView(Guid PoolId,DateTimeOffset OpensAt,DateTimeOffset ClosesAt,string CosmeticId,string Kind,int Capacity,int Remaining);

// Internal trusted sources only. No public grant, purchase, wallet conversion or random paid draw.
// A busy ready cycle does not secretly bank additional charge. A claim closes it once.
internal sealed class PostgresLuckyCardStore(string connectionString)
{
    private static bool Utc(DateTimeOffset t)=>t!=default&&t.Offset==TimeSpan.Zero&&t.Ticks%10==0;
    public async Task<LuckyChargeResult> ChargeAsync(Guid account,LuckyCardMatchEvidence evidence,
        string policy,int required,CancellationToken ct=default)
    {
        var candidate=LuckyCardChargeEligibility.Evaluate(account,evidence);
        if(candidate==null) return new(LuckyChargeDecision.NotEligible);
        if(string.IsNullOrWhiteSpace(policy)||policy.Length>128||required is <1 or >1000||!Utc(candidate.AdjudicatedAt))
            return new(LuckyChargeDecision.Conflict);
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await LockAccount(c,tx,account,ct);
        if(!await PostgresMatchSoftCoinBudget.MatchVerified(c,tx,evidence.Result,ct)) return new(LuckyChargeDecision.Conflict);
        await using(var old=new NpgsqlCommand("""
            SELECT cy.cycle_id,cy.charged,cy.required_charges,cy.policy_version,cy.ready_at,ch.result_id,ch.adjudicated_at
            FROM lucky_card_charges_v1 ch JOIN lucky_card_cycles_v1 cy USING(cycle_id,account_id)
            WHERE ch.account_id=@a AND ch.match_id=@m
            """,c,tx))
        {
            old.Parameters.AddWithValue("a",account);old.Parameters.AddWithValue("m",candidate.Key.MatchId);
            await using var r=await old.ExecuteReaderAsync(ct);
            if(await r.ReadAsync(ct))
            {
                var view=ReadView(r);
                return view.Required==required&&view.Policy==policy&&r.GetGuid(5)==candidate.ResultId&&
                    r.GetFieldValue<DateTimeOffset>(6)==candidate.AdjudicatedAt
                    ?new(LuckyChargeDecision.Replay,view):new(LuckyChargeDecision.Conflict);
            }
        }
        // A delayed receipt from before a previously claimed cycle cannot refill a new one.
        await using(var last=new NpgsqlCommand("SELECT max(claimed_at) FROM lucky_card_cycles_v1 WHERE account_id=@a",c,tx))
        {
            last.Parameters.AddWithValue("a",account);await using var r=await last.ExecuteReaderAsync(ct);
            if(await r.ReadAsync(ct)&&!r.IsDBNull(0)&&candidate.AdjudicatedAt<=r.GetFieldValue<DateTimeOffset>(0))
                return new(LuckyChargeDecision.Conflict);
        }
        LuckyChargeView? cycle=null;
        await using(var current=new NpgsqlCommand("""
            SELECT cycle_id,charged,required_charges,policy_version,ready_at FROM lucky_card_cycles_v1
            WHERE account_id=@a AND claimed_at IS NULL FOR UPDATE
            """,c,tx))
        {
            current.Parameters.AddWithValue("a",account);await using var r=await current.ExecuteReaderAsync(ct);
            if(await r.ReadAsync(ct)) cycle=ReadView(r);
        }
        if(cycle!=null&&(cycle.Policy!=policy||cycle.Required!=required)) return new(LuckyChargeDecision.Conflict);
        if(cycle?.ReadyAt!=null) return new(LuckyChargeDecision.CycleFull,cycle);
        Guid cycleId=cycle?.CycleId??Guid.NewGuid();
        if(cycle==null)
        {
            await using var create=new NpgsqlCommand("""
                INSERT INTO lucky_card_cycles_v1(cycle_id,account_id,policy_version,required_charges,charged)
                VALUES(@cy,@a,@p,@required,0)
                """,c,tx);
            create.Parameters.AddWithValue("cy",cycleId);create.Parameters.AddWithValue("a",account);
            create.Parameters.AddWithValue("p",policy);create.Parameters.AddWithValue("required",required);
            await create.ExecuteNonQueryAsync(ct);
        }
        await using(var add=new NpgsqlCommand("""
            INSERT INTO lucky_card_charges_v1(account_id,match_id,cycle_id,result_id,adjudicated_at)
            VALUES(@a,@m,@cy,@r,@at)
            """,c,tx))
        {
            add.Parameters.AddWithValue("a",account);add.Parameters.AddWithValue("m",candidate.Key.MatchId);
            add.Parameters.AddWithValue("cy",cycleId);add.Parameters.AddWithValue("r",candidate.ResultId);
            add.Parameters.AddWithValue("at",candidate.AdjudicatedAt);await add.ExecuteNonQueryAsync(ct);
        }
        LuckyChargeView result;
        await using(var update=new NpgsqlCommand("""
            UPDATE lucky_card_cycles_v1 SET charged=charged+1,
              ready_at=CASE WHEN charged+1=required_charges THEN clock_timestamp() ELSE NULL END
            WHERE cycle_id=@cy AND charged<required_charges AND claimed_at IS NULL
            RETURNING cycle_id,charged,required_charges,policy_version,ready_at
            """,c,tx))
        {
            update.Parameters.AddWithValue("cy",cycleId);await using var r=await update.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct)) return new(LuckyChargeDecision.Conflict);
            result=ReadView(r);
        }
        await tx.CommitAsync(ct);return new(LuckyChargeDecision.Applied,result);
    }

    public async Task<LuckyChargeView?> ReadAuthorizedAsync(Guid account,CancellationToken ct=default)
    {
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand("""
            SELECT cycle_id,charged,required_charges,policy_version,ready_at FROM lucky_card_cycles_v1
            WHERE account_id=@a AND claimed_at IS NULL
            """,c);cmd.Parameters.AddWithValue("a",account);await using var r=await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)?ReadView(r):null;
    }

    // Approved pool only. One disclosed cosmetic, daily UTC window, fixed capacity;
    // no probability lottery and no paid entry. The outcome is deterministic if eligible and available.
    public async Task<CosmeticWrite> RegisterPoolAsync(LuckyPoolDefinition pool,CancellationToken ct=default)
    {
        if(pool.PoolId==Guid.Empty||!Utc(pool.OpensAt)||pool.OpensAt.TimeOfDay!=TimeSpan.Zero||
            pool.OpensAt>DateTimeOffset.MaxValue.AddDays(-1)||pool.Capacity is <1 or >10000||
            !SponsoredSkinSnapshot.ValidSkinId(pool.Revision)||!SponsoredSkinSnapshot.ValidSkinId(pool.CosmeticId)||
            pool.Kind is not("avatar" or "card-back" or "table")) return CosmeticWrite.Conflict;
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await using(var add=new NpgsqlCommand("""
            INSERT INTO lucky_card_pools_v1(pool_id,opens_at,revision,item_id,kind,capacity)
            SELECT @id,@open,revision,item_id,kind,@cap FROM cosmetic_catalog_versions_v1
            WHERE revision=@rev AND item_id=@item AND kind=@kind
              AND (available_from IS NULL OR available_from<=@open)
              AND (available_until IS NULL OR available_until>=@close)
            ON CONFLICT DO NOTHING
            """,c,tx))
        {
            add.Parameters.AddWithValue("id",pool.PoolId);add.Parameters.AddWithValue("open",pool.OpensAt);
            add.Parameters.AddWithValue("close",pool.OpensAt.AddDays(1));add.Parameters.AddWithValue("cap",pool.Capacity);
            add.Parameters.AddWithValue("rev",pool.Revision);add.Parameters.AddWithValue("item",pool.CosmeticId);
            add.Parameters.AddWithValue("kind",pool.Kind);
            if(await add.ExecuteNonQueryAsync(ct)==1){await tx.CommitAsync(ct);return CosmeticWrite.Appended;}
        }
        await using var read=new NpgsqlCommand("""
            SELECT opens_at,revision,item_id,kind,capacity FROM lucky_card_pools_v1 WHERE pool_id=@id
            """,c,tx);read.Parameters.AddWithValue("id",pool.PoolId);await using var r=await read.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)&&new LuckyPoolDefinition(pool.PoolId,r.GetFieldValue<DateTimeOffset>(0),r.GetString(1),
            r.GetString(2),r.GetString(3),r.GetInt32(4))==pool?CosmeticWrite.AlreadyRecorded:CosmeticWrite.Conflict;
    }

    public async Task<LuckyPoolView?> ReadPoolAsync(Guid poolId,CancellationToken ct=default)
    {
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand("""
            SELECT p.opens_at,p.item_id,p.kind,p.capacity,p.capacity-count(c.cycle_id)::integer
            FROM lucky_card_pools_v1 p LEFT JOIN lucky_card_claims_v1 c USING(pool_id)
            WHERE p.pool_id=@id GROUP BY p.pool_id
            """,c);cmd.Parameters.AddWithValue("id",poolId);await using var r=await cmd.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct)) return null;
        var start=r.GetFieldValue<DateTimeOffset>(0);
        return new(poolId,start,start.AddDays(1),r.GetString(1),r.GetString(2),r.GetInt32(3),r.GetInt32(4));
    }

    public async Task<LuckyCardClaimPlan> ClaimAsync(Guid account,Guid cycleId,Guid poolId,CancellationToken ct=default)
    {
        if(account==Guid.Empty||cycleId==Guid.Empty||poolId==Guid.Empty) return new(LuckyCardClaimDecision.Conflict);
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await LockAccount(c,tx,account,ct);
        DateTimeOffset ready;
        await using(var cycle=new NpgsqlCommand("""
            SELECT ready_at FROM lucky_card_cycles_v1 WHERE account_id=@a AND cycle_id=@cy FOR UPDATE
            """,c,tx))
        {
            cycle.Parameters.AddWithValue("a",account);cycle.Parameters.AddWithValue("cy",cycleId);
            await using var r=await cycle.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct)||r.IsDBNull(0)) return new(LuckyCardClaimDecision.Conflict);
            ready=r.GetFieldValue<DateTimeOffset>(0);
        }
        LuckyPoolDefinition definition;
        await using(var pool=new NpgsqlCommand("""
            SELECT opens_at,revision,item_id,kind,capacity FROM lucky_card_pools_v1 WHERE pool_id=@p FOR UPDATE
            """,c,tx))
        {
            pool.Parameters.AddWithValue("p",poolId);await using var r=await pool.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct)) return new(LuckyCardClaimDecision.Conflict);
            definition=new(poolId,r.GetFieldValue<DateTimeOffset>(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetInt32(4));
        }
        DateTimeOffset now;
        await using(var clock=new NpgsqlCommand("SELECT clock_timestamp()",c,tx))
        {await using var r=await clock.ExecuteReaderAsync(ct);await r.ReadAsync(ct);now=r.GetFieldValue<DateTimeOffset>(0);}
        var all=new List<LuckyCardCosmeticGrant>();
        await using(var prior=new NpgsqlCommand("""
            SELECT account_id,cycle_id,pool_id,cosmetic_id,claimed_at,expires_before
            FROM lucky_card_claims_v1 WHERE pool_id=@p OR cycle_id=@cy
            """,c,tx))
        {
            prior.Parameters.AddWithValue("p",poolId);prior.Parameters.AddWithValue("cy",cycleId);
            await using var r=await prior.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))
                all.Add(new(r.GetGuid(0),r.GetGuid(1),r.GetGuid(2),r.GetString(3),
                    r.GetFieldValue<DateTimeOffset>(4),r.GetFieldValue<DateTimeOffset>(5)));
        }
        var plan=LuckyCardCosmeticClaim.Plan(account,new(account,cycleId,ready),
            new(poolId,definition.OpensAt,definition.CosmeticId,definition.Capacity),now,
            all.Where(x=>x.CycleId==cycleId).ToArray(),all.Where(x=>x.PoolId==poolId).ToArray());
        if(plan.Decision!=LuckyCardClaimDecision.Proposed||plan.Grant is not { } grant) return plan;
        // Atomically insert the entitlement, unique cycle claim and closure.
        // A collision of canonical evidence is a conflict, never a second award.
        await using(var entitlement=new NpgsqlCommand("""
            INSERT INTO cosmetic_entitlements_v1(evidence_id,account_id,revision,item_id,kind,granted_at,expires_at)
            VALUES(@cy,@a,@rev,@item,@kind,@now,@expire) ON CONFLICT DO NOTHING
            """,c,tx))
        {
            entitlement.Parameters.AddWithValue("cy",cycleId);entitlement.Parameters.AddWithValue("a",account);
            entitlement.Parameters.AddWithValue("rev",definition.Revision);entitlement.Parameters.AddWithValue("item",definition.CosmeticId);
            entitlement.Parameters.AddWithValue("kind",definition.Kind);entitlement.Parameters.AddWithValue("now",grant.ClaimedAt);
            entitlement.Parameters.AddWithValue("expire",grant.ExpiresBefore);
            if(await entitlement.ExecuteNonQueryAsync(ct)!=1) return new(LuckyCardClaimDecision.Conflict);
        }
        await using(var insert=new NpgsqlCommand("""
            INSERT INTO lucky_card_claims_v1(cycle_id,account_id,pool_id,cosmetic_id,claimed_at,expires_before,entitlement_evidence_id)
            VALUES(@cy,@a,@p,@item,@now,@expire,@cy)
            """,c,tx))
        {
            insert.Parameters.AddWithValue("cy",cycleId);insert.Parameters.AddWithValue("a",account);
            insert.Parameters.AddWithValue("p",poolId);insert.Parameters.AddWithValue("item",definition.CosmeticId);
            insert.Parameters.AddWithValue("now",grant.ClaimedAt);insert.Parameters.AddWithValue("expire",grant.ExpiresBefore);
            await insert.ExecuteNonQueryAsync(ct);
        }
        await using(var update=new NpgsqlCommand("""
            UPDATE lucky_card_cycles_v1 SET claimed_at=@now WHERE cycle_id=@cy AND claimed_at IS NULL
            """,c,tx))
        {
            update.Parameters.AddWithValue("now",grant.ClaimedAt);update.Parameters.AddWithValue("cy",cycleId);
            if(await update.ExecuteNonQueryAsync(ct)!=1) return new(LuckyCardClaimDecision.Conflict);
        }
        await tx.CommitAsync(ct);return new(LuckyCardClaimDecision.Applied,grant);
    }

    private static LuckyChargeView ReadView(NpgsqlDataReader r)=>new(r.GetGuid(0),r.GetInt32(1),r.GetInt32(2),r.GetString(3),
        r.IsDBNull(4)?null:r.GetFieldValue<DateTimeOffset>(4));
    private static async Task LockAccount(NpgsqlConnection c,NpgsqlTransaction tx,Guid account,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key,0))",c,tx);
        cmd.Parameters.AddWithValue("key",$"lucky-card-v1:{account:N}");await cmd.ExecuteNonQueryAsync(ct);
    }
}
