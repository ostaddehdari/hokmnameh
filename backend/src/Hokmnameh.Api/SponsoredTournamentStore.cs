using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

internal sealed class SponsoredTournamentStore(string connectionString, SponsorTournamentAccess access)
{
    private sealed record CampaignRow(SponsorCampaignDraft Terms, Guid Organizer, bool Approved);
    private sealed record TournamentRow(SponsoredTournamentDraft Terms, Guid Organizer, bool Published,
        bool Withdrawn, int Reserved);

    private const string CampaignColumns = """
        c.campaign_id,c.revision,c.name,c.starts_at,c.ends_at,c.budget_minor,c.budget_currency,
        c.proposed_by,(c.approved_at IS NOT NULL)
        """;
    private const string TournamentColumns = """
        t.tournament_id,t.revision,t.campaign_id,t.campaign_revision,t.name,t.jurisdiction,t.opens_at,t.closes_at,
        t.starts_at,t.ends_at,t.capacity,t.minimum_level,t.minimum_fair_play_credit,t.allocated_budget_minor,
        t.proposed_prize_plan_sha256,t.proposed_by,(t.published_at IS NOT NULL),(t.withdrawn_at IS NOT NULL),
        t.seats_reserved
        """;

    internal Task<SponsorTournamentChange> ProposeCampaignAsync(Guid actor, SponsorCampaignDraft draft, CancellationToken ct) =>
        ChangeAsync(actor, SponsorStaffRole.Operator, draft.Valid, async (db, tx) =>
        {
            await using var cmd = Command(db, tx, """
                INSERT INTO sponsor_tournament_campaigns_v1
                    (campaign_id,revision,name,starts_at,ends_at,budget_minor,budget_currency,proposed_by)
                VALUES (@id,@revision,@name,@starts,@ends,@budget,@currency,@actor)
                ON CONFLICT (campaign_id,revision) DO NOTHING
                """, ("id", draft.Key.Id), ("revision", draft.Key.Revision), ("name", draft.Name),
                ("starts", draft.StartsAt), ("ends", draft.EndsAt), ("budget", draft.BudgetMinor),
                ("currency", draft.Currency), ("actor", actor));
            if (await cmd.ExecuteNonQueryAsync(ct) == 1) return SponsorTournamentChange.Applied;
            var prior = await ReadCampaignAsync(db, tx, draft.Key, ct);
            return prior is { } saved && saved.Organizer == actor && saved.Terms == draft
                ? SponsorTournamentChange.Replay : SponsorTournamentChange.Conflict;
        }, ct);

    internal Task<SponsorTournamentChange> ApproveCampaignAsync(Guid actor, SponsorRevision key, CancellationToken ct) =>
        ChangeAsync(actor, SponsorStaffRole.Reviewer, key.Valid, async (db, tx) =>
        {
            var campaign = await ReadCampaignAsync(db, tx, key, ct);
            if (campaign is null) return SponsorTournamentChange.Missing;
            if (campaign.Organizer == actor) return SponsorTournamentChange.Unauthorized;
            if (campaign.Approved) return SponsorTournamentChange.Replay;
            await using var cmd = Command(db, tx, """
                UPDATE sponsor_tournament_campaigns_v1 SET approved_at=clock_timestamp(),approved_by=@actor
                WHERE campaign_id=@id AND revision=@revision AND ends_at>clock_timestamp() AND approved_at IS NULL
                """, ("id", key.Id), ("revision", key.Revision), ("actor", actor));
            return await WriteResultAsync(cmd, ct);
        }, ct);

