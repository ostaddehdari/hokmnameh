using Hokmnameh.Core;
using Npgsql;

namespace Hokmnameh.Api;

internal readonly record struct SponsoredRosterSeat(Guid? OriginalAccount, SponsoredSeatInput Display);
internal readonly record struct SponsoredRenderAttestation(Guid EvidenceId, SponsoredVerifiedExposure Exposure,
    DateTimeOffset ObservedAt);
internal sealed record SponsoredSkinSlotView(int Seat, string SkinId);
internal sealed record SponsoredSkinView(string Revision, Guid MatchId, IReadOnlyList<SponsoredSkinSlotView> Slots)
{
    internal const string ContractRevision = "sponsor-skin-presentation-v1";
}
internal sealed record SponsoredSkinExposureTotal(string SkinId, long VerifiedExposures);
internal enum SponsoredFreezeResult { Frozen, AlreadyFrozen, Conflict, Unavailable }

// Invoke only from trusted match-start/equipment/approval and render-verification adapters.
// There is no client write route. Sponsorship may be unavailable without affecting room authority.
internal sealed class SponsoredSkinStore(string connectionString)
{
    private sealed record LockedMatch(long Sequence, DateTimeOffset? EndedAt, DateTimeOffset Now);
    private sealed record FrozenSnapshot(DateTimeOffset FrozenAt, SponsoredSkinSnapshot Snapshot);
    private sealed record CommittedReceipt(SponsoredExposureReceipt Receipt, Guid EvidenceId, DateTimeOffset ObservedAt);

    internal async Task<SponsoredFreezeResult> FreezeAsync(Guid matchId, IReadOnlyList<SponsoredRosterSeat> roster,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(roster);
        var proposed = SponsoredSkinSnapshot.Capture(matchId, roster.Select(x => x.Display).ToArray());
        var accounts = new Guid?[SponsoredSkinSnapshot.SeatCount];
        var seenAccounts = new HashSet<Guid>();
        foreach (var seat in roster)
        {
            if (seat.OriginalAccount.HasValue != seat.Display.IsHuman ||
                seat.OriginalAccount is Guid account && (account == Guid.Empty || !seenAccounts.Add(account)))
                return SponsoredFreezeResult.Conflict;
            accounts[seat.Display.Seat] = seat.OriginalAccount;
        }
        // Free and Ranked both start with four original human accounts. A
        // not-yet-full waiting room cannot irrevocably freeze its cosmetics.
        if (seenAccounts.Count != SponsoredSkinSnapshot.SeatCount) return SponsoredFreezeResult.Unavailable;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var match = await LockMatchAsync(connection, tx, matchId, ct);
        if (match == null) return SponsoredFreezeResult.Unavailable;
        var committedRoster = await ReadRosterAsync(connection, tx, matchId, ct);
        if (!accounts.SequenceEqual(committedRoster))
            return SponsoredFreezeResult.Unavailable;

        var saved = await ReadSnapshotAsync(connection, tx, matchId, ct);
        if (saved != null)
            return proposed.Placements.SequenceEqual(saved.Snapshot.Placements)
                ? SponsoredFreezeResult.AlreadyFrozen : SponsoredFreezeResult.Conflict;
        if (match.Sequence != 0 || match.EndedAt.HasValue)
            return SponsoredFreezeResult.Unavailable;

        await using (var snapshot = Command(connection, tx, """
            INSERT INTO sponsored_skin_snapshots_v1(match_id) VALUES(@match)
            """, ("match", matchId)))
        {
            RequireOne(await snapshot.ExecuteNonQueryAsync(ct));
        }
        foreach (var placement in proposed.Placements)
        {
            await using var insert = Command(connection, tx, """
                INSERT INTO sponsored_skin_placements_v1(match_id, seat, campaign_id, skin_id)
                VALUES(@match, @seat, @campaign, @skin)
                """, ("match", matchId), ("seat", (short)placement.Seat),
                ("campaign", placement.CampaignId), ("skin", placement.SkinId));
            RequireOne(await insert.ExecuteNonQueryAsync(ct));
        }
        await tx.CommitAsync(ct);
        return SponsoredFreezeResult.Frozen;
    }

