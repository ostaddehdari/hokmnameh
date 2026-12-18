namespace Hokmnameh.Api;

internal readonly record struct LuckyCardReadyCycle(Guid AccountId, Guid CycleId, DateTimeOffset ReadyAt);
internal readonly record struct LuckyCardCosmeticPool(Guid PoolId, DateTimeOffset OpensAt,
    string CosmeticId, int Capacity);
internal readonly record struct LuckyCardCosmeticGrant(Guid AccountId, Guid CycleId, Guid PoolId,
    string CosmeticId, DateTimeOffset ClaimedAt, DateTimeOffset ExpiresBefore);

internal enum LuckyCardClaimDecision { Proposed, Replay, Closed, Exhausted, Conflict, Applied }

internal readonly record struct LuckyCardClaimPlan(LuckyCardClaimDecision Decision,
    LuckyCardCosmeticGrant? Grant = null);

// Pre-persistence only. The caller must authorize the account, obtain a
// committed charged cycle and approved cosmetic pool, and lock both the
// global cycle and pool before reading complete committed claim snapshots.
// No draw, payment, coin posting, or inventory write is performed here.
internal static class LuckyCardCosmeticClaim
{
    internal static LuckyCardClaimPlan Plan(Guid authorizedAccount, LuckyCardReadyCycle cycle,
        LuckyCardCosmeticPool pool, DateTimeOffset now,
        IReadOnlyCollection<LuckyCardCosmeticGrant>? allClaimsForCycle,
        IReadOnlyCollection<LuckyCardCosmeticGrant>? allClaimsForPool)
    {
        if (authorizedAccount == Guid.Empty || cycle.AccountId != authorizedAccount ||
            cycle.CycleId == Guid.Empty || pool.PoolId == Guid.Empty ||
            string.IsNullOrWhiteSpace(pool.CosmeticId) || pool.Capacity <= 0 ||
            cycle.ReadyAt == default || cycle.ReadyAt.Offset != TimeSpan.Zero ||
            pool.OpensAt == default || pool.OpensAt.Offset != TimeSpan.Zero ||
            pool.OpensAt.TimeOfDay != TimeSpan.Zero || !CanAddDay(pool.OpensAt) ||
            now.Offset != TimeSpan.Zero || now < cycle.ReadyAt ||
            allClaimsForCycle is null || allClaimsForPool is null || allClaimsForCycle.Count > 1)
            return new(LuckyCardClaimDecision.Conflict);

        var closes = pool.OpensAt.AddDays(1);
        var distinctCycles = new HashSet<Guid>();
        LuckyCardCosmeticGrant? inPool = null;
        foreach (var grant in allClaimsForPool)
        {
            if (grant.AccountId == Guid.Empty || grant.CycleId == Guid.Empty || grant.PoolId != pool.PoolId ||
                !string.Equals(grant.CosmeticId, pool.CosmeticId, StringComparison.Ordinal) ||
                grant.ClaimedAt.Offset != TimeSpan.Zero || grant.ClaimedAt < pool.OpensAt || grant.ClaimedAt >= closes ||
                grant.ClaimedAt > now || !CanAddDay(grant.ClaimedAt) ||
                grant.ExpiresBefore.Offset != TimeSpan.Zero || grant.ExpiresBefore != grant.ClaimedAt.AddDays(1) ||
                !distinctCycles.Add(grant.CycleId))
                return new(LuckyCardClaimDecision.Conflict);
            if (grant.CycleId == cycle.CycleId) inPool = grant;
        }

        if (distinctCycles.Count > pool.Capacity) return new(LuckyCardClaimDecision.Conflict);
        if (allClaimsForCycle.Count == 1)
        {
            var existing = allClaimsForCycle.Single();
            return inPool == existing && existing.AccountId == authorizedAccount &&
                existing.ClaimedAt >= cycle.ReadyAt
                ? new(LuckyCardClaimDecision.Replay, existing) : new(LuckyCardClaimDecision.Conflict);
        }
        if (inPool.HasValue) return new(LuckyCardClaimDecision.Conflict);
        if (now < pool.OpensAt || now >= closes || !CanAddDay(now))
            return new(LuckyCardClaimDecision.Closed);
        if (distinctCycles.Count == pool.Capacity) return new(LuckyCardClaimDecision.Exhausted);

        return new(LuckyCardClaimDecision.Proposed,
            new LuckyCardCosmeticGrant(authorizedAccount, cycle.CycleId, pool.PoolId,
                pool.CosmeticId, now, now.AddDays(1)));
    }

    private static bool CanAddDay(DateTimeOffset value) =>
        value <= DateTimeOffset.MaxValue.AddDays(-1);
}