    internal Task<SponsorTournamentChange> ProposeTournamentAsync(Guid actor, SponsoredTournamentDraft draft,
        CancellationToken ct) =>
        ChangeAsync(actor, SponsorStaffRole.Operator, draft.Valid, async (db, tx) =>
        {
            await using var cmd = Command(db, tx, """
                INSERT INTO sponsor_tournament_terms_v1
                    (tournament_id,revision,campaign_id,campaign_revision,name,jurisdiction,opens_at,closes_at,
                     starts_at,ends_at,capacity,minimum_level,minimum_fair_play_credit,allocated_budget_minor,
                     proposed_prize_plan_sha256,proposed_by)
                VALUES (@id,@revision,@campaign,@campaign_revision,@name,@jurisdiction,@opens,@closes,@starts,
                    @ends,@capacity,@level,@credit,@budget,@prize,@actor)
                ON CONFLICT (tournament_id,revision) DO NOTHING
                """, ("id", draft.Key.Id), ("revision", draft.Key.Revision), ("campaign", draft.Campaign.Id),
                ("campaign_revision", draft.Campaign.Revision), ("name", draft.Name),
                ("jurisdiction", draft.Jurisdiction), ("opens", draft.OpensAt), ("closes", draft.ClosesAt),
                ("starts", draft.StartsAt), ("ends", draft.EndsAt), ("capacity", draft.Capacity),
                ("level", draft.MinimumLevel), ("credit", draft.MinimumFairPlayCredit),
                ("budget", draft.AllocatedBudgetMinor), ("actor", actor));
            cmd.Parameters.Add("prize", NpgsqlDbType.Text).Value = (object?)draft.ProposedPrizePlanSha256 ?? DBNull.Value;
            if (await cmd.ExecuteNonQueryAsync(ct) == 1) return SponsorTournamentChange.Applied;
            var prior = await ReadTournamentAsync(db, tx, draft.Key, ct);
            return prior is { } saved && saved.Organizer == actor && saved.Terms == draft
                ? SponsorTournamentChange.Replay : SponsorTournamentChange.Conflict;
        }, ct);

    internal Task<SponsorTournamentChange> ReviewJurisdictionAsync(Guid actor, SponsorRevision key,
        TournamentJurisdictionReview review, CancellationToken ct) =>
        ChangeAsync(actor, SponsorStaffRole.Reviewer, key.Valid && review.Valid, async (db, tx) =>
        {
            var row = await ReadTournamentAsync(db, tx, key, ct);
            if (row is null) return SponsorTournamentChange.Missing;
            if (row.Organizer == actor) return SponsorTournamentChange.Unauthorized;
            if (row.Terms.Jurisdiction != review.Jurisdiction) return SponsorTournamentChange.Invalid;
            await using (var prior = Command(db, tx, """
                SELECT evidence_sha256,approved,reviewed_by,valid_until
                FROM sponsor_tournament_legal_reviews_v1 WHERE tournament_id=@id AND revision=@revision
                """, ("id", key.Id), ("revision", key.Revision)))
            await using (var reader = await prior.ExecuteReaderAsync(ct))
            {
                if (await reader.ReadAsync(ct))
                    return reader.GetString(0) == review.EvidenceSha256 && reader.GetBoolean(1) == review.Approved &&
                        reader.GetGuid(2) == actor && Stamp(reader, 3) == review.ValidUntil
                        ? SponsorTournamentChange.Replay : SponsorTournamentChange.Conflict;
            }
            var now = await NowAsync(db, tx, ct);
            if (row.Published || now >= row.Terms.ClosesAt || review.ValidUntil <= now ||
                (review.Approved && review.ValidUntil < row.Terms.EndsAt))
                return SponsorTournamentChange.Invalid;
            await using var cmd = Command(db, tx, """
                INSERT INTO sponsor_tournament_legal_reviews_v1
                    (tournament_id,revision,jurisdiction,evidence_sha256,approved,reviewed_by,recorded_at,valid_until)
                VALUES (@id,@revision,@jurisdiction,@evidence,@approved,@actor,@now,@until)
                """, ("id", key.Id), ("revision", key.Revision), ("jurisdiction", review.Jurisdiction),
                ("evidence", review.EvidenceSha256), ("approved", review.Approved), ("actor", actor),
                ("now", now), ("until", review.ValidUntil));
            return await WriteResultAsync(cmd, ct);
        }, ct);

