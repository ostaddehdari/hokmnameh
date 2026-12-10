using Npgsql;

namespace Hokmnameh.Api;

internal sealed record RoyalAwardNotification(Guid MatchId, Guid AccountId, string Kind,
    string CollectionId, string Revision, Guid? CompensationId, DateTimeOffset CreatedAt);
internal enum RoyalAwardConsumption { Acknowledged, Replay, Pending, Conflict }
internal sealed record RoyalRewardBinding(RoyalPublishedCollection Collection, RoyalCosmeticDefinition Cosmetic);

// Internal, storage-backed bridge between the award and reward ledgers.
// A future trusted worker resolves exact published revisions (including historical
// ones) from its approved catalog; no device supplies the binding or runs this.
// Completion is idempotent and does not grant inventory. Acknowledging only after
// the completion transaction commits provides safe at-least-once delivery.
internal sealed class RoyalAwardCompletionConsumer(string connectionString,
    RoyalRewardLedger rewards, Func<string, string, RoyalRewardBinding?> resolve)
{
    internal IReadOnlyList<RoyalAwardNotification> ReadPending(int limit,
        RoyalAwardNotification? after = null)
    {
        if (limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit));
        using var connection = new NpgsqlConnection(connectionString);
        connection.Open();
        var sql = """
            SELECT o.match_id,o.account_id,o.kind,a.collection_id,a.collection_revision,
                   o.compensation_id,o.created_at
            FROM royal_award_outbox_v1 o
            JOIN royal_piece_awards_v1 a USING(match_id,account_id)
            WHERE o.delivered_at IS NULL
            """;
        if (after is not null) sql += """
             AND (o.created_at,o.match_id,o.account_id,o.kind) > (@time,@match,@account,@kind)
            """;
        sql += " ORDER BY o.created_at,o.match_id,o.account_id,o.kind LIMIT @limit";
        using var query = new NpgsqlCommand(sql, connection);
        query.Parameters.AddWithValue("limit", limit);
        if (after is not null) BindCursor(query, after);
        using var reader = query.ExecuteReader();
        var notifications = new List<RoyalAwardNotification>();
        while (reader.Read()) notifications.Add(Read(reader));
        return notifications.AsReadOnly();
    }

    internal RoyalAwardConsumption Process(RoyalAwardNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (notification.MatchId == Guid.Empty || notification.AccountId == Guid.Empty ||
            notification.Kind is not ("piece-awarded" or "piece-compensated") ||
            (notification.Kind == "piece-compensated") != notification.CompensationId.HasValue ||
            string.IsNullOrWhiteSpace(notification.CollectionId) || string.IsNullOrWhiteSpace(notification.Revision) ||
            notification.CreatedAt == default || notification.CreatedAt.Offset != TimeSpan.Zero)
            return RoyalAwardConsumption.Conflict;

        // A notification is merely a cursor. Verify all immutable receipt
        // fields against storage before touching the reward ledger.
        using (var connection = new NpgsqlConnection(connectionString))
        {
            connection.Open();
            using var query = new NpgsqlCommand("""
                SELECT o.match_id,o.account_id,o.kind,a.collection_id,a.collection_revision,
                       o.compensation_id,o.created_at,o.delivered_at
                FROM royal_award_outbox_v1 o
                JOIN royal_piece_awards_v1 a USING(match_id,account_id)
                WHERE o.match_id=@match AND o.account_id=@account AND o.kind=@kind
                """, connection);
            BindIdentity(query, notification);
            using var reader = query.ExecuteReader();
            if (!reader.Read() || Read(reader) != notification) return RoyalAwardConsumption.Conflict;
            if (!reader.IsDBNull(7)) return RoyalAwardConsumption.Replay;
        }

        var binding = resolve(notification.CollectionId, notification.Revision);
        if (binding is null) return RoyalAwardConsumption.Pending;
        if (binding.Collection.Collection.CollectionId != notification.CollectionId ||
            binding.Collection.Collection.Revision != notification.Revision ||
            binding.Collection.CosmeticReward != binding.Cosmetic.Reference)
            return RoyalAwardConsumption.Conflict;
        // Both award and compensating notifications re-read current effective
        // ownership and holds under the reward ledger's account lock. A correction
        // never deletes historical completion/entitlement; delivery independently
        // rechecks current effective ownership and review holds before inventory.
        var status = rewards.RecordCompletion(notification.AccountId, binding.Collection, binding.Cosmetic);
        if (status == RoyalCompletionStatus.Held) return RoyalAwardConsumption.Pending;
        if (status == RoyalCompletionStatus.Conflict) return RoyalAwardConsumption.Conflict;
        if (status is not (RoyalCompletionStatus.Incomplete or RoyalCompletionStatus.Proposed or RoyalCompletionStatus.Replay))
            return RoyalAwardConsumption.Conflict;

        // A crash between completion and acknowledgement is safe: replay of
        // completion returns the existing entitlement without duplicating it.
        // If a future award arrives after an Incomplete result, its independent
        // outbox entry triggers another read; there is no one-shot completion flag.
        using var ackConnection = new NpgsqlConnection(connectionString);
        ackConnection.Open();
        using var ack = new NpgsqlCommand("""
            UPDATE royal_award_outbox_v1 o SET delivered_at=now()
            FROM royal_piece_awards_v1 a
            WHERE o.match_id=@match AND o.account_id=@account AND o.kind=@kind
              AND o.created_at=@time AND o.delivered_at IS NULL
              AND a.match_id=o.match_id AND a.account_id=o.account_id
              AND a.collection_id=@collection AND a.collection_revision=@revision
              AND o.compensation_id IS NOT DISTINCT FROM @compensation
            """, ackConnection);
        BindCursor(ack, notification);
        ack.Parameters.AddWithValue("collection", notification.CollectionId);
        ack.Parameters.AddWithValue("revision", notification.Revision);
        ack.Parameters.Add("compensation", NpgsqlTypes.NpgsqlDbType.Uuid).Value =
            notification.CompensationId is Guid id ? id : DBNull.Value;
        return ack.ExecuteNonQuery() == 1 ? RoyalAwardConsumption.Acknowledged : RoyalAwardConsumption.Pending;
    }

    private static void BindIdentity(NpgsqlCommand cmd, RoyalAwardNotification entry)
    {
        cmd.Parameters.AddWithValue("match", entry.MatchId);
        cmd.Parameters.AddWithValue("account", entry.AccountId);
        cmd.Parameters.AddWithValue("kind", entry.Kind);
    }

    private static void BindCursor(NpgsqlCommand cmd, RoyalAwardNotification entry)
    {
        BindIdentity(cmd, entry);
        cmd.Parameters.AddWithValue("time", entry.CreatedAt);
    }

    private static RoyalAwardNotification Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetGuid(5),
        new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc)));
}