    internal async Task<SponsoredExposureDecision> RecordVerifiedAsync(SponsoredRenderAttestation attestation,
        CancellationToken ct)
    {
        var exposure = attestation.Exposure;
        if (attestation.EvidenceId == Guid.Empty || exposure.MatchId == Guid.Empty ||
            exposure.Seat is < 0 or >= SponsoredSkinSnapshot.SeatCount ||
            !UtcMicroseconds(attestation.ObservedAt)) return SponsoredExposureDecision.Conflict;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var match = await LockMatchAsync(connection, tx, exposure.MatchId, ct);
        if (match == null || match.Sequence <= 0 || attestation.ObservedAt > match.Now ||
            match.EndedAt is DateTimeOffset end && attestation.ObservedAt >= end)
            return SponsoredExposureDecision.Conflict;

        var saved = await ReadSnapshotAsync(connection, tx, exposure.MatchId, ct);
        if (saved == null || attestation.ObservedAt < saved.FrozenAt)
            return SponsoredExposureDecision.Conflict;
        var history = await ReadReceiptsAsync(connection, tx, exposure.MatchId, attestation.EvidenceId, ct);
        foreach (var prior in history.Where(x => x.EvidenceId == attestation.EvidenceId))
            if (prior.Receipt != new SponsoredExposureReceipt(exposure.MatchId, exposure.Seat,
                    exposure.CampaignId, exposure.SkinId) || prior.ObservedAt != attestation.ObservedAt)
                return SponsoredExposureDecision.Conflict;

        var decision = saved.Snapshot.CompareVerifiedExposure(exposure,
            history.Select(x => x.Receipt).ToArray(), out var receipt);
        if (decision != SponsoredExposureDecision.Record) return decision;

        // Verify control from the committed public transition stream as of the
        // observation. The proof provider still owns viewability verification.
        await using (var eligible = Command(connection, tx, """
            SELECT EXISTS (
                SELECT 1 FROM match_participants p
                WHERE p.match_id=@match AND p.seat=@seat AND p.account_id IS NOT NULL
                  AND EXISTS (SELECT 1 FROM match_events_v1 e WHERE e.match_id=p.match_id
                              AND e.sequence=1 AND e.happened_at<=@observed)
                  AND (SELECT e.kind FROM match_events_v1 e
                       WHERE e.match_id=p.match_id AND e.actor_seat=p.seat
                         AND e.happened_at<=@observed AND e.kind IN ('seat-abandoned','seat-reclaimed')
                       ORDER BY e.sequence DESC LIMIT 1) IS DISTINCT FROM 'seat-abandoned'
            )
            """, ("match", receipt.MatchId), ("seat", (short)receipt.Seat), ("observed", attestation.ObservedAt)))
        {
            if (await eligible.ExecuteScalarAsync(ct) is not true) return SponsoredExposureDecision.Conflict;
        }
        await using var insert = Command(connection, tx, """
            INSERT INTO sponsored_skin_receipts_v1(match_id, seat, campaign_id, skin_id, evidence_id,
                observed_at, recorded_at)
            VALUES(@match, @seat, @campaign, @skin, @evidence, @observed, @now)
            ON CONFLICT DO NOTHING
            """, ("match", receipt.MatchId), ("seat", (short)receipt.Seat), ("campaign", receipt.CampaignId),
            ("skin", receipt.SkinId), ("evidence", attestation.EvidenceId), ("observed", attestation.ObservedAt),
            ("now", match.Now));
        if (await insert.ExecuteNonQueryAsync(ct) != 1) return SponsoredExposureDecision.Conflict;
        await tx.CommitAsync(ct);
        return SponsoredExposureDecision.Record;
    }

    internal async Task<SponsoredSkinView?> ReadForParticipantAsync(Guid matchId, Guid accountId, CancellationToken ct)
    {
        if (matchId == Guid.Empty || accountId == Guid.Empty) return null;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var read = Command(connection, null, """
            SELECT p.seat, p.skin_id
            FROM sponsored_skin_snapshots_v1 s
            JOIN recorded_matches m ON m.id=s.match_id
            LEFT JOIN sponsored_skin_placements_v1 p ON p.match_id=s.match_id
            WHERE s.match_id=@match AND m.game_mode IN ('free','ranked') AND m.ruleset_version=@ruleset
              AND m.audit_sequence>0 AND m.ended_at IS NULL
              AND EXISTS (SELECT 1 FROM match_participants WHERE match_id=s.match_id AND account_id=@account)
            ORDER BY p.seat
            """, ("match", matchId), ("account", accountId), ("ruleset", ClassicRules.ImmutableId));
        await using var reader = await read.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var slots = new List<SponsoredSkinSlotView>(SponsoredSkinSnapshot.SeatCount);
        do
        {
            if (reader.IsDBNull(0)) continue;
            var skin = reader.GetString(1);
            if (!SponsoredSkinSnapshot.ValidSkinId(skin)) return null;
            slots.Add(new(reader.GetInt16(0), skin));
        } while (await reader.ReadAsync(ct));
        return new(SponsoredSkinView.ContractRevision, matchId, slots.AsReadOnly());
    }