    internal Task<SponsorTournamentChange> PublishAsync(Guid actor, SponsorRevision key, CancellationToken ct) =>
        ChangeAsync(actor, SponsorStaffRole.Operator, key.Valid, async (db, tx) =>
        {
            var row = await ReadTournamentAsync(db, tx, key, ct);
            if (row is null) return SponsorTournamentChange.Missing;
            if (row.Withdrawn) return SponsorTournamentChange.Conflict;
            if (row.Published) return SponsorTournamentChange.Replay;
            var draft = row.Terms;
            if (draft.ProposedPrizePlanSha256 is not null) return SponsorTournamentChange.PrizePlanReviewOnly;
            // Each event takes its own lock first, then the common campaign lock.
            // The common lock serializes the whole approved budget across all events.
            var campaign = await ReadCampaignAsync(db, tx, draft.Campaign, ct);
            if (campaign is null || !campaign.Approved) return SponsorTournamentChange.CampaignUnavailable;
            if (draft.OpensAt < campaign.Terms.StartsAt || draft.EndsAt > campaign.Terms.EndsAt)
                return SponsorTournamentChange.OutsideCampaign;
            var now = await NowAsync(db, tx, ct);
            if (now >= draft.ClosesAt) return SponsorTournamentChange.Conflict;
            await using var review = Command(db, tx, """
                SELECT reviewed_by FROM sponsor_tournament_legal_reviews_v1
                WHERE tournament_id=@id AND revision=@revision AND jurisdiction=@jurisdiction
                    AND approved AND reviewed_by<>@organizer AND reviewed_by<>@actor AND valid_until>=@event_end
                """, ("id", key.Id), ("revision", key.Revision), ("jurisdiction", draft.Jurisdiction),
                ("organizer", row.Organizer), ("actor", actor), ("event_end", draft.EndsAt));
            if (await review.ExecuteScalarAsync(ct) is not Guid reviewer ||
                !access.Allows(reviewer, SponsorStaffRole.Reviewer))
                return SponsorTournamentChange.ReviewRequired;
            await using var allocated = Command(db, tx, """
                SELECT COALESCE(sum(allocated_budget_minor),0)::bigint FROM sponsor_tournament_terms_v1
                WHERE campaign_id=@campaign AND campaign_revision=@revision AND published_at IS NOT NULL
                """, ("campaign", draft.Campaign.Id), ("revision", draft.Campaign.Revision));
            var used = (long)(await allocated.ExecuteScalarAsync(ct))!;
            if (draft.AllocatedBudgetMinor > campaign.Terms.BudgetMinor - used)
                return SponsorTournamentChange.BudgetExceeded;
            await using var cmd = Command(db, tx, """
                UPDATE sponsor_tournament_terms_v1 SET published_by=@actor,published_at=@now
                WHERE tournament_id=@id AND revision=@revision AND published_at IS NULL
                """, ("id", key.Id), ("revision", key.Revision), ("actor", actor), ("now", now));
            return await WriteResultAsync(cmd, ct);
        }, ct);

    internal Task<SponsorTournamentChange> WithdrawAsync(Guid actor, SponsorRevision key, CancellationToken ct) =>
        ChangeAsync(actor, access.Allows(actor, SponsorStaffRole.Reviewer) ? SponsorStaffRole.Reviewer :
            SponsorStaffRole.Operator, key.Valid, async (db, tx) =>
        {
            var row = await ReadTournamentAsync(db, tx, key, ct);
            if (row is null) return SponsorTournamentChange.Missing;
            if (row.Withdrawn) return SponsorTournamentChange.Replay;
            if (!row.Published) return SponsorTournamentChange.Conflict;
            await using var cmd = Command(db, tx, """
                UPDATE sponsor_tournament_terms_v1 SET withdrawn_by=@actor,withdrawn_at=clock_timestamp()
                WHERE tournament_id=@id AND revision=@revision AND withdrawn_at IS NULL
                """, ("id", key.Id), ("revision", key.Revision), ("actor", actor));
            return await WriteResultAsync(cmd, ct);
        }, ct);

