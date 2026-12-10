using Npgsql;

namespace Hokmnameh.Api;

internal sealed record RoyalPendingGrant(RoyalRewardKey Key, DateTimeOffset EnqueuedAt);

// Internal durable adapter only. The caller supplies immutable definitions from
// the trusted content registry and a review reader bound to the same transaction.
// The reader must NOT acquire match row locks: award/correction transactions take
// match before account locks. It reads committed account-scoped hold facts whose
// writers serialize on the same account lock, or returns null (hold). Unknown
// review state must hold delivery; no device can supply eligibility.
internal sealed class RoyalRewardLedger
{
    private readonly string _connectionString;
    private readonly TimeProvider _clock;
    private readonly Func<NpgsqlConnection, NpgsqlTransaction, RoyalRewardKey, bool?> _readReviewHold;

    internal RoyalRewardLedger(string connectionString,
        Func<NpgsqlConnection, NpgsqlTransaction, RoyalRewardKey, bool?> readReviewHold,
        TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(readReviewHold);
        _connectionString = connectionString;
        _readReviewHold = readReviewHold;
        _clock = clock ?? TimeProvider.System;
    }

    internal RoyalCompletionStatus RecordCompletion(Guid account, RoyalPublishedCollection definition,
        RoyalCosmeticDefinition cosmetic) => InAccountTransaction(account, definition, cosmetic,
        (connection, transaction, key, pieces, held, now, state) =>
        {
            var result = RoyalRewardClaims.Complete(account, definition, cosmetic, pieces, held, now, state);
            if (result.Status == RoyalCompletionStatus.Proposed)
            {
                using (var completion = Command(connection, transaction, key, """
                    INSERT INTO royal_completions_v1(account_id,collection_id,collection_revision,completed_at)
                    VALUES(@account,@collection,@revision,@time)
                    """))
                {
                    completion.Parameters.AddWithValue("time", result.Completion!.CompletedAt);
                    ExecuteOne(completion);
                }

                using var entitlement = Command(connection, transaction, key, """
                    INSERT INTO royal_entitlements_v1(account_id,collection_id,collection_revision,
                        reward_id,reward_revision,reward_kind,asset_key,entitled_at)
                    VALUES(@account,@collection,@revision,@reward,@rewardRevision,@kind,@asset,@time)
                    """);
                AddCosmetic(entitlement, result.Entitlement!.Cosmetic);
                entitlement.Parameters.AddWithValue("time", result.Entitlement.EntitledAt);
                ExecuteOne(entitlement);
            }
            return result.Status;
        });

    internal RoyalClaimStatus RequestClaim(Guid account, RoyalPublishedCollection definition,
        RoyalCosmeticDefinition cosmetic, Guid requestId) => InAccountTransaction(account, definition, cosmetic,
        (connection, transaction, key, pieces, held, now, state) =>
        {
            var existing = ReadRequest(connection, transaction, account, requestId);
            var result = RoyalRewardClaims.Request(account, definition, cosmetic, requestId, pieces, held,
                now, state, existing);

            // New claim, original idempotency binding and outbox are one
            // transaction; exact replay can never enqueue a second grant.
            if (result.ClaimToInsert is { } claim)
            {
                using var insert = Command(connection, transaction, key, """
                    INSERT INTO royal_claims_v1(account_id,collection_id,collection_revision,
                        first_request_id,requested_at)
                    VALUES(@account,@collection,@revision,@request,@time)
                    """);
                insert.Parameters.AddWithValue("request", claim.FirstRequestId);
                insert.Parameters.AddWithValue("time", claim.RequestedAt);
                ExecuteOne(insert);
            }
            if (result.RequestToInsert is { } binding)
            {
                using var insert = Command(connection, transaction, key, """
                    INSERT INTO royal_claim_requests_v1(account_id,request_id,collection_id,collection_revision,recorded_at)
                    VALUES(@account,@request,@collection,@revision,@time)
                    """);
                insert.Parameters.AddWithValue("request", binding.RequestId);
                insert.Parameters.AddWithValue("time", binding.RecordedAt);
                ExecuteOne(insert);
            }
            if (result.OutboxToInsert is { } outbox)
            {
                using var insert = Command(connection, transaction, key, """
                    INSERT INTO royal_grant_outbox_v1(account_id,collection_id,collection_revision,
                        reward_id,reward_revision,enqueued_at)
                    VALUES(@account,@collection,@revision,@reward,@rewardRevision,@time)
                    """);
                AddReference(insert, outbox.Cosmetic.Reference);
                insert.Parameters.AddWithValue("time", outbox.EnqueuedAt);
                ExecuteOne(insert);
            }
            return result.Status;
        });

