using System.Data;
using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

internal sealed record SocialOwnSettings(SocialPrivacy Privacy, Guid PublicProfileId);

// Internal adapter only. It is not registered in Program and exposes no route.
// A caller must authenticate the actor and resolve target social aliases using
// approved discovery rules. Never bind either private account ID from user input.
internal sealed class SocialProfileStore(string connectionString)
{
    internal async Task<SocialOwnSettings?> EnsureOwnSettingsAsync(Guid actor, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (!await LockActiveAccount(c, tx, actor, ct)) return null;
        await EnsurePrivateRow(c, tx, actor, ct);
        var settings = await ReadSettings(c, tx, actor, ct);
        if (settings is null) return null;
        await tx.CommitAsync(ct);
        return settings;
    }

    internal async Task<SocialOwnSettings?> ChangePrivacyAsync(Guid actor, long expectedVersion,
        SocialVisibility visibility, bool allowRequests, bool allowLeaderboard,
        SocialRegionDisclosure regionDisclosure, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (!await LockActiveAccount(c, tx, actor, ct)) return null;
        var current = await ReadSettings(c, tx, actor, ct);
        if (current is null) return null;
        var next = SocialPrivacyPlanning.Change(actor, current.Privacy, expectedVersion,
            visibility, allowRequests, allowLeaderboard, regionDisclosure);
        if (next is null) return null;
        if (next.Version != current.Privacy.Version)
        {
            await using var write = new NpgsqlCommand("""
                UPDATE social_profiles_v1 SET visibility=@visibility,allow_friend_requests=@requests,
                    allow_leaderboard=@leaderboard,region_disclosure=@disclosure,version=@next
                WHERE account_id=@account AND version=@expected
                """, c, tx);
            write.Parameters.AddWithValue("visibility", (short)next.Visibility);
            write.Parameters.AddWithValue("requests", next.AllowFriendRequests);
            write.Parameters.AddWithValue("leaderboard", next.AllowLeaderboard);
            write.Parameters.AddWithValue("disclosure", (short)next.RegionDisclosure);
            write.Parameters.AddWithValue("next", next.Version);
            write.Parameters.AddWithValue("account", actor);
            write.Parameters.AddWithValue("expected", expectedVersion);
            if (await write.ExecuteNonQueryAsync(ct) != 1) return null;
        }
        await tx.CommitAsync(ct);
        return new(next, current.PublicProfileId);
    }

    // Every mutation locks both active account rows in canonical order. The
    // locks serialize initial missing-pair creation and any concurrent target
    // privacy change. The pair CAS and audit append then commit atomically.
    // A retry carrying a stale expectedVersion never reapplies the action.
    internal async Task<SocialFriendStatus> ApplyFriendActionAsync(Guid actor, Guid resolvedOther,
        long expectedVersion, SocialFriendAction action, CancellationToken ct)
    {
        if (actor == Guid.Empty || resolvedOther == Guid.Empty || actor == resolvedOther)
            return SocialFriendStatus.Unavailable;
        var key = SocialFriendPair.Empty(actor, resolvedOther);
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (!await LockActiveAccount(c, tx, key.First, ct) ||
            !await LockActiveAccount(c, tx, key.Second, ct))
            return SocialFriendStatus.Unavailable;

        var current = await ReadPair(c, tx, key, ct);
        if (current is null) return SocialFriendStatus.Conflict;
        SocialOwnSettings? target = null;
        if (action == SocialFriendAction.Request)
            target = await ReadSettings(c, tx, resolvedOther, ct);

        // A future invitation route must separately apply alias/discovery,
        // moderation and rate-limit decisions before calling this method.
        var now = DateTimeOffset.UtcNow;
        now = now.AddTicks(-(now.Ticks % 10)); // match PostgreSQL microsecond precision
        var change = current.Apply(actor, resolvedOther, expectedVersion, action, now, target?.Privacy);
        if (change.Status != SocialFriendStatus.Proposed) return change.Status;
        if (change.Pair is not { } next) return SocialFriendStatus.Conflict;

        await using (var write = new NpgsqlCommand("""
            INSERT INTO social_friend_pairs_v1
                (first_account_id,second_account_id,connection,requested_by,first_blocks,second_blocks,version,changed_at)
            VALUES (@first,@second,@connection,@requester,@firstBlocks,@secondBlocks,@version,@at)
            ON CONFLICT (first_account_id,second_account_id) DO UPDATE
                SET connection=EXCLUDED.connection,requested_by=EXCLUDED.requested_by,
                    first_blocks=EXCLUDED.first_blocks,second_blocks=EXCLUDED.second_blocks,
                    version=EXCLUDED.version,changed_at=EXCLUDED.changed_at
                WHERE social_friend_pairs_v1.version=@expected
            """, c, tx))
        {
            AddKey(write, next);
            write.Parameters.AddWithValue("connection", (short)next.Connection);
            write.Parameters.Add("requester", NpgsqlDbType.Uuid).Value =
                next.RequestedBy is Guid requester ? requester : (object)DBNull.Value;
            write.Parameters.AddWithValue("firstBlocks", next.FirstBlocks);
            write.Parameters.AddWithValue("secondBlocks", next.SecondBlocks);
            write.Parameters.AddWithValue("version", next.Version);
            write.Parameters.AddWithValue("at", next.ChangedAt);
            write.Parameters.AddWithValue("expected", current.Version);
            if (await write.ExecuteNonQueryAsync(ct) != 1) return SocialFriendStatus.StaleVersion;
        }
        await using (var audit = new NpgsqlCommand("""
            INSERT INTO social_friend_events_v1
                (event_id,first_account_id,second_account_id,actor_id,action,version,occurred_at)
            VALUES (@event,@first,@second,@actor,@action,@version,@at)
            """, c, tx))
        {
            AddKey(audit, next);
            audit.Parameters.AddWithValue("event", Guid.NewGuid());
            audit.Parameters.AddWithValue("actor", actor);
            audit.Parameters.AddWithValue("action", (short)action);
            audit.Parameters.AddWithValue("version", next.Version);
            audit.Parameters.AddWithValue("at", next.ChangedAt);
            if (await audit.ExecuteNonQueryAsync(ct) != 1) return SocialFriendStatus.Conflict;
        }
        await tx.CommitAsync(ct);
        return SocialFriendStatus.Proposed;
    }