    internal Task<SponsorTournamentChange> RecordEligibilityAsync(Guid actor, SponsorRevision key,
        TournamentEligibilityReceipt evidence, CancellationToken ct) =>
        ChangeAsync(actor, SponsorStaffRole.Attestor, key.Valid && evidence.Valid && actor != evidence.AccountId,
            async (db, tx) =>
        {
            var row = await ReadTournamentAsync(db, tx, key, ct);
            if (row is null) return SponsorTournamentChange.Missing;
            if (row.Terms.Jurisdiction != evidence.Jurisdiction) return SponsorTournamentChange.Invalid;
            await using (var prior = Command(db, tx, """
                SELECT tournament_id,revision,account_id,attested_by,expires_at,age_eligible,region_eligible
                FROM sponsor_tournament_eligibility_v1 WHERE evidence_id=@evidence
                """, ("evidence", evidence.EvidenceId)))
            await using (var reader = await prior.ExecuteReaderAsync(ct))
            {
                if (await reader.ReadAsync(ct))
                    return reader.GetGuid(0) == key.Id && reader.GetInt32(1) == key.Revision &&
                        reader.GetGuid(2) == evidence.AccountId && reader.GetGuid(3) == actor &&
                        Stamp(reader, 4) == evidence.ExpiresAt && reader.GetBoolean(5) == evidence.AgeEligible &&
                        reader.GetBoolean(6) == evidence.RegionEligible
                        ? SponsorTournamentChange.Replay : SponsorTournamentChange.Conflict;
            }
            var now = await NowAsync(db, tx, ct);
            if (!row.Published || row.Withdrawn || now >= row.Terms.ClosesAt || evidence.ExpiresAt <= now ||
                evidence.ExpiresAt > row.Terms.EndsAt)
                return SponsorTournamentChange.Invalid;
            await using var cmd = Command(db, tx, """
                INSERT INTO sponsor_tournament_eligibility_v1
                    (evidence_id,tournament_id,revision,jurisdiction,account_id,attested_by,attested_at,expires_at,
                     age_eligible,region_eligible)
                SELECT @evidence,@id,@revision,@jurisdiction,a.id,@actor,@now,@expires,@age,@region
                FROM accounts a WHERE a.id=@account AND a.status='active' AND NOT a.is_guest
                    AND a.phone_verified_at IS NOT NULL
                """, ("evidence", evidence.EvidenceId), ("id", key.Id), ("revision", key.Revision),
                ("jurisdiction", evidence.Jurisdiction), ("account", evidence.AccountId), ("actor", actor),
                ("now", now), ("expires", evidence.ExpiresAt), ("age", evidence.AgeEligible),
                ("region", evidence.RegionEligible));
            return await WriteResultAsync(cmd, ct);
        }, ct);