    internal RoyalReconciliationStatus Deliver(RoyalPendingGrant pending, RoyalPublishedCollection definition,
        RoyalCosmeticDefinition cosmetic) =>
        InAccountTransaction(pending.Key.AccountId, definition, cosmetic,
        (connection, transaction, key, pieces, held, now, state) =>
        {
            if (key != pending.Key || state.Outbox is not { } stored || stored.EnqueuedAt != pending.EnqueuedAt)
                return RoyalReconciliationStatus.Conflict;
            var result = RoyalRewardClaims.Reconcile(key, definition, cosmetic, pieces, held, now, state);
            if (result.InventoryToInsert is { } inventory)
            {
                using var insert = Command(connection, transaction, key, """
                    INSERT INTO royal_cosmetic_inventory_v1(account_id,reward_id,reward_revision,
                        reward_kind,asset_key,granted_at)
                    VALUES(@account,@reward,@rewardRevision,@kind,@asset,@time)
                    """);
                AddCosmetic(insert, inventory.Cosmetic);
                insert.Parameters.AddWithValue("time", inventory.GrantedAt);
                ExecuteOne(insert);
            }
            // Inventory and settlement are in the SAME DB transaction.
            // On crash before commit, the pending outbox remains visible;
            // after commit, retries see the settlement and do not grant again.
            if (result.SettlementToInsert is { } settlement)
            {
                using var insert = Command(connection, transaction, key, """
                    INSERT INTO royal_grant_settlements_v1(account_id,collection_id,collection_revision,
                        reward_id,reward_revision,settled_at)
                    VALUES(@account,@collection,@revision,@reward,@rewardRevision,@time)
                    """);
                AddReference(insert, settlement.Cosmetic.Reference);
                insert.Parameters.AddWithValue("time", settlement.SettledAt);
                ExecuteOne(insert);
            }
            return result.Status;
        });

