using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

// Trusted adapters provide active authorization and settings. Public request payloads
// may carry message/request IDs and text, never an identity, policy, key or permission.
internal interface ISocialChatAuthority
{
    SocialChatPolicy? ActivePolicy();
    SocialChatEvidenceKey? CurrentKey();
    SocialChatEvidenceKey? FindKey(string keyId);
    bool HasStaffPermission(Guid authenticatedAccount, SocialChatStaffPermission permission);
}

internal sealed record SocialChatDeliveredMessage(Guid MessageId, string Text, DateTimeOffset SentAt);

internal sealed class SocialChatStore(string connectionString, ISocialChatAuthority authority, TimeProvider clock)
{
    internal async Task<SocialChatSendReceipt> SendAsync(Guid sender, Guid recipient, Guid request,
        string text, CancellationToken ct)
    {
        if (!ValidPair(sender, recipient) || request == Guid.Empty ||
            authority.ActivePolicy() is not { } policy || authority.CurrentKey() is not { } key ||
            !PersianChatModeration.TryFold(text, policy.MaxCharacters, out var words))
            return new(SocialChatSendStatus.Unavailable);

        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await CanChatAsync(db, tx, sender, recipient, ct))
            return new(SocialChatSendStatus.Unavailable);
        var now = Now();

        await using (var retry = Command(db, tx, """
            SELECT message_id,recipient_id,key_id,exact_fingerprint,disposition
            FROM social_chat_messages_v1 WHERE sender_id=@sender AND request_id=@request AND retain_until>@now
            """, ("sender", sender), ("request", request), ("now", now)))
        await using (var rows = await retry.ExecuteReaderAsync(ct))
        {
            if (await rows.ReadAsync(ct))
            {
                var oldKey = authority.FindKey(rows.GetString(2));
                if (oldKey is null) return new(SocialChatSendStatus.Unavailable);
                if (rows.GetGuid(1) != recipient || !CryptographicOperations.FixedTimeEquals(
                        rows.GetFieldValue<byte[]>(3), oldKey.Fingerprint("exact", text)))
                    return new(SocialChatSendStatus.Conflict);
                return Receipt(rows.GetGuid(0), (SocialChatDisposition)rows.GetInt16(4));
            }
        }

        await using (var restricted = Command(db, tx, """
            SELECT EXISTS(
                SELECT 1 FROM social_chat_cases_v1 c JOIN social_chat_messages_v1 m USING(message_id)
                WHERE m.sender_id=@sender AND c.state IN (1,3,4) AND c.restricted_until>@now)
            """, ("sender", sender), ("now", now)))
            if (await restricted.ExecuteScalarAsync(ct) is true)
                return new(SocialChatSendStatus.Unavailable);