    internal async Task<SponsoredEntryView> RegisterAsync(Guid actor, SponsorRevision key, CancellationToken ct)
    {
        if (!key.Valid || actor == Guid.Empty) return new("Invalid");
        await using var db = new NpgsqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        // All writers serialize on this tournament revision. Read account facts
        // after acquiring the lock so concurrent submitters do not use old facts.
        var row = await ReadTournamentAsync(db, tx, key, ct);
        if (row is null || !row.Published) return new("Missing");
        var facts = await ReadAccountFactsAsync(db, tx, actor, ct);
        if (facts is null) return new("Unauthorized");
        await using (var prior = Command(db, tx, """
            SELECT registration_id,revision FROM sponsor_tournament_registrations_v1
            WHERE tournament_id=@id AND account_id=@actor
            """, ("id", key.Id), ("actor", actor)))
        await using (var reader = await prior.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
                return new(nameof(TournamentEntryStatus.AlreadyRegistered), reader.GetGuid(0), reader.GetInt32(1));
        }
        if (row.Withdrawn) return new("Withdrawn");
        var now = await NowAsync(db, tx, ct);
        var terms = row.Terms;
        if (facts.Value.Credit < 0) return new(nameof(TournamentEntryStatus.FairPlayCreditTooLow));
        var verified = await ReadEligibilityAsync(db, tx, key, actor, now, ct);
        var policy = new TournamentEntryPolicy(key.Id, key.Revision, true, terms.OpensAt, terms.ClosesAt,
            terms.Capacity, terms.MinimumLevel, terms.MinimumFairPlayCredit);
        var eligibility = new TournamentEligibility(key.Id, key.Revision, actor, facts.Value.Level,
            facts.Value.Credit, verified.Age, verified.Region);
        var roster = new TournamentRosterSnapshot(key.Id, key.Revision, row.Reserved, row.Reserved, actor, null);
        var decision = TournamentRegistration.Evaluate(policy, eligibility, roster, now);
        if (decision.Status != TournamentEntryStatus.Eligible) return new(decision.Status.ToString());

        var registration = Guid.NewGuid();
        await using (var insert = Command(db, tx, """
            INSERT INTO sponsor_tournament_registrations_v1(registration_id,tournament_id,revision,account_id,registered_at)
            VALUES (@registration,@id,@revision,@actor,@now)
            """, ("registration", registration), ("id", key.Id), ("revision", key.Revision),
            ("actor", actor), ("now", now)))
            if (await insert.ExecuteNonQueryAsync(ct) != 1) return new("Conflict");
        await using (var reserve = Command(db, tx, """
            UPDATE sponsor_tournament_terms_v1 SET seats_reserved=seats_reserved+1
            WHERE tournament_id=@id AND revision=@revision AND seats_reserved=@previous AND seats_reserved<capacity
                AND withdrawn_at IS NULL AND clock_timestamp()<closes_at
            """, ("id", key.Id), ("revision", key.Revision), ("previous", row.Reserved)))
            if (await reserve.ExecuteNonQueryAsync(ct) != 1) return new("Conflict");
        await tx.CommitAsync(ct);
        return new("Registered", registration, key.Revision);
    }

    internal Task<List<SponsoredTournamentView>> ReadPublicAsync(CancellationToken ct) => ReadListAsync(
        $"SELECT {TournamentColumns},c.name FROM sponsor_tournament_terms_v1 t " +
        """
        JOIN sponsor_tournament_campaigns_v1 c USING (campaign_id)
        WHERE c.revision=t.campaign_revision AND t.published_at IS NOT NULL AND t.withdrawn_at IS NULL
            AND t.ends_at>clock_timestamp()
        ORDER BY t.opens_at,t.tournament_id LIMIT 100
        """, reader =>
        {
            var row = ReadTournament(reader);
            var t = row.Terms;
            return new SponsoredTournamentView(t.Key.Id, t.Key.Revision, t.Name, reader.GetString(19),
                t.OpensAt, t.ClosesAt, t.StartsAt, t.EndsAt, t.Capacity, row.Reserved, t.MinimumLevel,
                t.MinimumFairPlayCredit, t.Jurisdiction);
        }, ct);

    internal Task<List<SponsorCampaignView>> ReadCampaignsAsync(CancellationToken ct) => ReadListAsync(
        $"SELECT {CampaignColumns},m.allocated,m.events,m.players FROM sponsor_tournament_campaigns_v1 c " +
        """
        CROSS JOIN LATERAL (
            SELECT COALESCE(sum(t.allocated_budget_minor),0)::bigint AS allocated,count(*) AS events,
                COALESCE(sum(t.seats_reserved),0)::bigint AS players
            FROM sponsor_tournament_terms_v1 t
            WHERE t.campaign_id=c.campaign_id AND t.campaign_revision=c.revision AND t.published_at IS NOT NULL
        ) m ORDER BY c.proposed_at DESC,c.campaign_id,c.revision DESC LIMIT 100
        """, reader =>
        {
            var row = ReadCampaign(reader);
            return new SponsorCampaignView(row.Terms, row.Approved, reader.GetInt64(9), reader.GetInt64(10),
                reader.GetInt64(11));
        }, ct);

