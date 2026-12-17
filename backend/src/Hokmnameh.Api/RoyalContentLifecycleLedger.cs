using Npgsql;

namespace Hokmnameh.Api;

internal enum RoyalContentRegistrationStatus { RegisteredPaused, Replay, Conflict }
internal readonly record struct RoyalContentRegistration(RoyalContentRegistrationStatus Status,
    RoyalContentAvailability? Availability = null);

// This adapter records lifecycle only, never publication or content revisions.
// A future authorized registry adapter calls InitializePublished only for an
// approved, already-committed immutable definition. Administrator identity and
// authorization for Change must come from an authenticated server-side adapter.
internal sealed class RoyalContentLifecycleLedger
{
    private readonly string _connectionString;
    private readonly TimeProvider _clock;

    internal RoyalContentLifecycleLedger(string connectionString, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
        _clock = clock ?? TimeProvider.System;
    }

    // Publication and activation are separate operations. Even if the process
    // crashes between publication and registration, the missing availability
    // row is unavailable for new Focus. Replay never resets pause or archive.
    internal RoyalContentRegistration InitializePublished(RoyalPublishedCollection approvedPublishedDefinition,
        DateTimeOffset committedPublishedAt)
    {
        ArgumentNullException.ThrowIfNull(approvedPublishedDefinition);
        if (committedPublishedAt == default || committedPublishedAt.Offset != TimeSpan.Zero ||
            committedPublishedAt > _clock.GetUtcNow())
            return new(RoyalContentRegistrationStatus.Conflict);
        var reference = Reference(approvedPublishedDefinition);
        var publishedAt = Microseconds(committedPublishedAt);
        using var connection = new NpgsqlConnection(_connectionString); connection.Open();
        using var transaction = connection.BeginTransaction();
        int inserted;
        using (var insert = Command(connection, transaction, reference, """
            INSERT INTO royal_content_availability_v1(collection_id,collection_revision,published_at,
                lifecycle_version,lifecycle_status,changed_at)
            VALUES(@collection,@revision,@published,1,2,@published)
            ON CONFLICT (collection_id,collection_revision) DO NOTHING
            """))
        {
            insert.Parameters.AddWithValue("published", publishedAt);
            inserted = insert.ExecuteNonQuery();
        }
        var original = ReadLocked(connection, transaction, reference);
        if (original is null || original.Value.PublishedAt != publishedAt ||
            inserted is < 0 or > 1 ||
            (inserted == 1 && (original.Value.State.Version != 1 ||
                original.Value.State.Status != RoyalContentStatus.Paused)))
            return new(RoyalContentRegistrationStatus.Conflict);
        transaction.Commit();
        return new(inserted == 1 ? RoyalContentRegistrationStatus.RegisteredPaused : RoyalContentRegistrationStatus.Replay,
            original.Value.State);
    }