        var repeatedText = words.Length == 0 ? text : PersianChatModeration.JoinFolded(words);
        var repeat = key.Fingerprint("repeat", repeatedText);
        var since = now - policy.Window;
        long attempts = 0, repeated = 0;
        await using (var counts = Command(db, tx, """
            SELECT key_id,recipient_id,repeat_fingerprint FROM social_chat_messages_v1
            WHERE sender_id=@sender AND submitted_at>=@since ORDER BY submitted_at DESC
            LIMIT @attempts
            """, ("sender", sender), ("since", since), ("attempts", policy.MaxAttempts)))
        await using (var rows = await counts.ExecuteReaderAsync(ct))
        {
            var fingerprints = new Dictionary<string, byte[]?>(StringComparer.Ordinal) { [key.Id] = repeat };
            while (await rows.ReadAsync(ct))
            {
                attempts++;
                if (rows.GetGuid(1) != recipient) continue;
                string oldKeyId = rows.GetString(0);
                if (!fingerprints.TryGetValue(oldKeyId, out var oldFingerprint))
                {
                    oldFingerprint = authority.FindKey(oldKeyId)?.Fingerprint("repeat", repeatedText);
                    fingerprints.Add(oldKeyId, oldFingerprint);
                }
                if (oldFingerprint is null) return new(SocialChatSendStatus.Unavailable);
                if (CryptographicOperations.FixedTimeEquals(rows.GetFieldValue<byte[]>(2), oldFingerprint))
                    repeated++;
            }
        }
        var decision = PersianChatModeration.Classify(policy, words, attempts, repeated);
        if (decision.Disposition == SocialChatDisposition.Flood)
            return new(SocialChatSendStatus.Rejected);
        var message = Guid.NewGuid();
        await using var insert = Command(db, tx, """
            INSERT INTO social_chat_messages_v1
                (message_id,sender_id,recipient_id,request_id,policy_version,disposition,rule_id,key_id,
                 exact_fingerprint,repeat_fingerprint,evidence_cipher,submitted_at,retain_until)
            VALUES(@id,@sender,@recipient,@request,@policy,@decision,@rule,@key,@exact,@repeat,@cipher,@now,@retain)
            ON CONFLICT(sender_id,request_id) DO NOTHING
            """, ("id", message), ("sender", sender), ("recipient", recipient), ("request", request),
            ("policy", policy.Version), ("decision", (short)decision.Disposition), ("key", key.Id),
            ("exact", key.Fingerprint("exact", text)), ("repeat", repeat),
            ("cipher", key.Encrypt(message, sender, recipient, text)), ("now", now),
            ("retain", now + policy.MessageRetention));
        Nullable(insert, "rule", NpgsqlDbType.Text, decision.RuleId);
        if (await insert.ExecuteNonQueryAsync(ct) != 1) return new(SocialChatSendStatus.Conflict);
        await tx.CommitAsync(ct);
        return Receipt(message, decision.Disposition);
    }

    // Polling callers resolve a friend alias under the authenticated account.
    // Keyset history holds the same pair locks used for friend and block writes,
    // rechecking those settings before decrypting any deliverable message.
    internal async Task<IReadOnlyList<SocialChatDeliveredMessage>> ReadInboxAsync(Guid recipient,
        Guid sender, DateTimeOffset after, Guid afterId, int limit, CancellationToken ct)
    {
        if (!ValidPair(sender, recipient) || after.Offset != TimeSpan.Zero || limit is < 1 or > 50)
            return [];
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await CanChatAsync(db, tx, sender, recipient, ct)) return [];
        await using var select = Command(db, tx, """
            SELECT message_id,key_id,evidence_cipher,submitted_at FROM social_chat_messages_v1
            WHERE sender_id=@sender AND recipient_id=@recipient AND disposition=0 AND retain_until>@now
              AND (submitted_at,message_id)>(@after,@afterId)
            ORDER BY submitted_at,message_id LIMIT @limit
            """, ("sender", sender), ("recipient", recipient), ("now", Now()), ("after", after),
            ("afterId", afterId), ("limit", limit));
        var result = new List<SocialChatDeliveredMessage>(limit);
        await using var rows = await select.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            var messageId = rows.GetGuid(0);
            string? body = authority.FindKey(rows.GetString(1))?.Decrypt(
                messageId, sender, recipient, rows.GetFieldValue<byte[]>(2));
            if (body is null) return []; // preserve the cursor if a historical key is offline
            result.Add(new(messageId, body, rows.GetFieldValue<DateTimeOffset>(3)));
        }
        return result.AsReadOnly();
    }

    internal async Task<Guid?> OpenCaseAsync(Guid actor, Guid messageId, SocialChatCaseReason reason,
        CancellationToken ct)
    {
        if (actor == Guid.Empty || messageId == Guid.Empty || !Enum.IsDefined(reason) ||
            authority.ActivePolicy() is not { } policy) return null;
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await SocialProfileStore.LockActiveAccount(db, tx, actor, ct)) return null;
        var now = Now();
        var message = await ReadMessageAsync(db, tx, messageId, now, ct);
        if (message is null) return null;
        bool permitted = reason == SocialChatCaseReason.IncorrectFilter
            ? actor == message.Sender && message.Decision is SocialChatDisposition.Abuse or SocialChatDisposition.Harassment
            : actor == message.Recipient && message.Decision == SocialChatDisposition.Accepted;
        if (!permitted) return null;

        await using (var prior = Command(db, tx, """
            SELECT case_id FROM social_chat_cases_v1 WHERE message_id=@id AND opened_by=@actor AND reason=@reason
            """, ("id", messageId), ("actor", actor), ("reason", (short)reason)))
            if (await prior.ExecuteScalarAsync(ct) is Guid existing) return existing;
        var caseId = Guid.NewGuid();
        await using var insert = Command(db, tx, """
            INSERT INTO social_chat_cases_v1(case_id,message_id,opened_by,reason,state,version,created_at,review_deadline)
            VALUES (@case,@message,@actor,@reason,0,1,@at,@until)
            ON CONFLICT (message_id) DO NOTHING
            """, ("case", caseId), ("message", messageId), ("actor", actor), ("reason", (short)reason),
            ("at", now), ("until", now + policy.CaseRetention));
        if (await insert.ExecuteNonQueryAsync(ct) != 1) return null;
        await AppendEventAsync(db, tx, caseId, 1, actor, SocialChatCaseState.Open, now, ct);
        await tx.CommitAsync(ct);
        return caseId;
    }

    internal async Task<SocialChatReview?> ReadEvidenceAsync(Guid staff, Guid caseId, CancellationToken ct)
    {
        if (!Authorized(staff, SocialChatStaffPermission.ReadEvidence) || caseId == Guid.Empty) return null;
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        var current = await ReadCaseAsync(db, tx, caseId, Now(), ct);
        if (current is null || IsParticipant(staff, current) ||
            authority.FindKey(current.Message.KeyId) is not { } key) return null;
        var evidence = key.Decrypt(current.Message.Id, current.Message.Sender,
            current.Message.Recipient, current.Message.Cipher);
        return evidence is null ? null : new(caseId, current.Message.Sender, current.Reason,
            current.State, current.Version, current.Created, current.Message.PolicyVersion,
            current.Message.Decision, current.Message.RuleId, evidence);
    }

    internal async Task<SocialChatOwnCase?> ReadOwnCaseAsync(Guid actor, Guid caseId, CancellationToken ct)
    {
        if (actor == Guid.Empty || caseId == Guid.Empty) return null;
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        var current = await ReadCaseAsync(db, tx, caseId, Now(), ct);
        if (current is null || (actor != current.Message.Sender &&
            !(actor == current.OpenedBy && current.Reason != SocialChatCaseReason.IncorrectFilter))) return null;
        // Reporters receive case status only. Only a sanctioned subject can see
        // sanction details or the appeal deadline.
        bool subject = actor == current.Message.Sender;
        return new(caseId, current.State, current.Version,
            subject && current.State != SocialChatCaseState.Overturned ? current.Tier : null,
            subject && current.State != SocialChatCaseState.Overturned ? current.RestrictedUntil : null,
            subject && current.State == SocialChatCaseState.Confirmed ? current.AppealUntil : null);
    }

    // For ordinary reports, findingViolation means a staff-confirmed violation.
    // For a rejected-message review, it means the rejection was correct.
    internal Task<bool> DecideAsync(Guid staff, Guid caseId, long expected, bool findingViolation,
        CancellationToken ct) => TransitionAsync(staff, caseId, expected, ReviewAction.Decide, findingViolation, ct);

    internal Task<bool> AppealAsync(Guid sender, Guid caseId, long expected, CancellationToken ct) =>
        TransitionAsync(sender, caseId, expected, ReviewAction.Appeal, false, ct);

    internal Task<bool> ResolveAppealAsync(Guid staff, Guid caseId, long expected, bool upheld,
        CancellationToken ct) => TransitionAsync(staff, caseId, expected, ReviewAction.Resolve, upheld, ct);

    private enum ReviewAction { Decide, Appeal, Resolve }

    private async Task<bool> TransitionAsync(Guid actor, Guid caseId, long expected, ReviewAction action,
        bool finding, CancellationToken ct)
    {
        if (actor == Guid.Empty || caseId == Guid.Empty || expected is < 1 or long.MaxValue ||
            (action == ReviewAction.Decide && !Authorized(actor, SocialChatStaffPermission.Decide)) ||
            (action == ReviewAction.Resolve && !Authorized(actor, SocialChatStaffPermission.ResolveAppeal)))
            return false;
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        // Lock the sender first, as in SendAsync. All cases against the same
        // sender share this lock for escalation, appeals and send eligibility.
        Guid subject;
        await using (var lookup = Command(db, tx, """
            SELECT m.sender_id FROM social_chat_cases_v1 c JOIN social_chat_messages_v1 m USING(message_id)
            WHERE c.case_id=@id
            """, ("id", caseId)))
        {
            if (await lookup.ExecuteScalarAsync(ct) is not Guid account) return false;
            subject = account;
        }
        if (!await SocialProfileStore.LockActiveAccount(db, tx, subject, ct)) return false;
        var now = Now();
        var current = await ReadCaseAsync(db, tx, caseId, now, ct);
        if (current is null || current.Version != expected || current.Message.Sender != subject) return false;
        if (action != ReviewAction.Appeal && IsParticipant(actor, current)) return false;
        var next = current.State;
        if (action == ReviewAction.Decide && current.State == SocialChatCaseState.Open)
        {
            if (authority.ActivePolicy() is not { } policy) return false;
            short? tier = null;
            DateTimeOffset? restriction = null;
            next = finding ? SocialChatCaseState.Confirmed : SocialChatCaseState.Dismissed;
            if (current.Reason == SocialChatCaseReason.IncorrectFilter && finding)
                next = SocialChatCaseState.FilterUpheld;
            if (next == SocialChatCaseState.Confirmed)
            {
                await using var prior = Command(db, tx, """
                    SELECT count(*) FROM social_chat_cases_v1 c JOIN social_chat_messages_v1 m USING(message_id)
                    WHERE m.sender_id=@subject AND c.state IN (1,3,4) AND c.decided_at>=@since
                    """, ("subject", subject), ("since", now - policy.EscalationWindow));
                (tier, restriction) = policy.Escalate((long)(await prior.ExecuteScalarAsync(ct) ?? 0L), now);
            }
            await using var update = Command(db, tx, """
                UPDATE social_chat_cases_v1 SET state=@state,version=version+1,reviewer_id=@actor,
                  decided_at=@now,appeal_until=@appeal,sanction_tier=@tier,restricted_until=@restricted,
                  sanction_policy_version=@policy,review_deadline=GREATEST(review_deadline,@keep)
                WHERE case_id=@id AND version=@version
                """, ("state", (short)next), ("actor", actor), ("now", now),
                ("appeal", now + policy.AppealWindow), ("keep", now + policy.CaseRetention),
                ("id", caseId), ("version", expected));
            Nullable(update, "tier", NpgsqlDbType.Smallint, tier);
            Nullable(update, "restricted", NpgsqlDbType.TimestampTz, restriction);
            Nullable(update, "policy", NpgsqlDbType.Text, tier.HasValue ? policy.Version : null);
            if (await update.ExecuteNonQueryAsync(ct) != 1) return false;
        }
        else if (action == ReviewAction.Appeal && actor == subject &&
            current.State == SocialChatCaseState.Confirmed && current.AppealUntil is { } deadline && now < deadline)
        {
            if (authority.ActivePolicy() is not { } policy) return false;
            next = SocialChatCaseState.AppealPending;
            await using var update = Command(db, tx, """
                UPDATE social_chat_cases_v1 SET state=@state,version=version+1,
                  review_deadline=GREATEST(review_deadline,@keep)
                WHERE case_id=@id AND version=@version
                """, ("state", (short)next), ("id", caseId), ("version", expected),
                ("keep", now + policy.CaseRetention));
            if (await update.ExecuteNonQueryAsync(ct) != 1) return false;
        }
        else if (action == ReviewAction.Resolve && current.State == SocialChatCaseState.AppealPending &&
            current.Reviewer != actor)
        {
            next = finding ? SocialChatCaseState.Upheld : SocialChatCaseState.Overturned;
            await using var update = Command(db, tx, """
                UPDATE social_chat_cases_v1 SET state=@state,version=version+1,appeal_reviewer_id=@actor,resolved_at=@now
                WHERE case_id=@id AND version=@version
                """, ("state", (short)next), ("actor", actor), ("now", now),
                ("id", caseId), ("version", expected));
            if (await update.ExecuteNonQueryAsync(ct) != 1) return false;
        }
        else return false;
        await AppendEventAsync(db, tx, caseId, checked(expected + 1), actor, next, now, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    internal async Task<int> PruneAsync(Guid authorizedOperator, int limit, CancellationToken ct)
    {
        if (!Authorized(authorizedOperator, SocialChatStaffPermission.Retention) || limit is < 1 or > 1000)
            return 0;
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        var now = Now();
        var expired = new List<Guid>(limit);
        await using (var select = Command(db, tx, """
            SELECT m.message_id FROM social_chat_messages_v1 m
            WHERE m.retain_until<=@now AND NOT EXISTS (
                SELECT 1 FROM social_chat_cases_v1 c WHERE c.message_id=m.message_id AND c.review_deadline>@now)
            ORDER BY m.retain_until,m.message_id LIMIT @limit FOR UPDATE OF m SKIP LOCKED
            """, ("now", now), ("limit", limit)))
        await using (var rows = await select.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct)) expired.Add(rows.GetGuid(0));
        if (expired.Count == 0) return 0;
        // A fresh transaction statement snapshot sees any review committed
        // before the message lock was acquired.
        await using var delete = Command(db, tx, """
            DELETE FROM social_chat_messages_v1 m WHERE m.message_id=ANY(@ids) AND NOT EXISTS (
                SELECT 1 FROM social_chat_cases_v1 c WHERE c.message_id=m.message_id AND c.review_deadline>@now)
            """, ("now", now), ("ids", expired.ToArray()));
        var count = await delete.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return count;
    }

    // The operator must process a legally adjudicated erasure through the
    // authoritative account lifecycle. Require a deleted account state so it
    // cannot generate new messages while the bounded sweep is running.
    internal async Task<int> EraseDeletedAccountAsync(Guid staff, Guid target, int limit,
        CancellationToken ct)
    {
        if (!Authorized(staff, SocialChatStaffPermission.LegalErasure) || staff == target ||
            target == Guid.Empty || limit is < 1 or > 1000) return 0;
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await using (var account = Command(db, tx, """
            SELECT id FROM accounts WHERE id=@target AND status='deleted' FOR UPDATE
            """, ("target", target)))
            if (await account.ExecuteScalarAsync(ct) is null) return 0;
        await using var delete = Command(db, tx, """
            WITH owned AS (
                SELECT message_id FROM social_chat_messages_v1
                WHERE sender_id=@target OR recipient_id=@target ORDER BY message_id LIMIT @limit FOR UPDATE
            )
            DELETE FROM social_chat_messages_v1 m USING owned o WHERE m.message_id=o.message_id
            """, ("target", target), ("limit", limit));
        var count = await delete.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return count;
    }

    private sealed record StoredMessage(Guid Id, Guid Sender, Guid Recipient, SocialChatDisposition Decision,
        string PolicyVersion, string? RuleId, string KeyId, byte[] Cipher);

    private sealed record StoredCase(StoredMessage Message, Guid OpenedBy, SocialChatCaseReason Reason,
        SocialChatCaseState State, long Version, DateTimeOffset Created, Guid? Reviewer,
        DateTimeOffset? AppealUntil, short? Tier, DateTimeOffset? RestrictedUntil);

    private static async Task<StoredMessage?> ReadMessageAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        Guid messageId, DateTimeOffset now, CancellationToken ct)
    {
        await using var select = Command(db, tx, """
            SELECT message_id,sender_id,recipient_id,disposition,policy_version,rule_id,key_id,evidence_cipher
            FROM social_chat_messages_v1 WHERE message_id=@id AND retain_until>@now FOR UPDATE
            """, ("id", messageId), ("now", now));
        await using var rows = await select.ExecuteReaderAsync(ct);
        return await rows.ReadAsync(ct) ? Message(rows) : null;
    }

    private static async Task<StoredCase?> ReadCaseAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        Guid caseId, DateTimeOffset now, CancellationToken ct)
    {
        await using var select = Command(db, tx, """
            SELECT m.message_id,m.sender_id,m.recipient_id,m.disposition,m.policy_version,m.rule_id,
              m.key_id,m.evidence_cipher,c.opened_by,c.reason,c.state,c.version,c.created_at,
              c.reviewer_id,c.appeal_until,c.sanction_tier,c.restricted_until
            FROM social_chat_cases_v1 c JOIN social_chat_messages_v1 m USING(message_id)
            WHERE c.case_id=@case AND c.review_deadline>@now FOR UPDATE OF m
            """, ("case", caseId), ("now", now));
        await using var rows = await select.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct)) return null;
        return new(Message(rows), rows.GetGuid(8), (SocialChatCaseReason)rows.GetInt16(9),
            (SocialChatCaseState)rows.GetInt16(10), rows.GetInt64(11), rows.GetFieldValue<DateTimeOffset>(12),
            rows.IsDBNull(13) ? null : rows.GetGuid(13), NullableTime(rows, 14),
            rows.IsDBNull(15) ? null : rows.GetInt16(15), NullableTime(rows, 16));
    }

    private static DateTimeOffset? NullableTime(NpgsqlDataReader rows, int ordinal) =>
        rows.IsDBNull(ordinal) ? null : rows.GetFieldValue<DateTimeOffset>(ordinal);

    private static StoredMessage Message(NpgsqlDataReader rows) =>
        new(rows.GetGuid(0), rows.GetGuid(1), rows.GetGuid(2), (SocialChatDisposition)rows.GetInt16(3),
            rows.GetString(4), rows.IsDBNull(5) ? null : rows.GetString(5), rows.GetString(6),
            rows.GetFieldValue<byte[]>(7));

    private static async Task<bool> CanChatAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        Guid sender, Guid recipient, CancellationToken ct)
    {
        var key = SocialFriendPair.Empty(sender, recipient);
        if (!await SocialProfileStore.LockActiveAccount(db, tx, key.First, ct) ||
            !await SocialProfileStore.LockActiveAccount(db, tx, key.Second, ct)) return false;
        var pair = await SocialProfileStore.ReadPair(db, tx, key, ct);
        return pair is { Connection: SocialConnection.Friends, FirstBlocks: false, SecondBlocks: false };
    }

    private static async Task AppendEventAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid caseId, long version,
        Guid actor, SocialChatCaseState state, DateTimeOffset at, CancellationToken ct)
    {
        await using var audit = Command(db, tx, """
            INSERT INTO social_chat_case_events_v1(case_id,version,actor_id,state,occurred_at)
            VALUES (@case,@version,@actor,@state,@at)
            """, ("case", caseId), ("version", version), ("actor", actor), ("state", (short)state), ("at", at));
        await audit.ExecuteNonQueryAsync(ct);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var db = new NpgsqlConnection(connectionString);
        try { await db.OpenAsync(ct); return db; }
        catch { await db.DisposeAsync(); throw; }
    }

    private DateTimeOffset Now()
    {
        var utc=clock.GetUtcNow().ToUniversalTime();
        return utc.AddTicks(-(utc.Ticks%10)); // PostgreSQL timestamptz precision
    }

    private bool Authorized(Guid actor, SocialChatStaffPermission permission) =>
        actor != Guid.Empty && authority.HasStaffPermission(actor, permission);

    private static bool IsParticipant(Guid actor, StoredCase current) =>
        actor == current.Message.Sender || actor == current.Message.Recipient || actor == current.OpenedBy;

    private static bool ValidPair(Guid sender, Guid recipient) =>
        sender != Guid.Empty && recipient != Guid.Empty && sender != recipient;

    private static SocialChatSendReceipt Receipt(Guid id, SocialChatDisposition disposition) =>
        new(disposition == SocialChatDisposition.Accepted ? SocialChatSendStatus.Accepted : SocialChatSendStatus.Rejected, id);

    private static NpgsqlCommand Command(NpgsqlConnection db, NpgsqlTransaction tx, string sql,
        params (string Name, object Value)[] parameters)
    {
        var result = new NpgsqlCommand(sql, db, tx);
        foreach (var (name, value) in parameters) result.Parameters.AddWithValue(name, value);
        return result;
    }

    private static void Nullable(NpgsqlCommand command, string name, NpgsqlDbType type, object? value) =>
        command.Parameters.Add(name, type).Value = value ?? DBNull.Value;
}
