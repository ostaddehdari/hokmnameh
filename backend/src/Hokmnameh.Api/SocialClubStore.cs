using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

// Unregistered internal adapter. The caller is responsible for authentication,
// consent, eligibility, name moderation and creation entitlement. A locked
// club row serializes membership, score append and season closure. When account
// rows are needed, lock club first, then accounts in the canonical pair order.
internal sealed class SocialClubStore(string connectionString)
{
    internal async Task<SocialClubChange?> CreateAsync(Guid actor, Guid clubId, string approvedName,
        bool creationApproved, CancellationToken ct)
    {
        if (!creationApproved) return null;
        var change = SocialClub.Create(clubId, approvedName, actor, Guid.NewGuid(), Now());
        if (change is null) return null;
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (!await SocialProfileStore.LockActiveAccount(c, tx, actor, ct)) return null;
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO social_clubs_v1(club_id,name,version,closed,changed_at)
            VALUES (@club,@name,1,FALSE,@at) ON CONFLICT(club_id) DO NOTHING
            """, c, tx))
        {
            insert.Parameters.AddWithValue("club", clubId);
            insert.Parameters.AddWithValue("name", approvedName);
            insert.Parameters.AddWithValue("at", change.Club.ChangedAt);
            if (await insert.ExecuteNonQueryAsync(ct) != 1) return null;
        }
        await InsertMember(c, tx, clubId, change.Club.Members[actor], ct);
        await AppendAudit(c, tx, change.Audit, ct);
        await tx.CommitAsync(ct);
        return change;
    }

    internal async Task<SocialClubChange?> ApplyAsync(Guid clubId, Guid actor, long expectedVersion,
        SocialClubAction action, Guid subject, Guid invitationId, DateTimeOffset? expiresBefore,
        bool invitationOrMembershipApproved, CancellationToken ct)
    {
        if (clubId == Guid.Empty || actor == Guid.Empty) return null;
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var current = await ReadLocked(c, tx, clubId, ct);
        if (current is null || current.Version != expectedVersion || current.Closed) return null;

        SocialFriendPair? pair = null;
        var counterpart = action == SocialClubAction.Invite ? subject :
            action == SocialClubAction.Accept && current.Invitations.TryGetValue(actor, out var pendingInvite)
                ? pendingInvite.IssuedBy : Guid.Empty;
        if (action is SocialClubAction.Invite or SocialClubAction.Accept)
        {
            if (counterpart == Guid.Empty || counterpart == actor) return null;
            var key = SocialFriendPair.Empty(actor, counterpart);
            if (!await SocialProfileStore.LockActiveAccount(c, tx, key.First, ct) ||
                !await SocialProfileStore.LockActiveAccount(c, tx, key.Second, ct)) return null;
            pair = await SocialProfileStore.ReadPair(c, tx, key, ct);
        }
        else if (!await SocialProfileStore.LockActiveAccount(c, tx, actor, ct)) return null;

        Guid eventId = Guid.NewGuid();
        var now = Now();
        if (expiresBefore is { } expiration && expiration.Offset == TimeSpan.Zero)
            expiresBefore = expiration.AddTicks(-(expiration.Ticks % 10));
        SocialClubChange? change = action switch
        {
            SocialClubAction.Invite when expiresBefore.HasValue =>
                current.Invite(actor, expectedVersion, subject, invitationId, eventId, now,
                    expiresBefore.Value, pair, invitationOrMembershipApproved),
            SocialClubAction.Accept or SocialClubAction.Decline =>
                current.Answer(actor, expectedVersion, invitationId, action == SocialClubAction.Accept,
                    eventId, now, pair, invitationOrMembershipApproved),
            SocialClubAction.RevokeInvite => current.RevokeInvite(actor, expectedVersion, subject, invitationId, eventId, now),
            SocialClubAction.Remove => current.Remove(actor, expectedVersion, subject, eventId, now),
            SocialClubAction.Transfer => current.TransferLeadership(actor, expectedVersion, subject, eventId, now),
            SocialClubAction.Leave => current.Leave(actor, expectedVersion, eventId, now),
            _ => null
        };
        if (change is null) return null;

        await using (var update = new NpgsqlCommand("""
            UPDATE social_clubs_v1 SET version=@version,closed=@closed,changed_at=@at
            WHERE club_id=@club AND version=@expected
            """, c, tx))
        {
            update.Parameters.AddWithValue("version", change.Club.Version);
            update.Parameters.AddWithValue("closed", change.Club.Closed);
            update.Parameters.AddWithValue("at", change.Club.ChangedAt);
            update.Parameters.AddWithValue("club", clubId);
            update.Parameters.AddWithValue("expected", expectedVersion);
            if (await update.ExecuteNonQueryAsync(ct) != 1) return null;
        }

        // Remove obsolete invites before membership changes (issuer FK),
        // demote/remove old leaders before promoting a new one (unique index).
        foreach (var old in current.Invitations.Values)
            if (!change.Club.Invitations.TryGetValue(old.Invitee, out var next) || next != old)
                await ExecuteId(c, tx, "DELETE FROM social_club_invites_v1 WHERE club_id=@club AND invitation_id=@id",
                    clubId, old.InvitationId, ct);

        foreach (var old in current.Members.Values)
        {
            if (!change.Club.Members.ContainsKey(old.AccountId))
                await ExecuteId(c, tx, "DELETE FROM social_club_members_v1 WHERE club_id=@club AND account_id=@id",
                    clubId, old.AccountId, ct);
            else if (old.Role == SocialClubRole.Leader && change.Club.Members[old.AccountId].Role != old.Role)
                await SetRole(c, tx, clubId, change.Club.Members[old.AccountId], ct);
        }
        foreach (var member in change.Club.Members.Values)
        {
            if (!current.Members.TryGetValue(member.AccountId, out var old))
                await InsertMember(c, tx, clubId, member, ct);
            else if (old.Role != member.Role && old.Role != SocialClubRole.Leader)
                await SetRole(c, tx, clubId, member, ct);
        }
        foreach (var invite in change.Club.Invitations.Values)
            if (!current.Invitations.TryGetValue(invite.Invitee, out var old) || old != invite)
                await InsertInvite(c, tx, clubId, invite, ct);
        await AppendAudit(c, tx, change.Audit, ct);
        await tx.CommitAsync(ct);
        return change;
    }

    // Scores must be precomputed by the approved policy from authoritative
    // settled Ranked results. This adapter also verifies the historical
    // membership join event and absence of a subsequent leave/removal before
    // match start. It never scores practice/LAN or a current roster by guess.
    internal async Task<SocialClubScoreDecision> RecordScoreAsync(SocialClubScore evidence,
        RankedSeasonWindow season, bool approvedFinalRankedEvidence, CancellationToken ct)
    {
        if (!approvedFinalRankedEvidence || !SocialClubSeasonScores.Canonical(season))
            return SocialClubScoreDecision.Conflict;
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (!await LockClub(c, tx, evidence.ClubId, ct)) return SocialClubScoreDecision.Conflict;
        var history = await ScoreForMatch(c, tx, evidence.MatchId, evidence.AccountId, ct);
        var closed = await ReadClose(c, tx, evidence.ClubId, season.Id, ct);
        var decision = SocialClubSeasonScores.Plan(evidence, season, approvedFinalRankedEvidence, history, closed);
        if (decision != SocialClubScoreDecision.Append) return decision;

        // Approval alone does not establish a settled ranked result; bind it to durable rating history.
        await using(var official=new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM recorded_matches m JOIN ranked_rating_batches_v1 b ON b.match_id=m.id
                JOIN ranked_rating_history_v1 h ON h.match_id=m.id AND h.account_id=@account
                JOIN match_participants p ON p.match_id=m.id AND p.account_id=@account
                WHERE m.id=@match AND m.game_mode='ranked' AND m.started_at=@start AND m.ended_at>m.started_at
                  AND m.ended_at<=@at AND @at<=now() AND m.winning_team IS NOT NULL AND m.audit_checksum IS NOT NULL
                  AND length(m.audit_checksum)>0 AND b.result_id=@result AND b.season_id=@season
                  AND (SELECT count(DISTINCT account_id) FROM match_participants WHERE match_id=m.id)=4
                  AND (SELECT count(*) FROM ranked_rating_history_v1 WHERE match_id=m.id)=4)
            """,c,tx))
        {
            official.Parameters.AddWithValue("account",evidence.AccountId);official.Parameters.AddWithValue("match",evidence.MatchId);
            official.Parameters.AddWithValue("start",evidence.StartedAt);official.Parameters.AddWithValue("at",evidence.AdjudicatedAt);
            official.Parameters.AddWithValue("result",evidence.ResultId);official.Parameters.AddWithValue("season",evidence.SeasonId);
            if(await official.ExecuteScalarAsync(ct) is not true)return SocialClubScoreDecision.Conflict;
        }

        await using (var membership = new NpgsqlCommand("""
            SELECT 1 FROM social_club_audit_v1 joined
            WHERE joined.event_id=@membership AND joined.club_id=@club AND joined.subject_id=@account
              AND joined.action IN (0,2) AND joined.occurred_at <= @start
              AND NOT EXISTS (
                SELECT 1 FROM social_club_audit_v1 ended
                WHERE ended.club_id=joined.club_id AND ended.subject_id=joined.subject_id
                  AND ended.action IN (5,6) AND ended.version > joined.version
                  AND ended.occurred_at <= @start)
            """, c, tx))
        {
            membership.Parameters.AddWithValue("membership", evidence.MembershipAuditId);
            membership.Parameters.AddWithValue("club", evidence.ClubId);
            membership.Parameters.AddWithValue("account", evidence.AccountId);
            membership.Parameters.AddWithValue("start", evidence.StartedAt);
            if (await membership.ExecuteScalarAsync(ct) is null) return SocialClubScoreDecision.Conflict;
        }

        await using var insert = new NpgsqlCommand("""
            INSERT INTO social_club_scores_v1(match_id,account_id,club_id,result_id,membership_audit_id,
                season_id,policy_version,started_at,adjudicated_at,points)
            VALUES (@match,@account,@club,@result,@membership,@season,@policy,@start,@adjudicated,@points)
            ON CONFLICT(match_id,account_id) DO NOTHING
            """, c, tx);
        insert.Parameters.AddWithValue("match", evidence.MatchId);
        insert.Parameters.AddWithValue("account", evidence.AccountId);
        insert.Parameters.AddWithValue("club", evidence.ClubId);
        insert.Parameters.AddWithValue("result", evidence.ResultId);
        insert.Parameters.AddWithValue("membership", evidence.MembershipAuditId);
        insert.Parameters.AddWithValue("season", evidence.SeasonId);
        insert.Parameters.AddWithValue("policy", evidence.PolicyVersion);
        insert.Parameters.AddWithValue("start", evidence.StartedAt);
        insert.Parameters.AddWithValue("adjudicated", evidence.AdjudicatedAt);
        insert.Parameters.AddWithValue("points", evidence.Points);
        if (await insert.ExecuteNonQueryAsync(ct) != 1)
        {
            // A cross-club race cannot post twice; the unique key also fences
            // a contradictory retry with another club or result ID.
            var newHistory = await ScoreForMatch(c, tx, evidence.MatchId, evidence.AccountId, ct);
            return newHistory.Count == 0 ? SocialClubScoreDecision.Conflict :
                SocialClubSeasonScores.Plan(evidence, season, true, newHistory, closed);
        }
        await tx.CommitAsync(ct);
        return SocialClubScoreDecision.Append;
    }

    internal async Task<SocialClubSeasonClose?> CloseSeasonAsync(Guid clubId, RankedSeasonWindow season,
        Guid closingEventId, bool allResultsSettledAndClosureApproved, CancellationToken ct)
    {
        if (!allResultsSettledAndClosureApproved || !SocialClubSeasonScores.Canonical(season)) return null;
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (!await LockClub(c, tx, clubId, ct)) return null;
        var prior = await ReadClose(c, tx, clubId, season.Id, ct);
        var rows = new List<SocialClubScore>();
        await using (var query = new NpgsqlCommand("""
            SELECT club_id,account_id,match_id,result_id,membership_audit_id,season_id,policy_version,
                started_at,adjudicated_at,points
            FROM social_club_scores_v1 WHERE club_id=@club AND season_id=@season
            """, c, tx))
        {
            query.Parameters.AddWithValue("club", clubId);
            query.Parameters.AddWithValue("season", season.Id);
            await using var r = await query.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows.Add(ReadScore(r));
        }
        var closure = SocialClubSeasonScores.Close(clubId, season, closingEventId, Now(), true, rows, prior);
        if (closure is null || prior is not null) return closure;
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO social_club_season_closes_v1(club_id,season_id,closing_event_id,points,contributions,closed_at)
            VALUES (@club,@season,@event,@points,@count,@at)
            """, c, tx))
        {
            insert.Parameters.AddWithValue("club", clubId);
            insert.Parameters.AddWithValue("season", season.Id);
            insert.Parameters.AddWithValue("event", closingEventId);
            insert.Parameters.AddWithValue("points", closure.Points);
            insert.Parameters.AddWithValue("count", closure.Contributions);
            insert.Parameters.AddWithValue("at", closure.ClosedAt);
            if (await insert.ExecuteNonQueryAsync(ct) != 1) return null;
        }
        await tx.CommitAsync(ct);
        return closure;
    }

    private static async Task<bool> LockClub(NpgsqlConnection c, NpgsqlTransaction tx, Guid clubId, CancellationToken ct)
    {
        if (clubId == Guid.Empty) return false;
        await using var query = new NpgsqlCommand("SELECT 1 FROM social_clubs_v1 WHERE club_id=@club FOR UPDATE", c, tx);
        query.Parameters.AddWithValue("club", clubId);
        return await query.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<SocialClub?> ReadLocked(NpgsqlConnection c, NpgsqlTransaction tx, Guid clubId, CancellationToken ct)
    {
        string name;
        long version;
        bool closed;
        DateTimeOffset changedAt;
        await using (var query = new NpgsqlCommand("""
            SELECT name,version,closed,changed_at FROM social_clubs_v1 WHERE club_id=@club FOR UPDATE
            """, c, tx))
        {
            query.Parameters.AddWithValue("club", clubId);
            await using var r = await query.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            name = r.GetString(0); version = r.GetInt64(1); closed = r.GetBoolean(2);
            changedAt = r.GetFieldValue<DateTimeOffset>(3);
        }
        var members = new List<SocialClubMember>();
        var invites = new List<SocialClubInvite>();
        await using (var query = new NpgsqlCommand("""
            SELECT account_id,role,joined_at FROM social_club_members_v1 WHERE club_id=@club
            """, c, tx))
        {
            query.Parameters.AddWithValue("club", clubId);
            await using var r = await query.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) members.Add(new(r.GetGuid(0), (SocialClubRole)r.GetInt16(1),
                r.GetFieldValue<DateTimeOffset>(2)));
        }
        await using (var query = new NpgsqlCommand("""
            SELECT invitation_id,invitee_id,issued_by,expires_before FROM social_club_invites_v1 WHERE club_id=@club
            """, c, tx))
        {
            query.Parameters.AddWithValue("club", clubId);
            await using var r = await query.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) invites.Add(new(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2),
                r.GetFieldValue<DateTimeOffset>(3)));
        }
        return SocialClub.FromCommitted(clubId, name, version, closed, changedAt, members, invites);
    }

    private static async Task<List<SocialClubScore>> ScoreForMatch(NpgsqlConnection c, NpgsqlTransaction tx,
        Guid match, Guid account, CancellationToken ct)
    {
        await using var query = new NpgsqlCommand("""
            SELECT club_id,account_id,match_id,result_id,membership_audit_id,season_id,policy_version,
                started_at,adjudicated_at,points
            FROM social_club_scores_v1 WHERE match_id=@match AND account_id=@account
            """, c, tx);
        query.Parameters.AddWithValue("match", match);
        query.Parameters.AddWithValue("account", account);
        var rows = new List<SocialClubScore>();
        await using var r = await query.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) rows.Add(ReadScore(r));
        return rows;
    }

    private static SocialClubScore ReadScore(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetGuid(3), r.GetGuid(4), r.GetString(5), r.GetString(6),
            r.GetFieldValue<DateTimeOffset>(7), r.GetFieldValue<DateTimeOffset>(8), r.GetInt32(9));

    private static async Task<SocialClubSeasonClose?> ReadClose(NpgsqlConnection c, NpgsqlTransaction tx,
        Guid clubId, string seasonId, CancellationToken ct)
    {
        await using var query = new NpgsqlCommand("""
            SELECT closing_event_id,points,contributions,closed_at FROM social_club_season_closes_v1
            WHERE club_id=@club AND season_id=@season
            """, c, tx);
        query.Parameters.AddWithValue("club", clubId);
        query.Parameters.AddWithValue("season", seasonId);
        await using var r = await query.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new(clubId, seasonId, r.GetGuid(0), r.GetInt64(1), r.GetInt32(2),
            r.GetFieldValue<DateTimeOffset>(3)) : null;
    }

    private static async Task ExecuteId(NpgsqlConnection c, NpgsqlTransaction tx, string sql,
        Guid clubId, Guid id, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, c, tx);
        cmd.Parameters.AddWithValue("club", clubId);
        cmd.Parameters.AddWithValue("id", id);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Club row changed unexpectedly.");
    }

    private static async Task InsertMember(NpgsqlConnection c, NpgsqlTransaction tx,
        Guid club, SocialClubMember member, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO social_club_members_v1(club_id,account_id,role,joined_at)
            VALUES (@club,@account,@role,@at)
            """, c, tx);
        cmd.Parameters.AddWithValue("club", club);
        cmd.Parameters.AddWithValue("account", member.AccountId);
        cmd.Parameters.AddWithValue("role", (short)member.Role);
        cmd.Parameters.AddWithValue("at", member.JoinedAt);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task SetRole(NpgsqlConnection c, NpgsqlTransaction tx,
        Guid club, SocialClubMember member, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            UPDATE social_club_members_v1 SET role=@role WHERE club_id=@club AND account_id=@account
            """, c, tx);
        cmd.Parameters.AddWithValue("club", club);
        cmd.Parameters.AddWithValue("account", member.AccountId);
        cmd.Parameters.AddWithValue("role", (short)member.Role);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Club member changed unexpectedly.");
    }

    private static async Task InsertInvite(NpgsqlConnection c, NpgsqlTransaction tx,
        Guid club, SocialClubInvite invite, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO social_club_invites_v1(invitation_id,club_id,invitee_id,issued_by,expires_before)
            VALUES (@id,@club,@invitee,@issuer,@expires)
            """, c, tx);
        cmd.Parameters.AddWithValue("id", invite.InvitationId);
        cmd.Parameters.AddWithValue("club", club);
        cmd.Parameters.AddWithValue("invitee", invite.Invitee);
        cmd.Parameters.AddWithValue("issuer", invite.IssuedBy);
        cmd.Parameters.AddWithValue("expires", invite.ExpiresBefore);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task AppendAudit(NpgsqlConnection c, NpgsqlTransaction tx, SocialClubAudit row, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO social_club_audit_v1(event_id,club_id,action,actor_id,subject_id,invitation_id,
                previous_version,version,occurred_at)
            VALUES (@id,@club,@action,@actor,@subject,@invite,@previous,@version,@at)
            """, c, tx);
        cmd.Parameters.AddWithValue("id", row.EventId);
        cmd.Parameters.AddWithValue("club", row.ClubId);
        cmd.Parameters.AddWithValue("action", (short)row.Action);
        cmd.Parameters.AddWithValue("actor", row.Actor);
        cmd.Parameters.AddWithValue("subject", row.Subject);
        cmd.Parameters.Add("invite", NpgsqlDbType.Uuid).Value = row.InvitationId.HasValue
            ? row.InvitationId.Value : (object)DBNull.Value;
        cmd.Parameters.AddWithValue("previous", row.PreviousVersion);
        cmd.Parameters.AddWithValue("version", row.Version);
        cmd.Parameters.AddWithValue("at", row.OccurredAt);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static DateTimeOffset Now()
    {
        var now = DateTimeOffset.UtcNow;
        return now.AddTicks(-(now.Ticks % 10));
    }
}
