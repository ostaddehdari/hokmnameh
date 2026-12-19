using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

internal enum RoyalHallClueWrite { Recorded, Replay, Unavailable, Conflict }
internal enum RoyalHallSettlement { Settled, AlreadySettled, Held, Conflict }
internal sealed record RoyalHallPending(Guid AccountId, DateTimeOffset EnqueuedAt);

// All callbacks are TRUSTED storage reads in the supplied transaction; not HTTP
// request facts. Release/approval, catalogue and review authority remain unwired.
internal delegate RoyalPublishedCollection? RoyalHallCollectionReader(NpgsqlConnection c, NpgsqlTransaction tx,
    RoyalContentRevision collection);
internal delegate bool? RoyalHallReviewReader(NpgsqlConnection c, NpgsqlTransaction tx, RoyalRewardKey key);
internal delegate bool? RoyalHallReleaseReader(NpgsqlConnection c, NpgsqlTransaction tx, RoyalContentRevision puzzle);
internal delegate bool RoyalHallClueEvidenceReader(NpgsqlConnection c, NpgsqlTransaction tx, Guid account,
    RoyalContentRevision puzzle, RoyalHallSymbol symbol, Guid evidenceId);

internal sealed class RoyalHallPuzzleStore(string connectionString, RoyalHallCollectionReader readCollection,
    RoyalHallReviewReader readReviewHold, RoyalHallReleaseReader readRelease, RoyalHallClueEvidenceReader readClueEvidence,
    TimeProvider? clock = null)
{
    private sealed record StoredPolicy(RoyalHallPuzzlePolicy Policy, RoyalCosmeticDefinition Cosmetic,
        DateTimeOffset ApprovedAt, Guid ApprovalId);
    private sealed record UnlockState(RoyalHallUnlock Unlock, DateTimeOffset EnqueuedAt);

    // Trusted owner-only publication; immutable row contains the approved answer
    // in the private DB. No route, built-in answer or release switch is installed.
    internal RoyalPublicationDecision PublishPolicy(RoyalHallPuzzlePolicy policy, RoyalCosmeticDefinition cosmetic,
        RoyalContentApproval approval)
    {
        if (!policy.Approved || !approval.ValidFor(policy.Revision, Now()) || !cosmetic.Valid ||
            cosmetic.Reference != policy.Cosmetic || !RoyalStoryRegistryStore.Bounded(policy.Revision) ||
            !RoyalStoryRegistryStore.Bounded(policy.Cosmetic) || !RoyalStoryRegistryStore.Bounded(policy.MemoryGate) ||
            cosmetic.AssetKey.Length > 128 || policy.Requirements.Any(r => !RoyalStoryRegistryStore.Bounded(r.Collection)))
            return RoyalPublicationDecision.Conflict;
        using var c = Open(); using var tx = c.BeginTransaction();
        using (var mutex = Cmd(c, tx, "SELECT pg_advisory_xact_lock(42008,8)")) mutex.ExecuteNonQuery();
        if (ReadPolicy(c, tx, policy.Revision) is { } existing)
        {
            bool replay = existing.Cosmetic == cosmetic && existing.Policy.MemoryGate == policy.MemoryGate &&
                existing.Policy.Requirements.OrderBy(r => r.Role).SequenceEqual(policy.Requirements.OrderBy(r => r.Role)) &&
                existing.Policy.ApprovedAnswer.SequenceEqual(policy.ApprovedAnswer);
            return replay ? RoyalPublicationDecision.ExactReplay : RoyalPublicationDecision.Conflict;
        }
        foreach (var requirement in policy.Requirements)
        {
            var definition = readCollection(c, tx, requirement.Collection);
            if (!ExactCollection(definition, requirement.Collection)) return RoyalPublicationDecision.Conflict;
        }
        using var insert = Cmd(c, tx, """
            INSERT INTO royal_hall_policies_v1(puzzle_id,puzzle_revision,approval_id,approved_at,requirements,answer,
                cosmetic_id,cosmetic_revision,cosmetic_kind,asset_key,gate_id,gate_revision)
            VALUES(@puzzle,@revision,@approval,@time,@requirements,@answer,@cosmetic,@cosmetic_revision,@kind,@asset,@gate,@gate_revision)
            """, ("puzzle", policy.Revision.Id), ("revision", policy.Revision.Revision), ("approval", approval.DecisionId),
            ("time", Normalize(approval.ApprovedAt)), ("cosmetic", policy.Cosmetic.Id),
            ("cosmetic_revision", policy.Cosmetic.Revision), ("kind", (short)cosmetic.Kind), ("asset", cosmetic.AssetKey),
            ("gate", policy.MemoryGate.Id), ("gate_revision", policy.MemoryGate.Revision));
        insert.Parameters.AddWithValue("requirements", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(policy.Requirements));
        insert.Parameters.AddWithValue("answer", policy.ApprovedAnswer.Select(s => (short)s).ToArray());
        One(insert); tx.Commit();
        return RoyalPublicationDecision.InsertRevision;
    }

    // Clues originate only from the trusted story/evidence adapter. One evidence
    // receipt cannot be reused for another symbol or policy on the same account.
    internal RoyalHallClueWrite RecordClue(Guid account, RoyalContentRevision puzzle, RoyalHallSymbol symbol, Guid evidence)
    {
        if (account == Guid.Empty || !RoyalStoryRegistryStore.Bounded(puzzle) ||
            !Enum.IsDefined(symbol) || evidence == Guid.Empty) return RoyalHallClueWrite.Conflict;
        using var c = Open(); using var tx = c.BeginTransaction();
        if (!LockAccount(c, tx, account)) return RoyalHallClueWrite.Conflict;
        using (var check = Cmd(c, tx, """
            SELECT puzzle_id,puzzle_revision,symbol,evidence_id FROM royal_hall_clues_v1 WHERE account_id=@account AND
                ((puzzle_id=@puzzle AND puzzle_revision=@revision AND symbol=@symbol) OR evidence_id=@evidence)
            """, ("account", account), ("puzzle", puzzle.Id), ("revision", puzzle.Revision),
            ("symbol", (short)symbol), ("evidence", evidence)))
        using (var reader = check.ExecuteReader())
        {
            if (reader.Read())
            {
                bool same = Reference(reader, 0) == puzzle && reader.GetInt16(2) == (short)symbol && reader.GetGuid(3) == evidence;
                return same && !reader.Read() ? RoyalHallClueWrite.Replay : RoyalHallClueWrite.Conflict;
            }
        }
        var now = Now();
        if (ReadPolicy(c, tx, puzzle) is not { } policy || policy.ApprovedAt > now ||
            readRelease(c, tx, puzzle) != true || !readClueEvidence(c, tx, account, puzzle, symbol, evidence))
            return RoyalHallClueWrite.Unavailable;
        using var insert = Cmd(c, tx, """
            INSERT INTO royal_hall_clues_v1(account_id,puzzle_id,puzzle_revision,symbol,evidence_id,discovered_at)
            VALUES(@account,@puzzle,@revision,@symbol,@evidence,@time)
            """, ("account", account), ("puzzle", puzzle.Id), ("revision", puzzle.Revision),
            ("symbol", (short)symbol), ("evidence", evidence), ("time", now));
        One(insert); tx.Commit(); return RoyalHallClueWrite.Recorded;
    }

    // Own snapshot under same lock order as Submit. Clue order independent
    // of answer and discovery time. Historical unlock stays readable.
    internal RoyalHallPlayerView? ReadPlayer(Guid account,IRoyalHallPlayerAuthority authority)
    {
        if(account==Guid.Empty)return null;
        ArgumentNullException.ThrowIfNull(authority);
        using var c=Open();using var tx=c.BeginTransaction();
        if(!LockAccount(c,tx,account))return null;
        var now=Now();
        if(ReadUnlock(c,tx,account) is { } prior)
        {
            var old=ReadPolicy(c,tx,prior.Unlock.Puzzle);
            if(old==null||old.Cosmetic.Reference!=prior.Unlock.Cosmetic||
                old.Policy.MemoryGate!=prior.Unlock.MemoryGate||old.ApprovedAt>prior.Unlock.UnlockedAt||
                RoyalHallPuzzle.Plan(account,old.Policy,now,null,null,null,new[]{prior.Unlock}).Status!=RoyalHallPuzzleStatus.Replay)return null;
            string reward="Pending";
            using(var q=Cmd(c,tx,"""
                SELECT s.settled_at,i.granted_at,i.reward_kind,i.asset_key
                FROM royal_hall_cosmetic_settlements_v1 s
                LEFT JOIN royal_cosmetic_inventory_v1 i ON i.account_id=s.account_id AND
                    i.reward_id=s.cosmetic_id AND i.reward_revision=s.cosmetic_revision
                WHERE s.account_id=@account AND s.achievement_id=@achievement
                """,("account",account),("achievement",prior.Unlock.AchievementId)))
            using(var row=q.ExecuteReader())
                if(row.Read())
                {
                    if(row.IsDBNull(1)||Time(row,0)<prior.EnqueuedAt||Time(row,0)>now||Time(row,1)>Time(row,0)||
                        row.GetInt16(2)!=(short)old.Cosmetic.Kind||row.GetString(3)!=old.Cosmetic.AssetKey)return null;
                    reward="Claimed";
                }
            tx.Commit();return new(prior.Unlock.Puzzle.Id,prior.Unlock.Puzzle.Revision,"Solved",4,3,[],null,null,reward);
        }
        var publication=authority.ReadPublication(c,tx,account);
        if(publication?.Valid()!=true||ReadPolicy(c,tx,publication.Puzzle) is not { } stored||
            stored.ApprovalId!=publication.PolicyApprovalId||stored.ApprovedAt>now||readRelease(c,tx,publication.Puzzle)!=true)return null;
        var completions=ReadEffectiveCompletions(c,tx,account,stored.Policy,now);
        var clues=ReadClues(c,tx,account,publication.Puzzle);
        var plan=RoyalHallPuzzle.Plan(account,stored.Policy,now,completions,clues,null,[]);
        if(plan.Status is not (RoyalHallPuzzleStatus.Locked or RoyalHallPuzzleStatus.Incorrect)||completions==null)return null;
        bool ready=plan.Status==RoyalHallPuzzleStatus.Incorrect;
        var view=new RoyalHallPlayerView(publication.Puzzle.Id,publication.Puzzle.Revision,ready?"Available":"Locked",
            completions.Count,clues.Count,ready?Enum.GetNames<RoyalHallSymbol>():[],ready?publication.HintFa:null,
            ready?publication.HintEn:null,"Unavailable");
        tx.Commit();return view;
    }

    // Completion and clue evidence are read, never accepted from a device. The
    // one unlock, gate entitlement and outbox append in one account transaction.
    internal RoyalHallPuzzlePlan Submit(Guid account, RoyalContentRevision puzzle, IReadOnlyList<RoyalHallSymbol>? answer,
        IRoyalHallPlayerAuthority? playerAuthority=null)
    {
        if (account == Guid.Empty || !RoyalStoryRegistryStore.Bounded(puzzle)) return new(RoyalHallPuzzleStatus.Conflict);
        using var c = Open(); using var tx = c.BeginTransaction();
        if (!LockAccount(c, tx, account)) return new(RoyalHallPuzzleStatus.Conflict);
        if (ReadPolicy(c, tx, puzzle) is not { } stored) return new(RoyalHallPuzzleStatus.NotApproved);
        var now = Now();
        if (stored.ApprovedAt > now) return new(RoyalHallPuzzleStatus.NotApproved);
        var prior = ReadUnlock(c, tx, account);
        if (prior is not null)
        {
            if(playerAuthority!=null&&puzzle!=prior.Unlock.Puzzle)return new(RoyalHallPuzzleStatus.Conflict);
            var oldPolicy = ReadPolicy(c, tx, prior.Unlock.Puzzle);
            if (oldPolicy is null || oldPolicy.Policy.Cosmetic != prior.Unlock.Cosmetic ||
                oldPolicy.Policy.MemoryGate != prior.Unlock.MemoryGate || oldPolicy.ApprovedAt > prior.Unlock.UnlockedAt)
                return new(RoyalHallPuzzleStatus.Conflict);
            return RoyalHallPuzzle.Plan(account, stored.Policy, now, null, null, null, new[] { prior.Unlock });
        }
        if(playerAuthority!=null)
        {
            var publication=playerAuthority.ReadPublication(c,tx,account);
            if(publication?.Valid()!=true||publication.Puzzle!=puzzle||publication.PolicyApprovalId!=stored.ApprovalId)
                return new(RoyalHallPuzzleStatus.NotApproved);
        }
        if (readRelease(c, tx, puzzle) != true) return new(RoyalHallPuzzleStatus.NotApproved);
        var completions = ReadEffectiveCompletions(c, tx, account, stored.Policy, now);
        var clues = ReadClues(c, tx, account, stored.Policy.Revision);
        var plan = RoyalHallPuzzle.Plan(account, stored.Policy, now, completions, clues, answer,
            Array.Empty<RoyalHallUnlock>());
        if (plan.Status != RoyalHallPuzzleStatus.Proposed || plan.Unlock is not { } unlock) return plan;
        using (var insert = Cmd(c, tx, """
            INSERT INTO royal_hall_unlocks_v1(account_id,achievement_id,puzzle_id,puzzle_revision,cosmetic_id,
                cosmetic_revision,gate_id,gate_revision,unlocked_at)
            VALUES (@account,@achievement,@puzzle,@revision,@cosmetic,@cosmetic_revision,@gate,@gate_revision,@time)
            """, ("account", account), ("achievement", unlock.AchievementId), ("puzzle", unlock.Puzzle.Id),
            ("revision", unlock.Puzzle.Revision), ("cosmetic", unlock.Cosmetic.Id), ("cosmetic_revision", unlock.Cosmetic.Revision),
            ("gate", unlock.MemoryGate.Id), ("gate_revision", unlock.MemoryGate.Revision), ("time", unlock.UnlockedAt))) One(insert);
        using (var gate = Cmd(c, tx, """
            INSERT INTO royal_hall_gate_entitlements_v1(account_id,achievement_id,gate_id,gate_revision)
            VALUES(@account,@achievement,@id,@revision)
            """, ("account", account), ("achievement", unlock.AchievementId), ("id", unlock.MemoryGate.Id),
            ("revision", unlock.MemoryGate.Revision))) One(gate);
        using (var outbox = Cmd(c, tx, """
            INSERT INTO royal_hall_cosmetic_outbox_v1(account_id,achievement_id,cosmetic_id,cosmetic_revision,enqueued_at)
            VALUES(@account,@achievement,@id,@revision,@time)
            """, ("account", account), ("achievement", unlock.AchievementId), ("id", unlock.Cosmetic.Id),
            ("revision", unlock.Cosmetic.Revision), ("time", unlock.UnlockedAt))) One(outbox);
        tx.Commit(); return plan;
    }

    // Internal worker cursor is bounded. Workers may observe the same pending
    // row; settlement locks the account and rechecks the original receipt.
    internal IReadOnlyList<RoyalHallPending> ReadPending(int limit, RoyalHallPending? after = null)
    {
        if (limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit));
        using var c = Open();
        var sql = """
            SELECT o.account_id,o.enqueued_at FROM royal_hall_cosmetic_outbox_v1 o
            WHERE NOT EXISTS (SELECT 1 FROM royal_hall_cosmetic_settlements_v1 s
                  WHERE s.account_id=o.account_id AND s.achievement_id=o.achievement_id)
            """;
        if (after is not null) sql += " AND (o.enqueued_at,o.account_id) > (@after_time,@after_account)";
        sql += " ORDER BY o.enqueued_at,o.account_id LIMIT @limit";
        using var query = new NpgsqlCommand(sql, c);
        query.Parameters.AddWithValue("limit", limit);
        if (after is not null)
        {
            query.Parameters.AddWithValue("after_time", after.EnqueuedAt);
            query.Parameters.AddWithValue("after_account", after.AccountId);
        }
        using var reader = query.ExecuteReader();
        var pending = new List<RoyalHallPending>();
        while (reader.Read()) pending.Add(new(reader.GetGuid(0), Time(reader, 1)));
        return pending.AsReadOnly();
    }

    // Inventory and settlement commit together. A correction/review or paused
    // release holds the pending grant; nothing is discarded or minted twice.
    internal RoyalHallSettlement Settle(RoyalHallPending pending)
    {
        if (pending.AccountId == Guid.Empty) return RoyalHallSettlement.Conflict;
        using var c = Open(); using var tx = c.BeginTransaction();
        if (!LockAccount(c, tx, pending.AccountId)) return RoyalHallSettlement.Held;
        var state = ReadUnlock(c, tx, pending.AccountId);
        if (state is null || state.EnqueuedAt != pending.EnqueuedAt ||
            ReadPolicy(c, tx, state.Unlock.Puzzle) is not { } stored ||
            stored.Cosmetic.Reference != state.Unlock.Cosmetic || stored.Policy.MemoryGate != state.Unlock.MemoryGate)
            return RoyalHallSettlement.Conflict;
        var now = Now(); var cosmetic = stored.Cosmetic; var unlock = state.Unlock;
        if (stored.ApprovedAt > unlock.UnlockedAt || unlock.UnlockedAt > now) return RoyalHallSettlement.Conflict;
        DateTimeOffset? existingInventory = null;
        using (var query = Cmd(c, tx, """
            SELECT reward_kind,asset_key,granted_at FROM royal_cosmetic_inventory_v1
            WHERE account_id=@account AND reward_id=@id AND reward_revision=@revision
            """, ("account", pending.AccountId), ("id", cosmetic.Reference.Id), ("revision", cosmetic.Reference.Revision)))
        using (var reader = query.ExecuteReader())
        {
            if (reader.Read())
            {
                if (reader.GetInt16(0) != (short)cosmetic.Kind || reader.GetString(1) != cosmetic.AssetKey || Time(reader, 2) > now)
                    return RoyalHallSettlement.Conflict;
                existingInventory = Time(reader, 2);
            }
        }
        using (var previous = Cmd(c, tx, """
            SELECT settled_at FROM royal_hall_cosmetic_settlements_v1 WHERE account_id=@account AND achievement_id=@achievement
            """, ("account", pending.AccountId), ("achievement", unlock.AchievementId)))
        using (var reader = previous.ExecuteReader())
        {
            if (reader.Read())
            {
                var at = Time(reader, 0);
                return at >= state.EnqueuedAt && at <= now && existingInventory.HasValue && existingInventory.Value <= at
                    ? RoyalHallSettlement.AlreadySettled : RoyalHallSettlement.Conflict;
            }
        }
        var completions = ReadEffectiveCompletions(c, tx, pending.AccountId, stored.Policy, now);
        if (completions is null) return RoyalHallSettlement.Conflict;
        if (completions.Count != 4 || readRelease(c, tx, stored.Policy.Revision) != true) return RoyalHallSettlement.Held;
        if (!existingInventory.HasValue)
        {
            using var inventory = Cmd(c, tx, """
                INSERT INTO royal_cosmetic_inventory_v1(account_id,reward_id,reward_revision,reward_kind,asset_key,granted_at)
                VALUES(@account,@id,@revision,@kind,@asset,@time)
                """, ("account", pending.AccountId), ("id", cosmetic.Reference.Id), ("revision", cosmetic.Reference.Revision),
                ("kind", (short)cosmetic.Kind), ("asset", cosmetic.AssetKey), ("time", now));
            One(inventory);
        }
        using var settlement = Cmd(c, tx, """
            INSERT INTO royal_hall_cosmetic_settlements_v1(account_id,achievement_id,cosmetic_id,cosmetic_revision,settled_at)
            VALUES(@account,@achievement,@id,@revision,@time)
            """, ("account", pending.AccountId), ("achievement", unlock.AchievementId), ("id", cosmetic.Reference.Id),
            ("revision", cosmetic.Reference.Revision), ("time", now));
        One(settlement); tx.Commit();
        return RoyalHallSettlement.Settled;
    }

    private List<RoyalHallCompletion>? ReadEffectiveCompletions(NpgsqlConnection c, NpgsqlTransaction tx,
        Guid account, RoyalHallPuzzlePolicy policy, DateTimeOffset now)
    {
        var result = new List<RoyalHallCompletion>();
        foreach (var requirement in policy.Requirements)
        {
            var collection = requirement.Collection;
            var definition = readCollection(c, tx, collection);
            if (!ExactCollection(definition, collection)) return null;
            DateTimeOffset? completedAt = null;
            using (var query = Cmd(c, tx, """
                SELECT completed_at FROM royal_completions_v1 WHERE account_id=@account AND collection_id=@id AND collection_revision=@revision
                """, ("account", account), ("id", collection.Id), ("revision", collection.Revision)))
            using (var reader = query.ExecuteReader())
                if (reader.Read()) completedAt = Time(reader, 0);
            if (!completedAt.HasValue) continue;
            if (completedAt.Value == default || completedAt.Value.Offset != TimeSpan.Zero || completedAt.Value > now) return null;
            // An historical completion is not proof of effective ownership
            // after compensation. Use the same lock and review hold as W05/W06.
            var active = RoyalAwardLedger.ReadActivePieces(c, tx, account, collection.Id, collection.Revision);
            if (active.Any(p => !definition!.Collection.ContainsPiece(p)) || active.Distinct(StringComparer.Ordinal).Count() != active.Length)
                return null;
            if (definition!.Collection.NextUnowned(active) is not null ||
                readReviewHold(c, tx, new RoyalRewardKey(account, collection.Id, collection.Revision)) != false) continue;
            result.Add(new RoyalHallCompletion(account, collection, completedAt.Value));
        }
        return result;
    }

    private static IReadOnlyList<RoyalHallClue> ReadClues(NpgsqlConnection c, NpgsqlTransaction tx,
        Guid account, RoyalContentRevision puzzle)
    {
        using var query = Cmd(c, tx, """
            SELECT symbol,discovered_at FROM royal_hall_clues_v1 WHERE account_id=@account AND puzzle_id=@id AND puzzle_revision=@revision
            """, ("account", account), ("id", puzzle.Id), ("revision", puzzle.Revision));
        using var reader = query.ExecuteReader();
        var result = new List<RoyalHallClue>();
        while (reader.Read()) result.Add(new(account, puzzle, (RoyalHallSymbol)reader.GetInt16(0), Time(reader, 1)));
        return result;
    }

    private static StoredPolicy? ReadPolicy(NpgsqlConnection c, NpgsqlTransaction tx, RoyalContentRevision puzzle)
    {
        using var query = Cmd(c, tx, """
            SELECT requirements::text,answer,cosmetic_id,cosmetic_revision,cosmetic_kind,asset_key,gate_id,gate_revision,
                approved_at,approval_id FROM royal_hall_policies_v1 WHERE puzzle_id=@id AND puzzle_revision=@revision
            """, ("id", puzzle.Id), ("revision", puzzle.Revision));
        using var reader = query.ExecuteReader();
        if (!reader.Read()) return null;
        var requirements = JsonSerializer.Deserialize<RoyalHallRequirement[]>(reader.GetString(0)) ??
            throw new InvalidOperationException("Missing Hall policy requirements.");
        var answer = reader.GetFieldValue<short[]>(1).Select(s => (RoyalHallSymbol)s);
        var cosmetic = new RoyalCosmeticDefinition(Reference(reader, 2), (RoyalCosmeticKind)reader.GetInt16(4), reader.GetString(5));
        var policy = new RoyalHallPuzzlePolicy(puzzle, true, requirements, cosmetic.Reference, Reference(reader, 6), answer);
        if (!cosmetic.Valid || reader.GetGuid(9) == Guid.Empty || Time(reader, 8) == default)
            throw new InvalidOperationException("Invalid Hall policy approval or cosmetic.");
        return new StoredPolicy(policy, cosmetic, Time(reader, 8), reader.GetGuid(9));
    }

    private static UnlockState? ReadUnlock(NpgsqlConnection c, NpgsqlTransaction tx, Guid account)
    {
        using var query = Cmd(c, tx, """
            SELECT u.achievement_id,u.puzzle_id,u.puzzle_revision,u.cosmetic_id,u.cosmetic_revision,u.gate_id,u.gate_revision,
                u.unlocked_at,o.enqueued_at,g.account_id
            FROM royal_hall_unlocks_v1 u
            LEFT JOIN royal_hall_cosmetic_outbox_v1 o USING(account_id,achievement_id)
            LEFT JOIN royal_hall_gate_entitlements_v1 g USING(account_id,achievement_id)
            WHERE u.account_id=@account AND u.achievement_id=@achievement
            """, ("account", account), ("achievement", RoyalHallPuzzle.Achievement));
        using var reader = query.ExecuteReader();
        if (!reader.Read()) return null;
        var unlocked = Time(reader, 7);
        if (reader.IsDBNull(8) || reader.IsDBNull(9) || Time(reader, 8) != unlocked)
            throw new InvalidOperationException("Incomplete Hall unlock transaction.");
        return new UnlockState(new RoyalHallUnlock(account, reader.GetString(0), Reference(reader, 1),
            Reference(reader, 3), Reference(reader, 5), unlocked), Time(reader, 8));
    }

    private static bool ExactCollection(RoyalPublishedCollection? definition, RoyalContentRevision collection) =>
        definition is not null && definition.Collection.CollectionId == collection.Id && definition.Collection.Revision == collection.Revision;
    private static bool LockAccount(NpgsqlConnection c, NpgsqlTransaction tx, Guid account)
    {
        using var query = Cmd(c, tx, "SELECT id FROM accounts WHERE id=@account AND status='active' FOR UPDATE", ("account", account));
        return query.ExecuteScalar() is Guid;
    }
    private NpgsqlConnection Open() { var c = new NpgsqlConnection(connectionString); c.Open(); return c; }
    private DateTimeOffset Now() => Normalize((clock ?? TimeProvider.System).GetUtcNow());
    private static DateTimeOffset Normalize(DateTimeOffset t) => DateTimeOffset.FromUnixTimeMilliseconds(t.ToUnixTimeMilliseconds());
    private static DateTimeOffset Time(NpgsqlDataReader r, int i) => r.GetFieldValue<DateTimeOffset>(i);
    private static RoyalContentRevision Reference(NpgsqlDataReader r, int i) => new(r.GetString(i), r.GetString(i + 1));
    private static NpgsqlCommand Cmd(NpgsqlConnection c, NpgsqlTransaction tx, string sql, params (string Key, object Value)[] values)
    {
        var command = new NpgsqlCommand(sql, c, tx);
        foreach (var value in values) command.Parameters.AddWithValue(value.Key, value.Value);
        return command;
    }
    private static void One(NpgsqlCommand command)
    {
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Hall ledger append did not write exactly one row.");
    }
}