    // A state transition, audit evidence, and notification outbox append share
    // one transaction. Evidence IDs are global even across different revisions.
    // No row from the collection definition, ownership, or claim stores is
    // modified by this operation.
    internal RoyalContentChangePlan Change(Guid authorizedAdmin, Guid evidenceId,
        RoyalPublishedCollection definition, string reason, long expectedVersion, RoyalContentStatus target)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var reference = Reference(definition);
        using var connection = new NpgsqlConnection(_connectionString); connection.Open();
        using var transaction = connection.BeginTransaction();
        try
        {
            var original = ReadLocked(connection, transaction, reference);
            var previousAudit = ReadAudit(connection, transaction, evidenceId);
            var previousNotice = ReadNotice(connection, transaction, evidenceId);
            var plan = RoyalContentLifecycle.Change(authorizedAdmin, evidenceId, definition, reason,
                expectedVersion, target, Microseconds(_clock.GetUtcNow()), original?.State,
                previousAudit, previousNotice);
            if (plan.Status == RoyalContentChangeStatus.Replay)
            {
                transaction.Commit();
                return plan;
            }
            if (plan.Status != RoyalContentChangeStatus.Proposed)
                return plan;

            var next = plan.Availability!;
            var audit = plan.Audit!;
            var notice = plan.Notification!;
            using (var update = Command(connection, transaction, reference, """
                UPDATE royal_content_availability_v1 SET
                    lifecycle_version=@nextVersion,lifecycle_status=@status,changed_at=@time
                WHERE collection_id=@collection AND collection_revision=@revision
                  AND lifecycle_version=@expectedVersion AND lifecycle_status=@fromStatus
                """))
            {
                update.Parameters.AddWithValue("nextVersion", next.Version);
                update.Parameters.AddWithValue("status", (short)next.Status);
                update.Parameters.AddWithValue("time", next.ChangedAt);
                update.Parameters.AddWithValue("expectedVersion", audit.FromVersion);
                update.Parameters.AddWithValue("fromStatus", (short)audit.From);
                if (update.ExecuteNonQuery() != 1) return new(RoyalContentChangeStatus.Conflict);
            }
            using (var insert = Command(connection, transaction, reference, """
                INSERT INTO royal_content_audit_v1(evidence_id,authorized_admin,collection_id,collection_revision,
                    from_version,to_version,from_status,to_status,reason,changed_at)
                VALUES(@evidence,@admin,@collection,@revision,@fromVersion,@toVersion,@fromStatus,@toStatus,@reason,@time)
                """))
            {
                insert.Parameters.AddWithValue("evidence", audit.EvidenceId);
                insert.Parameters.AddWithValue("admin", audit.AuthorizedAdmin);
                insert.Parameters.AddWithValue("fromVersion", audit.FromVersion);
                insert.Parameters.AddWithValue("toVersion", next.Version);
                insert.Parameters.AddWithValue("fromStatus", (short)audit.From);
                insert.Parameters.AddWithValue("toStatus", (short)audit.To);
                insert.Parameters.AddWithValue("reason", audit.Reason);
                insert.Parameters.AddWithValue("time", audit.ChangedAt);
                RequireOne(insert);
            }
            using (var insert = Command(connection, transaction, reference, """
                INSERT INTO royal_content_notification_outbox_v1(evidence_id,collection_id,collection_revision,
                    lifecycle_version,lifecycle_status,enqueued_at)
                VALUES(@evidence,@collection,@revision,@version,@status,@time)
                """))
            {
                insert.Parameters.AddWithValue("evidence", notice.EvidenceId);
                insert.Parameters.AddWithValue("version", notice.Version);
                insert.Parameters.AddWithValue("status", (short)notice.Status);
                insert.Parameters.AddWithValue("time", notice.EnqueuedAt);
                RequireOne(insert);
            }
            transaction.Commit();
            return plan; // Proposed now denotes the transition durably committed.
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            transaction.Rollback();
            return new(RoyalContentChangeStatus.Conflict);
        }
    }

    // The catalog can display the exact immutable revision regardless of
    // availability. Missing lifecycle metadata fails closed for new Focus.
    // This is a read projection, not a reservation; a future focus-writing
    // adapter must lock/revalidate this availability row in its transaction.
    internal RoyalPublishedCollections.Entry ReadCatalogEntry(RoyalPublishedCollection definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var reference = Reference(definition);
        using var connection = new NpgsqlConnection(_connectionString); connection.Open();
        using var command = new NpgsqlCommand("""
            SELECT lifecycle_status FROM royal_content_availability_v1
            WHERE collection_id=@collection AND collection_revision=@revision
            """, connection);
        AddReference(command, reference);
        bool active = command.ExecuteScalar() is short value && value == (short)RoyalContentStatus.Active;
        return new RoyalPublishedCollections.Entry(definition, !active);
    }

    // Append-only notification events. The trusted future notifier consumes
    // by evidence ID, idempotently. Re-scan with a cursor and wrap/reconcile
    // rather than treating an enqueue timestamp as a permanent high-watermark.
    // No external delivery or acknowledgement is claimed by this code.
    internal IReadOnlyList<RoyalContentNotification> ReadNotifications(int limit, RoyalContentNotification? after = null)
    {
        if (limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit));
        using var connection = new NpgsqlConnection(_connectionString); connection.Open();
        var sql = """
            SELECT evidence_id,collection_id,collection_revision,lifecycle_version,lifecycle_status,enqueued_at
            FROM royal_content_notification_outbox_v1
            """;
        if (after is not null) sql += " WHERE (enqueued_at,evidence_id)>(@time,@evidence)";
        sql += " ORDER BY enqueued_at,evidence_id LIMIT @limit";
        using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("limit", limit);
        if (after is not null)
        {
            command.Parameters.AddWithValue("time", after.EnqueuedAt);
            command.Parameters.AddWithValue("evidence", after.EvidenceId);
        }
        using var reader = command.ExecuteReader();
        var notices = new List<RoyalContentNotification>();
        while (reader.Read()) notices.Add(ReadNoticeRow(reader));
        return notices.AsReadOnly();
    }

    // For a future approved Focus-writing transaction: acquire any match
    // and account locks before this availability lock, then revalidate the
    // exact revision immediately before committing the Focus. No subsequent
    // match/account lock acquisition is permitted after this lock.
    internal static RoyalContentAvailability? ReadForUpdate(NpgsqlConnection connection,
        NpgsqlTransaction transaction, RoyalContentRevision reference) =>
        ReadLocked(connection, transaction, reference)?.State;

    private static (RoyalContentAvailability State, DateTimeOffset PublishedAt)? ReadLocked(
        NpgsqlConnection connection, NpgsqlTransaction transaction, RoyalContentRevision reference)
    {
        using var command = Command(connection, transaction, reference, """
            SELECT lifecycle_version,lifecycle_status,changed_at,published_at
            FROM royal_content_availability_v1
            WHERE collection_id=@collection AND collection_revision=@revision FOR UPDATE
            """);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? (new RoyalContentAvailability(reference, reader.GetInt64(0),
                  (RoyalContentStatus)reader.GetInt16(1), ReadTime(reader, 2)), ReadTime(reader, 3))
            : null;
    }

    private static RoyalContentAudit? ReadAudit(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid evidenceId)
    {
        using var command = new NpgsqlCommand("""
            SELECT authorized_admin,collection_id,collection_revision,from_version,from_status,to_status,reason,changed_at
            FROM royal_content_audit_v1 WHERE evidence_id=@evidence
            """, connection, transaction);
        command.Parameters.AddWithValue("evidence", evidenceId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new RoyalContentAudit(evidenceId, reader.GetGuid(0),
            new RoyalContentRevision(reader.GetString(1), reader.GetString(2)), reader.GetInt64(3),
            (RoyalContentStatus)reader.GetInt16(4), (RoyalContentStatus)reader.GetInt16(5),
            reader.GetString(6), ReadTime(reader, 7)) : null;
    }

    private static RoyalContentNotification? ReadNotice(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid evidenceId)
    {
        using var command = new NpgsqlCommand("""
            SELECT evidence_id,collection_id,collection_revision,lifecycle_version,lifecycle_status,enqueued_at
            FROM royal_content_notification_outbox_v1 WHERE evidence_id=@evidence
            """, connection, transaction);
        command.Parameters.AddWithValue("evidence", evidenceId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadNoticeRow(reader) : null;
    }

    private static RoyalContentNotification ReadNoticeRow(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), new RoyalContentRevision(reader.GetString(1), reader.GetString(2)),
            reader.GetInt64(3), (RoyalContentStatus)reader.GetInt16(4), ReadTime(reader, 5));

    private static RoyalContentRevision Reference(RoyalPublishedCollection definition) =>
        new(definition.Collection.CollectionId, definition.Collection.Revision);

    private static NpgsqlCommand Command(NpgsqlConnection connection,
        NpgsqlTransaction transaction, RoyalContentRevision reference, string sql)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        AddReference(command, reference);
        return command;
    }

    private static void AddReference(NpgsqlCommand command, RoyalContentRevision reference)
    {
        command.Parameters.AddWithValue("collection", reference.Id);
        command.Parameters.AddWithValue("revision", reference.Revision);
    }

    private static DateTimeOffset Microseconds(DateTimeOffset utc) =>
        new(utc.UtcTicks - utc.UtcTicks % 10, TimeSpan.Zero);

    private static DateTimeOffset ReadTime(NpgsqlDataReader reader, int column) =>
        reader.GetFieldValue<DateTimeOffset>(column);

    private static void RequireOne(NpgsqlCommand command)
    {
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Royal lifecycle receipt was not recorded exactly once.");
    }
}