    internal Task<List<SponsorTournamentAdminView>> ReadTournamentsAsync(CancellationToken ct) => ReadListAsync(
        $"SELECT {TournamentColumns},r.approved,c.budget_currency FROM sponsor_tournament_terms_v1 t " +
        """
        JOIN sponsor_tournament_campaigns_v1 c ON c.campaign_id=t.campaign_id AND c.revision=t.campaign_revision
        LEFT JOIN sponsor_tournament_legal_reviews_v1 r ON r.tournament_id=t.tournament_id AND r.revision=t.revision
        ORDER BY t.proposed_at DESC,t.tournament_id,t.revision DESC LIMIT 100
        """, reader =>
        {
            var row = ReadTournament(reader);
            return new SponsorTournamentAdminView(row.Terms, reader.IsDBNull(19) ? null : reader.GetBoolean(19),
                row.Published, row.Withdrawn, row.Reserved, reader.GetString(20));
        }, ct);

    internal async Task<SponsorStaffRole?> ReadRoleAsync(Guid actor, CancellationToken ct)
    {
        var role = access.Role(actor);
        if (role is null) return null;
        await using var db = new NpgsqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(VerifiedQuery, db);
        cmd.Parameters.AddWithValue("actor", actor);
        return await cmd.ExecuteScalarAsync(ct) is null ? null : role;
    }

