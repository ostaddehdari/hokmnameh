using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

// Internal service. Authentication, navigation authority, consent prompts,
// campaign approval and verified visibility are supplied by their respective trusted adapters.
internal sealed class AdInventoryStore(string connectionString, TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    internal AdPublicationStatus Publish(AdCampaignRevision campaign, AdCampaignApproval approval)
    {
        if (!campaign.Valid || !approval.ValidFor(campaign.Key, Now()))
            return AdPublicationStatus.Rejected;

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var insert = Cmd(conn, tx, """
            INSERT INTO ad_campaign_revisions_v1
                (campaign_id, revision, creative_asset_id, slot, starts_at, ends_at, region_code,
                 minimum_level, maximum_level, device_class, minimum_visible_ms, minimum_visible_bp,
                 approval_id, approved_at)
            VALUES (@campaign, @rev, @asset, @slot, @starts, @ends, @region, @min, @max, @device,
                    @ms, @bp, @decision, @approved)
            ON CONFLICT DO NOTHING
            """, ("campaign", campaign.Key.Id), ("rev", campaign.Key.Revision), ("asset", campaign.CreativeAssetId),
            ("slot", (short)campaign.Slot), ("starts", campaign.StartsAt), ("ends", campaign.EndsAt),
            ("ms", campaign.MinimumVisibleMilliseconds), ("bp", campaign.MinimumVisibleBasisPoints),
            ("decision", approval.DecisionId), ("approved", approval.ApprovedAt));
        NullableParam(insert, "region", NpgsqlDbType.Text, campaign.RegionCode);
        NullableParam(insert, "min", NpgsqlDbType.Integer, campaign.MinimumLevel);
        NullableParam(insert, "max", NpgsqlDbType.Integer, campaign.MaximumLevel);
        NullableParam(insert, "device", NpgsqlDbType.Smallint, campaign.Device is { } device ? (short)device : null);
        if (insert.ExecuteNonQuery() == 1)
        {
            tx.Commit();
            return AdPublicationStatus.Published;
        }
        var prior = ReadCampaign(conn, tx, campaign.Key);
        return prior is { } old && old.Campaign == campaign && old.Approval == approval
            ? AdPublicationStatus.AlreadyPublished : AdPublicationStatus.Conflict;
    }

    internal bool UpdateConsent(Guid accountId, Guid sessionId, long expectedRevision,
        bool region, bool level, bool device)
    {
        if (expectedRevision < 0 || expectedRevision == long.MaxValue) return false;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        if (!LockScope(conn, tx, accountId, sessionId, Now())) return false;
        var current = ReadConsent(conn, tx, accountId);
        if (current.Revision != expectedRevision) return false;
        using var cmd = Cmd(conn, tx, """
            INSERT INTO ad_targeting_consents_v1 (account_id, revision, allow_region, allow_level, allow_device)
            VALUES (@account, @revision, @region, @level, @device)
            ON CONFLICT (account_id) DO UPDATE SET revision=EXCLUDED.revision,
                allow_region=EXCLUDED.allow_region, allow_level=EXCLUDED.allow_level, allow_device=EXCLUDED.allow_device
            """, ("account", accountId), ("revision", expectedRevision + 1), ("region", region),
            ("level", level), ("device", device));
        RequireOne(cmd);
        tx.Commit();
        return true;
    }

    internal AdPlacementResult Issue(AdCampaignKey key, AdTargetingFacts facts, AdSurfaceObservation scene)
    {
        if (!key.Valid || scene.AccountId != facts.AccountId || scene.SessionId != facts.SessionId)
            return new(AdPlacementStatus.ScopeUnavailable);
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        // Match before account, matching the authoritative award writer's lock order.
        var endedAt = scene.MatchId is { } match ? LockCompletedMatch(conn, tx, match, facts.AccountId) : null;
        if (!LockScope(conn, tx, facts.AccountId, facts.SessionId, Now()))
            return new(AdPlacementStatus.ScopeUnavailable);
        var now = Now();
        var published = ReadCampaign(conn, tx, key);
        if (published is not { } found || !AdInventoryPolicy.CanPlace(found.Campaign, scene, now))
            return new(AdPlacementStatus.Unavailable);
        if (scene.MatchId.HasValue && !RecentlyCompleted(endedAt, now))
            return new(AdPlacementStatus.ScopeUnavailable);

        var campaign = found.Campaign;
        var consent = ReadConsent(conn, tx, facts.AccountId);
        int? level = campaign.MinimumLevel.HasValue && consent.Level ? ReadLevel(conn, tx, facts.AccountId) : null;
        if (!campaign.Matches(consent, facts, level)) return new(AdPlacementStatus.Unavailable);

        var scopeSession = scene.MatchId.HasValue ? (Guid?)null : facts.SessionId;
        using var lookup = Cmd(conn, tx, """
            SELECT p.placement_id, p.revision, p.session_id, p.consent_revision, p.issued_at, p.expires_at,
                   EXISTS (SELECT 1 FROM ad_impression_receipts_v1 r WHERE r.placement_id=p.placement_id)
            FROM ad_placements_v1 p
            WHERE p.campaign_id=@campaign AND p.slot=@slot AND p.account_id=@account
                AND p.scope_session_id IS NOT DISTINCT FROM @scope_session
                AND p.match_id IS NOT DISTINCT FROM @match
            """, ("campaign", key.Id), ("slot", (short)campaign.Slot), ("account", facts.AccountId));
        NullableParam(lookup, "scope_session", NpgsqlDbType.Uuid, scopeSession);
        NullableParam(lookup, "match", NpgsqlDbType.Uuid, scene.MatchId);
        using var scoped = lookup.ExecuteReader();
        var consentRevision = campaign.IsTargeted ? consent.Revision : 0;
        var priorId = scoped.Read() ? scoped.GetGuid(0) : (Guid?)null;
        if (priorId.HasValue)
        {
            if (scoped.GetBoolean(6)) return new(AdPlacementStatus.AlreadyBilled);
            if (scoped.GetInt32(1) == key.Revision && scoped.GetGuid(2) == facts.SessionId &&
                scoped.GetInt64(3) == consentRevision && scoped.GetFieldValue<DateTimeOffset>(5) > now)
            {
                return new(AdPlacementStatus.AlreadyIssued, new(priorId.Value, key, campaign.CreativeAssetId,
                    campaign.Slot, facts.AccountId, facts.SessionId, scene.MatchId, consentRevision,
                    scoped.GetFieldValue<DateTimeOffset>(4), scoped.GetFieldValue<DateTimeOffset>(5)));
            }
        }
        scoped.Close();
        var expires = now + AdInventoryPolicy.PlacementLifetime;
        if (expires > campaign.EndsAt) expires = campaign.EndsAt;
        if (expires - now < TimeSpan.FromMilliseconds(campaign.MinimumVisibleMilliseconds))
            return new(AdPlacementStatus.Unavailable);
        var placement = new AdPlacement(Guid.NewGuid(), key, campaign.CreativeAssetId, campaign.Slot,
            facts.AccountId, facts.SessionId, scene.MatchId, consentRevision, now, expires);

        using var write = Cmd(conn, tx, priorId.HasValue ? """
            UPDATE ad_placements_v1 SET placement_id=@id, revision=@rev, session_id=@session,
                consent_revision=@consent, issued_at=@issued, expires_at=@expires
            WHERE placement_id=@prior
            """ : """
            INSERT INTO ad_placements_v1
                (placement_id,campaign_id,revision,slot,account_id,session_id,scope_session_id,match_id,
                 consent_revision,issued_at,expires_at)
            VALUES (@id,@campaign,@rev,@slot,@account,@session,@scope_session,@match,@consent,@issued,@expires)
            """, ("id", placement.PlacementId), ("rev", key.Revision), ("session", facts.SessionId),
            ("consent", consentRevision), ("issued", now), ("expires", expires));
        if (priorId.HasValue) write.Parameters.AddWithValue("prior", priorId.Value);
        else
        {
            write.Parameters.AddWithValue("campaign", key.Id);
            write.Parameters.AddWithValue("slot", (short)campaign.Slot);
            write.Parameters.AddWithValue("account", facts.AccountId);
            NullableParam(write, "scope_session", NpgsqlDbType.Uuid, scopeSession);
            NullableParam(write, "match", NpgsqlDbType.Uuid, scene.MatchId);
        }
        RequireOne(write);
        tx.Commit();
        return new(AdPlacementStatus.Issued, placement);
    }

    internal AdImpressionStatus Record(AdVerifiedRender render)
    {
        if (render.PlacementId == Guid.Empty || render.EvidenceId == Guid.Empty || !render.Campaign.Valid)
            return AdImpressionStatus.Rejected;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var endedAt = render.MatchId is { } match ? LockCompletedMatch(conn, tx, match, render.AccountId) : null;
        if (!LockScope(conn, tx, render.AccountId, render.SessionId, Now()))
            return AdImpressionStatus.Rejected;
        var now = Now();
        var campaign = ReadCampaign(conn, tx, render.Campaign);
        if (campaign is not { } found) return AdImpressionStatus.Rejected;
        var placement = ReadPlacement(conn, tx, render.PlacementId, render.AccountId, render.SessionId, found.Campaign);
        if (placement is null || placement.Campaign != render.Campaign || placement.Slot != render.Slot ||
            placement.MatchId != render.MatchId || !string.Equals(placement.CreativeAssetId, render.CreativeAssetId,
                StringComparison.Ordinal))
            return AdImpressionStatus.Rejected;
        byte[] digest = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(render));
        var existing = ReadReceipt(conn, tx, render, digest);
        if (existing.HasValue) return existing.Value;
        if (!AdInventoryPolicy.ValidExposure(placement, found.Campaign, render, now) ||
            placement.MatchId.HasValue && !RecentlyCompleted(endedAt, now) ||
            found.Campaign.IsTargeted && ReadConsent(conn, tx, render.AccountId).Revision != placement.ConsentRevision)
            return AdImpressionStatus.Rejected;

        using var insert = Cmd(conn, tx, """
            INSERT INTO ad_impression_receipts_v1
                (placement_id,campaign_id,revision,slot,evidence_id,render_digest,recorded_at)
            VALUES (@placement,@campaign,@rev,@slot,@evidence,@digest,@now) ON CONFLICT DO NOTHING
            """, ("placement", render.PlacementId), ("campaign", render.Campaign.Id),
            ("rev", render.Campaign.Revision), ("slot", (short)render.Slot), ("evidence", render.EvidenceId),
            ("digest", digest), ("now", now));
        if (insert.ExecuteNonQuery() == 0) return ReadReceipt(conn, tx, render, digest) ?? AdImpressionStatus.Conflict;
        tx.Commit();
        return AdImpressionStatus.Recorded;
    }

    internal IReadOnlyList<AdBillingCount> ReadBillingSummary(DateTimeOffset fromInclusive, DateTimeOffset toExclusive)
    {
        if (!AdInventoryPolicy.Utc(fromInclusive) || !AdInventoryPolicy.Utc(toExclusive) ||
            toExclusive <= fromInclusive || toExclusive - fromInclusive > TimeSpan.FromDays(93))
            throw new ArgumentOutOfRangeException(nameof(toExclusive));

        using var conn = Open();
        using var tx = conn.BeginTransaction(IsolationLevel.ReadCommitted);
        using var cmd = Cmd(conn, tx, """
            SELECT campaign_id,revision,slot,count(*) FROM ad_impression_receipts_v1
            WHERE recorded_at>=@from AND recorded_at<@to
            GROUP BY campaign_id,revision,slot ORDER BY campaign_id,revision,slot
            """, ("from", fromInclusive), ("to", toExclusive));
        using var reader = cmd.ExecuteReader();
        var result = new List<AdBillingCount>();
        while (reader.Read())
            result.Add(new(new(reader.GetGuid(0), reader.GetInt32(1)), (AdSlot)reader.GetInt16(2), reader.GetInt64(3)));
        return result.AsReadOnly();
    }

    private static AdImpressionStatus? ReadReceipt(NpgsqlConnection conn, NpgsqlTransaction tx,
        AdVerifiedRender render, byte[] digest)
    {
        using var cmd = Cmd(conn, tx, """
            SELECT placement_id,evidence_id,render_digest FROM ad_impression_receipts_v1
            WHERE placement_id=@placement OR evidence_id=@evidence
            """, ("placement", render.PlacementId), ("evidence", render.EvidenceId));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return reader.GetGuid(0) == render.PlacementId && reader.GetGuid(1) == render.EvidenceId &&
            CryptographicOperations.FixedTimeEquals(reader.GetFieldValue<byte[]>(2), digest)
            ? AdImpressionStatus.Duplicate : AdImpressionStatus.Conflict;
    }

    private static AdPlacement? ReadPlacement(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid id, Guid accountId, Guid sessionId, AdCampaignRevision campaign)
    {
        using var cmd = Cmd(conn, tx, """
            SELECT campaign_id,revision,slot,match_id,consent_revision,issued_at,expires_at
            FROM ad_placements_v1 WHERE placement_id=@id AND account_id=@account AND session_id=@session
            """, ("id", id), ("account", accountId), ("session", sessionId));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new(id, new(r.GetGuid(0), r.GetInt32(1)), campaign.CreativeAssetId,
            (AdSlot)r.GetInt16(2), accountId, sessionId, r.IsDBNull(3) ? null : r.GetGuid(3),
            r.GetInt64(4), r.GetFieldValue<DateTimeOffset>(5), r.GetFieldValue<DateTimeOffset>(6)) : null;
    }

    private static (AdCampaignRevision Campaign, AdCampaignApproval Approval)? ReadCampaign(
        NpgsqlConnection conn, NpgsqlTransaction tx, AdCampaignKey key)
    {
        using var cmd = Cmd(conn, tx, """
            SELECT creative_asset_id,slot,starts_at,ends_at,region_code,minimum_level,maximum_level,
                device_class,minimum_visible_ms,minimum_visible_bp,approval_id,approved_at
            FROM ad_campaign_revisions_v1 WHERE campaign_id=@campaign AND revision=@rev
            """, ("campaign", key.Id), ("rev", key.Revision));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return (new(key, r.GetString(0), (AdSlot)r.GetInt16(1), AdFormat.Inline,
            r.GetFieldValue<DateTimeOffset>(2), r.GetFieldValue<DateTimeOffset>(3),
            r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetInt32(5),
            r.IsDBNull(6) ? null : r.GetInt32(6), r.IsDBNull(7) ? null : (AdDeviceClass)r.GetInt16(7),
            r.GetInt32(8), r.GetInt32(9)), new(key, r.GetGuid(10), r.GetFieldValue<DateTimeOffset>(11)));
    }

    private static AdTargetingConsent ReadConsent(NpgsqlConnection conn, NpgsqlTransaction tx, Guid account)
    {
        using var cmd = Cmd(conn, tx, """
            SELECT revision,allow_region,allow_level,allow_device FROM ad_targeting_consents_v1 WHERE account_id=@account
            """, ("account", account));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new(r.GetInt64(0), r.GetBoolean(1), r.GetBoolean(2), r.GetBoolean(3))
            : AdTargetingConsent.Private;
    }

    private static int? ReadLevel(NpgsqlConnection conn, NpgsqlTransaction tx, Guid account)
    {
        using var cmd = Cmd(conn, tx, "SELECT level FROM profiles WHERE account_id=@account", ("account", account));
        return cmd.ExecuteScalar() is int level ? level : null;
    }

    private static bool LockScope(NpgsqlConnection conn, NpgsqlTransaction tx, Guid account, Guid session, DateTimeOffset now)
    {
        if (account == Guid.Empty || session == Guid.Empty) return false;
        using var owner = Cmd(conn, tx, "SELECT status FROM accounts WHERE id=@account FOR UPDATE", ("account", account));
        if (owner.ExecuteScalar() as string != "active") return false;
        using var live = Cmd(conn, tx, """
            SELECT 1 FROM auth_sessions WHERE id=@session AND account_id=@account
                AND revoked_at IS NULL AND expires_at>@now FOR SHARE
            """, ("session", session), ("account", account), ("now", now));
        return live.ExecuteScalar() is int;
    }

    private static DateTimeOffset? LockCompletedMatch(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid match, Guid account)
    {
        using var cmd = Cmd(conn, tx, """
            SELECT m.ended_at FROM recorded_matches m
            WHERE m.id=@match AND m.game_mode IN ('free','ranked') AND m.winning_team IS NOT NULL
                AND m.ended_at>m.started_at
                AND EXISTS (SELECT 1 FROM match_participants p WHERE p.match_id=m.id AND p.account_id=@account)
            FOR SHARE OF m
            """, ("match", match), ("account", account));
        using var rows = cmd.ExecuteReader();
        return rows.Read() ? rows.GetFieldValue<DateTimeOffset>(0) : null;
    }

    private static bool RecentlyCompleted(DateTimeOffset? endedAt, DateTimeOffset now) =>
        endedAt is { } ended && ended <= now && ended > now - AdInventoryPolicy.PostMatchEligibility;

    private DateTimeOffset Now()
    {
        var value = time.GetUtcNow();
        return new(value.Ticks - value.Ticks % 10, TimeSpan.Zero);
    }

    private NpgsqlConnection Open()
    {
        var conn = new NpgsqlConnection(connectionString);
        conn.Open();
        return conn;
    }

    private static NpgsqlCommand Cmd(NpgsqlConnection conn, NpgsqlTransaction tx, string sql,
        params (string Name, object Value)[] args)
    {
        var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private static void NullableParam(NpgsqlCommand cmd, string name, NpgsqlDbType type, object? value) =>
        cmd.Parameters.Add(name, type).Value = value ?? DBNull.Value;

    private static void RequireOne(NpgsqlCommand cmd)
    {
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Expected one ad inventory row.");
    }
}