    // Internal worker/ops query only. Scan with the last returned row as a
    // cursor, then wrap at the tail. This prevents held older rows from
    // starving later grants. Concurrent workers may see the same grant;
    // Deliver revalidates under the account lock and is retry safe.
    internal IReadOnlyList<RoyalPendingGrant> ReadPending(int limit, RoyalPendingGrant? after = null)
    {
        if (limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit));
        using var connection = new NpgsqlConnection(_connectionString); connection.Open();
        var sql = """
            SELECT o.account_id,o.collection_id,o.collection_revision,o.enqueued_at
            FROM royal_grant_outbox_v1 o
            WHERE NOT EXISTS (
                SELECT 1 FROM royal_grant_settlements_v1 s
                WHERE (s.account_id,s.collection_id,s.collection_revision)=
                      (o.account_id,o.collection_id,o.collection_revision))
            """;
        if (after is not null) sql += """
             AND (o.enqueued_at,o.account_id,o.collection_id,o.collection_revision)>
                 (@time,@account,@collection,@revision)
            """;
        sql += " ORDER BY o.enqueued_at,o.account_id,o.collection_id,o.collection_revision LIMIT @limit";
        using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("limit", limit);
        if (after is not null)
        {
            command.Parameters.AddWithValue("time", after.EnqueuedAt);
            AddKey(command, after.Key);
        }
        using var reader = command.ExecuteReader();
        var result = new List<RoyalPendingGrant>();
        while (reader.Read())
            result.Add(new RoyalPendingGrant(new RoyalRewardKey(reader.GetGuid(0), reader.GetString(1), reader.GetString(2)),
                ReadTime(reader, 3)));
        return result.AsReadOnly();
    }

    private T InAccountTransaction<T>(Guid account, RoyalPublishedCollection definition, RoyalCosmeticDefinition cosmetic,
        Func<NpgsqlConnection, NpgsqlTransaction, RoyalRewardKey, IReadOnlyList<string>, bool, DateTimeOffset,
            RoyalRewardState, T> run)
    {
        if (account == Guid.Empty) throw new ArgumentException("An authorized account is required.", nameof(account));
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(cosmetic);
        if (!cosmetic.Valid || cosmetic.Reference != definition.CosmeticReward)
            throw new ArgumentException("Exact trusted cosmetic revision required.", nameof(cosmetic));
        var key = new RoyalRewardKey(account, definition.Collection.CollectionId, definition.Collection.Revision);
        using var connection = new NpgsqlConnection(_connectionString); connection.Open();
        using var transaction = connection.BeginTransaction();
        using (var lockAccount = new NpgsqlCommand("""
            SELECT id FROM accounts WHERE id=@account AND status='active' FOR UPDATE
            """, connection, transaction))
        {
            lockAccount.Parameters.AddWithValue("account", account);
            if (lockAccount.ExecuteScalar() is not Guid)
                throw new InvalidOperationException("Active authorized account required.");
        }
        // Same lock order as the awards/corrections adapter: account row
        // first, then revision-scoped reads. The review authority must obey
        // the same serialization order for review/correction decisions.
        // The hold reader must never lock any recorded match after the account;
        // such an inversion can deadlock the award/compensation writer.
        var pieces = RoyalAwardLedger.ReadActivePieces(connection, transaction, key.AccountId,
            key.CollectionId, key.CollectionRevision);
        bool held = _readReviewHold(connection, transaction, key) != false;
        var state = ReadState(connection, transaction, key, cosmetic.Reference);
        if (state.Claim is { } existing &&
            (ReadRequest(connection, transaction, account, existing.FirstRequestId) is not { } first ||
                first.Key != key || first.RecordedAt != existing.RequestedAt))
            throw new InvalidOperationException("Missing or contradictory original Royal claim binding.");
        // PostgreSQL timestamptz is microsecond precision. Normalize before
        // writing all same-transaction timestamps; no replay precision drift.
        var now = DateTimeOffset.FromUnixTimeMilliseconds(_clock.GetUtcNow().ToUnixTimeMilliseconds());
        var result = run(connection, transaction, key, pieces, held, now, state);
        transaction.Commit();
        return result;
    }

    private static RoyalRewardState ReadState(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RoyalRewardKey key, RoyalContentRevision reward)
    {
        using var command = Command(connection, transaction, key, """
            SELECT c.completed_at,e.entitled_at,e.reward_id,e.reward_revision,e.reward_kind,e.asset_key,
                cl.first_request_id,cl.requested_at,o.enqueued_at,o.reward_id,o.reward_revision,
                s.settled_at,s.reward_id,s.reward_revision,i.granted_at,i.reward_kind,i.asset_key
            FROM (SELECT @account::uuid AS account_id,@collection::text AS collection_id,
                    @revision::text AS collection_revision) k
            LEFT JOIN royal_completions_v1 c USING(account_id,collection_id,collection_revision)
            LEFT JOIN royal_entitlements_v1 e USING(account_id,collection_id,collection_revision)
            LEFT JOIN royal_claims_v1 cl USING(account_id,collection_id,collection_revision)
            LEFT JOIN royal_grant_outbox_v1 o USING(account_id,collection_id,collection_revision)
            LEFT JOIN royal_grant_settlements_v1 s USING(account_id,collection_id,collection_revision)
            LEFT JOIN royal_cosmetic_inventory_v1 i ON i.account_id=k.account_id AND
                i.reward_id=@reward AND i.reward_revision=@rewardRevision
            """);
        AddReference(command, reward);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Missing Royal reward snapshot.");
        var completion = reader.IsDBNull(0) ? null : new RoyalCompletion(key, ReadTime(reader, 0));
        var entitlement = reader.IsDBNull(1) ? null : new RoyalEntitlement(key,
            ReadCosmetic(reader, 2, 4, 5), ReadTime(reader, 1));
        var claim = reader.IsDBNull(6) ? null : new RoyalClaim(key, reader.GetGuid(6), ReadTime(reader, 7));
        RoyalCosmeticDefinition FromOutbox(int referenceColumn)
        {
            if (entitlement is null) throw new InvalidOperationException("Royal grant lacks entitlement.");
            return entitlement.Cosmetic with { Reference = new RoyalContentRevision(
                reader.GetString(referenceColumn), reader.GetString(referenceColumn + 1)) };
        }
        var outbox = reader.IsDBNull(8) ? null :
            new RoyalGrantOutbox(key, FromOutbox(9), ReadTime(reader, 8));
        var settlement = reader.IsDBNull(11) ? null :
            new RoyalGrantSettlement(key, FromOutbox(12), ReadTime(reader, 11));
        var inventory = reader.IsDBNull(14) ? null : new RoyalInventoryItem(key.AccountId,
            new RoyalCosmeticDefinition(reward, (RoyalCosmeticKind)reader.GetInt16(15), reader.GetString(16)),
            ReadTime(reader, 14));
        if (reader.Read()) throw new InvalidOperationException("Duplicate Royal reward snapshot.");
        return new RoyalRewardState(completion, entitlement, claim, outbox, settlement, inventory);
    }

    private static RoyalClaimRequest? ReadRequest(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid account, Guid request)
    {
        using var command = new NpgsqlCommand("""
            SELECT collection_id,collection_revision,recorded_at FROM royal_claim_requests_v1
            WHERE account_id=@account AND request_id=@request
            """, connection, transaction);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("request", request);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new RoyalClaimRequest(account, request,
            new RoyalRewardKey(account, reader.GetString(0), reader.GetString(1)), ReadTime(reader, 2)) : null;
    }

    private static RoyalCosmeticDefinition ReadCosmetic(NpgsqlDataReader reader, int reference, int kind, int asset) =>
        new(new RoyalContentRevision(reader.GetString(reference), reader.GetString(reference + 1)),
            (RoyalCosmeticKind)reader.GetInt16(kind), reader.GetString(asset));

    private static DateTimeOffset ReadTime(NpgsqlDataReader reader, int column) =>
        reader.GetFieldValue<DateTimeOffset>(column);

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RoyalRewardKey key, string sql)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        AddKey(command, key);
        return command;
    }

    private static void AddKey(NpgsqlCommand command, RoyalRewardKey key)
    {
        command.Parameters.AddWithValue("account", key.AccountId);
        command.Parameters.AddWithValue("collection", key.CollectionId);
        command.Parameters.AddWithValue("revision", key.CollectionRevision);
    }

    private static void AddReference(NpgsqlCommand command, RoyalContentRevision reference)
    {
        command.Parameters.AddWithValue("reward", reference.Id);
        command.Parameters.AddWithValue("rewardRevision", reference.Revision);
    }

    private static void AddCosmetic(NpgsqlCommand command, RoyalCosmeticDefinition cosmetic)
    {
        AddReference(command, cosmetic.Reference);
        command.Parameters.AddWithValue("kind", (short)cosmetic.Kind);
        command.Parameters.AddWithValue("asset", cosmetic.AssetKey);
    }

    private static void ExecuteOne(NpgsqlCommand command)
    {
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Royal reward ledger did not append exactly one row.");
    }
}