    // Operator adapter must authorize campaign ownership before requesting its totals.
    internal async Task<IReadOnlyList<SponsoredSkinExposureTotal>> CountAsync(Guid campaignId,
        DateTimeOffset fromInclusive, DateTimeOffset toExclusive, CancellationToken ct)
    {
        if (campaignId == Guid.Empty || !UtcMicroseconds(fromInclusive) || !UtcMicroseconds(toExclusive) ||
            fromInclusive >= toExclusive || toExclusive - fromInclusive > TimeSpan.FromDays(92))
            throw new ArgumentException("Expected a campaign and bounded UTC reporting window.");
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var read = Command(connection, null, """
            SELECT skin_id, COUNT(*) FROM sponsored_skin_receipts_v1
            WHERE campaign_id=@campaign AND recorded_at>=@from AND recorded_at<@to
            GROUP BY skin_id ORDER BY skin_id
            """, ("campaign", campaignId), ("from", fromInclusive), ("to", toExclusive));
        await using var reader = await read.ExecuteReaderAsync(ct);
        var totals = new List<SponsoredSkinExposureTotal>();
        while (await reader.ReadAsync(ct)) totals.Add(new(reader.GetString(0), reader.GetInt64(1)));
        return totals.AsReadOnly();
    }

    private static async Task<LockedMatch?> LockMatchAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid matchId, CancellationToken ct)
    {
        // Same lock order as participant changes and public event appends.
        await using var cmd = Command(connection, tx, """
            SELECT audit_sequence, ended_at, clock_timestamp() FROM recorded_matches
            WHERE id=@match AND game_mode IN ('free','ranked') AND ruleset_version=@ruleset
            FOR UPDATE
            """, ("match", matchId), ("ruleset", ClassicRules.ImmutableId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1),
            reader.GetFieldValue<DateTimeOffset>(2));
    }

    private static async Task<Guid?[]> ReadRosterAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid matchId, CancellationToken ct)
    {
        await using var read = Command(connection, tx, """
            SELECT seat, account_id FROM match_participants WHERE match_id=@match
            """, ("match", matchId));
        await using var reader = await read.ExecuteReaderAsync(ct);
        var accounts = new Guid?[SponsoredSkinSnapshot.SeatCount];
        while (await reader.ReadAsync(ct))
            if (!reader.IsDBNull(1)) accounts[reader.GetInt16(0)] = reader.GetGuid(1);
        return accounts;
    }

    private static async Task<FrozenSnapshot?> ReadSnapshotAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid matchId, CancellationToken ct)
    {
        await using var read = Command(connection, tx, """
            SELECT s.frozen_at, p.seat, p.campaign_id, p.skin_id
            FROM sponsored_skin_snapshots_v1 s
            LEFT JOIN sponsored_skin_placements_v1 p ON p.match_id=s.match_id
            WHERE s.match_id=@match ORDER BY p.seat
            """, ("match", matchId));
        await using var reader = await read.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var frozenAt = reader.GetFieldValue<DateTimeOffset>(0);
        var seats = new SponsoredSeatInput[SponsoredSkinSnapshot.SeatCount];
        for (int i = 0; i < seats.Length; i++) seats[i] = new(i, false, false, null);
        do
        {
            if (reader.IsDBNull(1)) continue;
            short seat = reader.GetInt16(1);
            seats[seat] = new(seat, true, false, new ApprovedSponsoredSkin(reader.GetGuid(2), reader.GetString(3)));
        } while (await reader.ReadAsync(ct));
        return new(frozenAt, SponsoredSkinSnapshot.Capture(matchId, seats));
    }

    private static async Task<List<CommittedReceipt>> ReadReceiptsAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid matchId, Guid evidenceId, CancellationToken ct)
    {
        await using var read = Command(connection, tx, """
            SELECT match_id, seat, campaign_id, skin_id, evidence_id, observed_at
            FROM sponsored_skin_receipts_v1 WHERE match_id=@match OR evidence_id=@evidence
            """, ("match", matchId), ("evidence", evidenceId));
        await using var reader = await read.ExecuteReaderAsync(ct);
        var result = new List<CommittedReceipt>(SponsoredSkinSnapshot.SeatCount);
        while (await reader.ReadAsync(ct))
            result.Add(new(new SponsoredExposureReceipt(reader.GetGuid(0), reader.GetInt16(1), reader.GetGuid(2),
                reader.GetString(3)), reader.GetGuid(4), reader.GetFieldValue<DateTimeOffset>(5)));
        return result;
    }

    private static bool UtcMicroseconds(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero &&
        value.Ticks % 10 == 0;

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? tx, string sql,
        params (string Key, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection, tx);
        foreach (var (key, value) in parameters) command.Parameters.AddWithValue(key, value);
        return command;
    }

    private static void RequireOne(int changed)
    {
        if (changed != 1) throw new InvalidOperationException("Expected one sponsored skin row.");
    }
}
