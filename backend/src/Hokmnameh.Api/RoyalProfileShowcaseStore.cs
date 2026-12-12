using System.Data;
using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

internal sealed record RoyalOwnShowcase(long Version, bool Visible, long ProfileVersion,
    IReadOnlyList<RoyalContentRevision> Selected);

// Only an authenticated server adapter may supply the actor and these
// committed, immutable catalog snapshots. The review reader must use the
// supplied transaction and must never take a match lock after an account lock.
internal sealed class RoyalProfileShowcaseStore(string connectionString,
    RoyalPublishedCollections collections, RoyalStoryRegistry stories,
    Func<NpgsqlConnection, NpgsqlTransaction, RoyalRewardKey, bool?> readReviewHold)
{
    internal async Task<RoyalOwnShowcase?> ReadOwnAsync(Guid actor, CancellationToken ct)
    {
        if (actor == Guid.Empty) return null;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        if (!await IsActive(connection, transaction, actor, ct)) return null;
        var profile = await ReadProfile(connection, transaction, actor, byAlias: false, ct);
        if (profile is null) return null;
        var settings = await ReadSettings(connection, transaction, actor, ct);
        if (settings is null) return null;
        await transaction.CommitAsync(ct);
        return Own(settings, profile.Privacy);
    }

    internal async Task<RoyalOwnShowcase?> ReplaceAsync(Guid actor, long expectedVersion,
        long expectedProfileVersion, IReadOnlyCollection<RoyalContentRevision>? selection, CancellationToken ct)
    {
        if (actor == Guid.Empty || selection is not { Count: >= 1 and <= RoyalShowcaseSettings.MaximumItems })
            return null;
        var selected = selection.ToArray();
        if (!RoyalShowcaseSettings.ValidSelection(selected)) return null;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        if (!await SocialProfileStore.LockActiveAccount(connection, transaction, actor, ct)) return null;
        var profile = await ReadProfile(connection, transaction, actor, byAlias: false, ct);
        var settings = await ReadSettings(connection, transaction, actor, ct);
        if (profile is null || settings is null) return null;
        var next = settings.Replace(actor, expectedVersion, expectedProfileVersion, profile.Privacy, selected);
        if (next is null) return null;
        foreach (var key in selected)
        {
            if (await ReadOwnedArtwork(connection, transaction, actor, key, persian: false, ct) is null)
                return null;
        }
        if (!await WriteSettings(connection, transaction, settings.Version, next, ct)) return null;
        await transaction.CommitAsync(ct);
        return Own(next, profile.Privacy);
    }

    internal async Task<bool> HideAsync(Guid actor, CancellationToken ct)
    {
        if (actor == Guid.Empty) return false;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        if (!await SocialProfileStore.LockActiveAccount(connection, transaction, actor, ct)) return false;
        // Initialize the ordinary private profile only if absent so this hide
        // still fences a subsequent first enable based on showcase version zero.
        await using (var ensure = Command(connection, transaction, """
            INSERT INTO social_profiles_v1(account_id) VALUES (@account)
            ON CONFLICT (account_id) DO NOTHING
            """, ("account", actor)))
        {
            await ensure.ExecuteNonQueryAsync(ct);
        }

        // Revocation only needs the monotone version. Even malformed legacy
        // selections can be cleared without waiting for repair or moderation.
        long current;
        await using (var read = Command(connection, transaction, """
            SELECT version FROM royal_showcase_settings_v1 WHERE account_id=@account
            """, ("account", actor)))
        {
            current = await read.ExecuteScalarAsync(ct) is long found ? found : 0;
        }
        var next = RoyalShowcaseSettings.Revoked(actor, current);
        if (!await WriteSettings(connection, transaction, current, next, ct)) return false;
        await transaction.CommitAsync(ct);
        return true;
    }

    // Public-facing adapters must use an active authenticated viewer, the
    // opaque social alias, and no response cache. Every read starts a new
    // snapshot of current consent, blocks and effective completion.
    internal async Task<RoyalPublicShowcase?> ReadVisibleAsync(Guid viewer, Guid alias, bool persian,
        CancellationToken ct)
    {
        if (viewer == Guid.Empty || alias == Guid.Empty) return null;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        if (!await IsActive(connection, transaction, viewer, ct)) return null;
        var profile = await ReadProfile(connection, transaction, alias, byAlias: true, ct);
        if (profile is null) return null;
        var subject = profile.Privacy.AccountId;
        var settings = await ReadSettings(connection, transaction, subject, ct);
        if (settings is null || !settings.Enabled) return null;
        var pair = viewer == subject ? null : await SocialProfileStore.ReadPair(connection, transaction,
            SocialFriendPair.Empty(viewer, subject), ct);
        if (!settings.VisibleTo(viewer, profile.Privacy, pair)) return null;

        var artwork = new List<RoyalShowcaseArtwork>(settings.Selected.Count);
        foreach (var key in settings.Selected)
        {
            var item = await ReadOwnedArtwork(connection, transaction, subject, key, persian, ct);
            if (item is not null) artwork.Add(item);
        }

        await transaction.CommitAsync(ct);
        return artwork.Count == 0 ? null : new(profile.PublicProfileId, artwork.AsReadOnly());
    }

    private async Task<RoyalShowcaseArtwork?> ReadOwnedArtwork(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid account, RoyalContentRevision key, bool persian, CancellationToken ct)
    {
        var definition = collections.ReadExisting(key.Id, key.Revision);
        if (definition is null || RoyalShowcaseContent.Fiction(stories, definition.Story, persian) is not { } artwork)
            return null;
        await using (var completion = Command(connection, transaction, """
            SELECT 1 FROM royal_completions_v1
            WHERE account_id=@account AND collection_id=@id AND collection_revision=@revision
            """, ("account", account), ("id", key.Id), ("revision", key.Revision)))
        {
            if (await completion.ExecuteScalarAsync(ct) is null) return null;
        }
        if (readReviewHold(connection, transaction, new RoyalRewardKey(account, key.Id, key.Revision)) != false)
            return null;

        var effective = RoyalAwardLedger.ReadActivePieces(connection, transaction, account, key.Id, key.Revision);
        return effective.All(definition.Collection.ContainsPiece) &&
            effective.Distinct(StringComparer.Ordinal).Count() == effective.Length &&
            definition.Collection.NextUnowned(effective) is null ? artwork : null;
    }

    private static RoyalOwnShowcase Own(RoyalShowcaseSettings settings, SocialPrivacy privacy) =>
        new(settings.Version, settings.VisibleTo(privacy.AccountId, privacy, null), privacy.Version, settings.Selected);

    private static async Task<bool> IsActive(NpgsqlConnection c, NpgsqlTransaction tx, Guid account,
        CancellationToken ct)
    {
        await using var query = Command(c, tx, "SELECT 1 FROM accounts WHERE id=@account AND status='active'",
            ("account", account));
        return await query.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<SocialOwnSettings?> ReadProfile(NpgsqlConnection c, NpgsqlTransaction tx,
        Guid value, bool byAlias, CancellationToken ct)
    {
        const string select = """
            SELECT s.account_id,s.visibility,s.allow_friend_requests,s.allow_leaderboard,
                   s.region_disclosure,s.version,s.public_profile_id
            FROM social_profiles_v1 s JOIN accounts a ON a.id=s.account_id AND a.status='active'
            """;
        await using var query = Command(c, tx, select + (byAlias ? " WHERE s.public_profile_id=@value" :
            " WHERE s.account_id=@value"), ("value", value));
        await using var reader = await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var account = reader.GetGuid(0);
        var privacy = new SocialPrivacy(account, (SocialVisibility)reader.GetInt16(1), reader.GetBoolean(2),
            reader.GetBoolean(3), (SocialRegionDisclosure)reader.GetInt16(4), reader.GetInt64(5));
        var alias = reader.GetGuid(6);
        return alias == Guid.Empty || alias == account || !SocialPrivacyPlanning.Valid(privacy)
            ? null : new(privacy, alias);
    }

    private static async Task<RoyalShowcaseSettings?> ReadSettings(NpgsqlConnection c, NpgsqlTransaction tx,
        Guid account, CancellationToken ct)
    {
        await using var query = Command(c, tx, """
            SELECT s.version,s.enabled,s.consent_profile_version,i.position,i.collection_id,i.collection_revision
            FROM royal_showcase_settings_v1 s
            LEFT JOIN royal_showcase_items_v1 i ON i.account_id=s.account_id
            WHERE s.account_id=@account ORDER BY i.position
            """, ("account", account));
        await using var reader = await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return RoyalShowcaseSettings.Empty(account);
        var version = reader.GetInt64(0);
        var enabled = reader.GetBoolean(1);
        long? profileVersion = reader.IsDBNull(2) ? null : reader.GetInt64(2);
        if (enabled != profileVersion.HasValue) return null;
        var items = new List<RoyalContentRevision>();
        do
        {
            if (reader.IsDBNull(3)) continue;
            if (reader.GetInt16(3) != items.Count) return null;
            items.Add(new(reader.GetString(4), reader.GetString(5)));
        } while (await reader.ReadAsync(ct));
        return RoyalShowcaseSettings.FromCommitted(account, version, profileVersion, items);
    }

    private static async Task<bool> WriteSettings(NpgsqlConnection c, NpgsqlTransaction tx, long expected,
        RoyalShowcaseSettings next, CancellationToken ct)
    {
        await using (var save = Command(c, tx, """
            INSERT INTO royal_showcase_settings_v1(account_id,version,enabled,consent_profile_version)
            VALUES(@account,@version,@enabled,@profileVersion)
            ON CONFLICT (account_id) DO UPDATE SET version=EXCLUDED.version,enabled=EXCLUDED.enabled,
                consent_profile_version=EXCLUDED.consent_profile_version
            WHERE royal_showcase_settings_v1.version=@expected
            """, ("account", next.AccountId), ("version", next.Version), ("enabled", next.Enabled), ("expected", expected)))
        {
            save.Parameters.Add("profileVersion", NpgsqlDbType.Bigint).Value =
                next.ConsentProfileVersion is { } version ? version : (object)DBNull.Value;
            if (await save.ExecuteNonQueryAsync(ct) != 1) return false;
        }
        await using (var delete = Command(c, tx, """
            DELETE FROM royal_showcase_items_v1 WHERE account_id=@account
            """, ("account", next.AccountId)))
        {
            await delete.ExecuteNonQueryAsync(ct);
        }
        for (short i = 0; i < next.Selected.Count; i++)
        {
            var key = next.Selected[i];
            await using var insert = Command(c, tx, """
                INSERT INTO royal_showcase_items_v1(account_id,position,collection_id,collection_revision)
                VALUES(@account,@position,@id,@revision)
                """, ("account", next.AccountId), ("position", i), ("id", key.Id), ("revision", key.Revision));
            if (await insert.ExecuteNonQueryAsync(ct) != 1) return false;
        }
        return true;
    }

    private static NpgsqlCommand Command(NpgsqlConnection c, NpgsqlTransaction tx, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, c, tx);
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return command;
    }
}