    // No private identifier or unknown/blocked target distinction is present
    // in the returned view. No region is guessed: a directory and location
    // consent registry have not been installed.
    internal async Task<SocialPublicProfile?> ReadVisibleProfileAsync(Guid actor, Guid socialAlias,
        CancellationToken ct)
    {
        if (actor == Guid.Empty || socialAlias == Guid.Empty) return null;
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await using (var authorize = new NpgsqlCommand("""
            SELECT 1 FROM accounts WHERE id=@actor AND status='active'
            """, c, tx))
        {
            authorize.Parameters.AddWithValue("actor", actor);
            if (await authorize.ExecuteScalarAsync(ct) is null) return null;
        }

        SocialProfileSnapshot profile;
        await using (var query = new NpgsqlCommand("""
            SELECT s.account_id,s.visibility,s.allow_friend_requests,s.allow_leaderboard,s.region_disclosure,
                   s.version,p.nickname,coalesce(v.avatar_id,'avatar-01')
            FROM social_profiles_v1 s
            JOIN accounts a ON a.id=s.account_id AND a.status='active'
            JOIN profiles p ON p.account_id=s.account_id
            LEFT JOIN player_profiles_v1 v ON v.account_id=s.account_id
            WHERE s.public_profile_id=@alias
            """, c, tx))
        {
            query.Parameters.AddWithValue("alias", socialAlias);
            await using var r = await query.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            var privacy = ReadPrivacy(r, 0);
            profile = new(privacy, socialAlias, r.GetString(6), r.GetString(7), null);
        }
        var pair = actor == profile.Privacy.AccountId ? null :
            await ReadPair(c, tx, SocialFriendPair.Empty(actor, profile.Privacy.AccountId), ct);
        var view = SocialProfileProjection.ForViewer(actor, profile, pair);
        await tx.CommitAsync(ct);
        return view;
    }

    internal static async Task<bool> LockActiveAccount(NpgsqlConnection c, NpgsqlTransaction tx,
        Guid account, CancellationToken ct)
    {
        if (account == Guid.Empty) return false;
        await using var query = new NpgsqlCommand("""
            SELECT id FROM accounts WHERE id=@id AND status='active' FOR UPDATE
            """, c, tx);
        query.Parameters.AddWithValue("id", account);
        return await query.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task EnsurePrivateRow(NpgsqlConnection c, NpgsqlTransaction tx,
        Guid actor, CancellationToken ct)
    {
        await using var insert = new NpgsqlCommand("""
            INSERT INTO social_profiles_v1(account_id) VALUES (@id)
            ON CONFLICT (account_id) DO NOTHING
            """, c, tx);
        insert.Parameters.AddWithValue("id", actor);
        await insert.ExecuteNonQueryAsync(ct);
    }

    private static async Task<SocialOwnSettings?> ReadSettings(NpgsqlConnection c, NpgsqlTransaction tx,
        Guid account, CancellationToken ct)
    {
        await using var query = new NpgsqlCommand("""
            SELECT account_id,visibility,allow_friend_requests,allow_leaderboard,region_disclosure,
                   version,public_profile_id FROM social_profiles_v1 WHERE account_id=@id
            """, c, tx);
        query.Parameters.AddWithValue("id", account);
        await using var r = await query.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var privacy = ReadPrivacy(r, 0);
        var alias = r.GetGuid(6);
        return SocialPrivacyPlanning.Valid(privacy) && alias != Guid.Empty && alias != account
            ? new(privacy, alias) : null;
    }

    private static SocialPrivacy ReadPrivacy(NpgsqlDataReader r, int i) =>
        new(r.GetGuid(i), (SocialVisibility)r.GetInt16(i + 1), r.GetBoolean(i + 2), r.GetBoolean(i + 3),
            (SocialRegionDisclosure)r.GetInt16(i + 4), r.GetInt64(i + 5));

    internal static async Task<SocialFriendPair?> ReadPair(NpgsqlConnection c, NpgsqlTransaction tx,
        SocialFriendPair empty, CancellationToken ct)
    {
        await using var query = new NpgsqlCommand("""
            SELECT connection,requested_by,first_blocks,second_blocks,version,changed_at
            FROM social_friend_pairs_v1 WHERE first_account_id=@first AND second_account_id=@second
            """, c, tx);
        AddKey(query, empty);
        await using var r = await query.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return empty;
        return SocialFriendPair.FromCommitted(empty.First, empty.Second,
            (SocialConnection)r.GetInt16(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetBoolean(2),
            r.GetBoolean(3), r.GetInt64(4), r.GetFieldValue<DateTimeOffset>(5));
    }

    private static void AddKey(NpgsqlCommand command, SocialFriendPair key)
    {
        command.Parameters.AddWithValue("first", key.First);
        command.Parameters.AddWithValue("second", key.Second);
    }
}