    private async Task<SponsorTournamentChange> ChangeAsync(Guid actor, SponsorStaffRole role, bool valid,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<SponsorTournamentChange>> work, CancellationToken ct)
    {
        if (!access.Allows(actor, role)) return SponsorTournamentChange.Unauthorized;
        if (!valid) return SponsorTournamentChange.Invalid;
        await using var db = new NpgsqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        try
        {
            if (!await IsVerifiedAsync(db, tx, actor, ct)) return SponsorTournamentChange.Unauthorized;
            var result = await work(db, tx);
            if (result == SponsorTournamentChange.Applied)
            {
                // Hold the actor's current authorization facts until commit.
                // Acquire this share lock after the affected event/campaign row.
                await using var fence = Command(db, tx, VerifiedQuery + " FOR SHARE", ("actor", actor));
                if (await fence.ExecuteScalarAsync(ct) is null) return SponsorTournamentChange.Unauthorized;
                await tx.CommitAsync(ct);
            }
            return result;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        { return SponsorTournamentChange.Conflict; }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        { return SponsorTournamentChange.Missing; }
    }

    private static async Task<bool> IsVerifiedAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid actor,
        CancellationToken ct)
    {
        // No account lock is taken before the tournament row. That keeps the
        // write order consistent with registrations which inspect live facts.
        await using var cmd = Command(db, tx, VerifiedQuery, ("actor", actor));
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private const string VerifiedQuery = """
        SELECT 1 FROM accounts WHERE id=@actor AND status='active' AND NOT is_guest
            AND phone_verified_at IS NOT NULL
        """;

    private static async Task<(int Level, int Credit)?> ReadAccountFactsAsync(NpgsqlConnection db,
        NpgsqlTransaction tx, Guid actor, CancellationToken ct)
    {
        await using var cmd = Command(db, tx, """
            SELECT p.level,r.score FROM accounts a JOIN profiles p ON p.account_id=a.id
            JOIN player_reputation_v1 r ON r.account_id=a.id
            WHERE a.id=@actor AND a.status='active' AND NOT a.is_guest AND a.phone_verified_at IS NOT NULL
            FOR SHARE OF a,p,r
            """, ("actor", actor));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? (reader.GetInt32(0), reader.GetInt32(1)) : null;
    }

    private async Task<(bool Age, bool Region)> ReadEligibilityAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        SponsorRevision key, Guid actor, DateTimeOffset now, CancellationToken ct)
    {
        await using var cmd = Command(db, tx, """
            SELECT expires_at,age_eligible,region_eligible,attested_by FROM sponsor_tournament_eligibility_v1
            WHERE tournament_id=@id AND revision=@revision AND account_id=@actor
            ORDER BY ordinal DESC LIMIT 1
            """, ("id", key.Id), ("revision", key.Revision), ("actor", actor));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || Stamp(reader, 0) <= now ||
            !access.Allows(reader.GetGuid(3), SponsorStaffRole.Attestor))
            return (false, false);
        return (reader.GetBoolean(1), reader.GetBoolean(2));
    }

    private static async Task<CampaignRow?> ReadCampaignAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        SponsorRevision key, CancellationToken ct)
    {
        await using var cmd = Command(db, tx, $"SELECT {CampaignColumns} FROM sponsor_tournament_campaigns_v1 c " +
            "WHERE campaign_id=@id AND revision=@revision FOR UPDATE", ("id", key.Id), ("revision", key.Revision));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadCampaign(reader) : null;
    }

    private static async Task<TournamentRow?> ReadTournamentAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        SponsorRevision key, CancellationToken ct)
    {
        await using var cmd = Command(db, tx, $"SELECT {TournamentColumns} FROM sponsor_tournament_terms_v1 t " +
            "WHERE tournament_id=@id AND revision=@revision FOR UPDATE", ("id", key.Id), ("revision", key.Revision));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadTournament(reader) : null;
    }

    private static CampaignRow ReadCampaign(NpgsqlDataReader r) => new(
        new(new(r.GetGuid(0), r.GetInt32(1)), r.GetString(2), Stamp(r, 3), Stamp(r, 4), r.GetInt64(5), r.GetString(6)),
        r.GetGuid(7), r.GetBoolean(8));

    private static TournamentRow ReadTournament(NpgsqlDataReader r) => new(
        new(new(r.GetGuid(0), r.GetInt32(1)), new(r.GetGuid(2), r.GetInt32(3)), r.GetString(4), r.GetString(5),
            Stamp(r, 6), Stamp(r, 7), Stamp(r, 8), Stamp(r, 9), r.GetInt32(10), r.GetInt32(11),
            r.GetInt32(12), r.GetInt64(13), r.IsDBNull(14) ? null : r.GetString(14)),
        r.GetGuid(15), r.GetBoolean(16), r.GetBoolean(17), r.GetInt32(18));

    private async Task<List<T>> ReadListAsync<T>(string sql, Func<NpgsqlDataReader, T> convert, CancellationToken ct)
    {
        await using var db = new NpgsqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, db);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var items = new List<T>();
        while (await r.ReadAsync(ct)) items.Add(convert(r));
        return items;
    }

    private static async Task<DateTimeOffset> NowAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        CancellationToken ct)
    {
        await using var cmd = Command(db, tx, "SELECT clock_timestamp()");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new InvalidOperationException("Database clock unavailable.");
        return Stamp(r, 0);
    }

    private static DateTimeOffset Stamp(NpgsqlDataReader r, int column) => r.GetFieldValue<DateTimeOffset>(column);
    private static async Task<SponsorTournamentChange> WriteResultAsync(NpgsqlCommand cmd, CancellationToken ct) =>
        await cmd.ExecuteNonQueryAsync(ct) == 1 ? SponsorTournamentChange.Applied : SponsorTournamentChange.Conflict;

    private static NpgsqlCommand Command(NpgsqlConnection db, NpgsqlTransaction tx, string sql,
        params (string Name, object Value)[] parameters)
    {
        var cmd = new NpgsqlCommand(sql, db, tx);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
}
