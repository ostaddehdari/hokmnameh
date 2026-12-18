using Hokmnameh.Core;
using Npgsql;

namespace Hokmnameh.Api;

// Neither approval nor mode/schedule is supplied by a player. A trusted host
// must explicitly enable this version after security and moderation acceptance.
internal sealed record TableReactionReleasePolicy(string Revision, bool Approved, int ChooseSeconds, int ReadSeconds)
{
    internal const string Current = "table-reaction-postmatch-v1";
    internal bool Valid => Approved && Revision == Current && ChooseSeconds is >= 10 and <= 30 && ReadSeconds is >= 30 and <= 120;
}
internal enum TableReactionResult { Unavailable, Invalid, Closed, Accepted, Replay, Conflict }
internal enum TableReactionPhase { Choosing, Released, Closed }
internal sealed record TableReactionItem(int Seat, string PresetId);
internal sealed record TableReactionView(string Revision, TableReactionPhase Phase, int OwnSeat, bool CanChoose,
    int RemainingMilliseconds,
    string? OwnChoice, IReadOnlyList<int> MutedSeats, IReadOnlyList<TableReactionItem> Items,
    IReadOnlyList<int> ReportedSeats);

// Independent of gameplay state, audit cursor and reveal data. All operations
// serialize on the match/window, bind the authenticated account to its immutable
// original seat, and use server time. Nothing is registered in HTTP or DI here.
internal sealed class TableReactionDelivery(string connectionString, TableReactionReleasePolicy policy)
{
    private sealed record Window(Guid MatchId, int Seat, bool MaySend, DateTimeOffset ReleaseAt, DateTimeOffset ExpiresAt,
        DateTimeOffset Now)
    {
        internal TableReactionPhase Phase => Now >= ExpiresAt ? TableReactionPhase.Closed :
            Now >= ReleaseAt ? TableReactionPhase.Released : TableReactionPhase.Choosing;
    }

    // The authorized result read can initialize only a current candidate for
    // the same original seat. This cheap precheck keeps unaffiliated requests
    // and expired or active rounds out of the replay/proof verifier.
    internal bool IsRecentCandidate(Guid matchId, Guid accountId)
    {
        if (!policy.Valid || matchId == Guid.Empty || accountId == Guid.Empty) return false;
        using var c = Open();
        using var cmd = new NpgsqlCommand("""
            SELECT EXISTS (
              SELECT 1 FROM recorded_matches r
              JOIN match_participants p ON p.match_id=r.id AND p.account_id=@account
              JOIN match_events_v1 e ON e.match_id=r.id AND e.sequence=r.audit_sequence
              WHERE r.id=@match AND r.game_mode='free' AND e.kind='round-closed' AND e.actor_seat=-1
                AND e.happened_at<=clock_timestamp()
                AND e.happened_at>clock_timestamp()-(@seconds * interval '1 second')
            )
            """, c);
        cmd.Parameters.AddWithValue("account", accountId);
        cmd.Parameters.AddWithValue("match", matchId);
        cmd.Parameters.AddWithValue("seconds", policy.ChooseSeconds);
        return cmd.ExecuteScalar() is true;
    }

    // Rebuild only AFTER durable completion and a recent candidate check.
    // A final round is not by itself a finished match: rebuild the authoritative
    // complete replay (including the private proof) and check terminal Classic
    // state, then dispose proof before persisting only terminal sequence/time.
    // Current durable replay adapter supports free games; practice, LAN and
    // unimplemented ranked authority do not get a reaction window.
    internal TableReactionResult OpenFreeResult(Guid matchId, PostgresMatchStore matchStore)
    {
        if (matchId == Guid.Empty || !policy.Valid)
            return TableReactionResult.Unavailable;
        var recovery = matchStore.LoadRecovery(matchId);
        if (recovery is not { } facts) return TableReactionResult.Unavailable;
        DateTimeOffset terminalAt;
        long sequence;
        var seats = (Guid?[])facts.Checkpoint.Seats.Clone();
        int senderMask = 15;
        using (facts.Bundle)
        using (facts.Pending)
        {
            if (facts.Pending != null || facts.Checkpoint.GameMode != "free" || seats.Length != 4 ||
                seats.Any(x => x is null || x == Guid.Empty) || seats.Distinct().Count() != 4 ||
                facts.Bundle.MatchId != matchId || facts.Bundle.AuditSequence != facts.Checkpoint.StateVersion)
                return TableReactionResult.Unavailable;
            var replay = MatchReplay.Rebuild(facts.Bundle);
            if (replay.Game.Phase != GamePhase.Finished || replay.ClosedRounds != replay.Game.Round ||
                facts.Bundle.Events.LastOrDefault() is not { Kind: "round-closed", ActorSeat: -1 } terminal)
                return TableReactionResult.Unavailable;
            sequence = terminal.Sequence;
            terminalAt = terminal.Timestamp;
            // No bot-controlled seat may submit a choice. Abandon/reclaim is
            // derived from validated durable events, not a client seat claim.
            foreach (var e in facts.Bundle.Events)
                if (e.Kind == "seat-abandoned") senderMask &= ~(1 << e.ActorSeat);
                else if (e.Kind == "seat-reclaimed") senderMask |= 1 << e.ActorSeat;
        }
        // Fixed common window starts at the persisted terminal event, never the
        // first request or the time a player clicks a reaction.
        var releaseAt = terminalAt.AddSeconds(policy.ChooseSeconds);
        var expiresAt = releaseAt.AddSeconds(policy.ReadSeconds);
        using var c = Open(); using var tx = c.BeginTransaction();
        using (var guard = Cmd(c, tx, """
            SELECT audit_sequence FROM recorded_matches WHERE id=@match AND game_mode='free'
            FOR UPDATE
            """, ("match", matchId)))
            if (guard.ExecuteScalar() is not long committed || committed != sequence)
                return TableReactionResult.Conflict;
        // The locked match row also serializes roster writers and event appends.
        using (var check = Cmd(c, tx, """
            SELECT p.seat,p.account_id FROM match_participants p WHERE p.match_id=@match ORDER BY p.seat
            """, ("match", matchId)))
        using (var reader = check.ExecuteReader())
        {
            for (int seat = 0; seat < 4; seat++)
                if (!reader.Read() || reader.GetInt16(0) != seat || reader.IsDBNull(1) ||
                    reader.GetGuid(1) != seats[seat]!.Value) return TableReactionResult.Conflict;
            if (reader.Read()) return TableReactionResult.Conflict;
        }
        using (var prior = Cmd(c, tx, """
            SELECT terminal_sequence,terminal_at,release_at,expires_at,policy_revision
            FROM table_reaction_windows_v1 WHERE match_id=@match
            """, ("match", matchId)))
        using (var reader = prior.ExecuteReader())
            if (reader.Read())
                return reader.GetInt64(0) == sequence &&
                    reader.GetFieldValue<DateTimeOffset>(1) == terminalAt &&
                    reader.GetFieldValue<DateTimeOffset>(2) == releaseAt &&
                    reader.GetFieldValue<DateTimeOffset>(3) == expiresAt &&
                    reader.GetString(4) == policy.Revision ? TableReactionResult.Replay : TableReactionResult.Conflict;
        // A late finalization never reopens an old match's window.
        using (var stamp = Cmd(c, tx, "SELECT clock_timestamp()"))
            if (stamp.ExecuteScalar() is not DateTime now || now.Kind != DateTimeKind.Utc ||
                new DateTimeOffset(now) < terminalAt || new DateTimeOffset(now) >= releaseAt)
                return TableReactionResult.Closed;
        using (var insert = Cmd(c, tx, """
            INSERT INTO table_reaction_windows_v1(match_id,terminal_sequence,terminal_at,release_at,expires_at,policy_revision)
            VALUES(@match,@seq,@terminal,@release,@expires,@policy)
            """, ("match", matchId), ("seq", sequence), ("terminal", terminalAt), ("release", releaseAt),
            ("expires", expiresAt), ("policy", policy.Revision)))
            RequireOne(insert);
        for (short seat = 0; seat < 4; seat++)
        {
            using var addSeat = Cmd(c, tx, """
                INSERT INTO table_reaction_seats_v1(match_id,seat,account_id,may_send)
                VALUES(@match,@seat,@account,@send)
                """, ("match", matchId), ("seat", seat), ("account", seats[seat]!.Value),
                ("send", (senderMask & (1 << seat)) != 0));
            RequireOne(addSeat);
        }
        tx.Commit();
        return TableReactionResult.Accepted;
    }

    // The only content accepted is an exact catalog ID; no payload strings,
    // glyphs, sender identity/seat, recipients, ordering or timing parameters.
    // One selection per match+seat, immutable after acceptance.
    internal TableReactionResult Choose(Guid matchId, Guid authenticatedAccount, string? presetId)
    {
        if (TableReactionCatalog.Find(presetId) == null) return TableReactionResult.Invalid;
        using var c = Open(); using var tx = c.BeginTransaction();
        var w = Context(c, tx, matchId, authenticatedAccount);
        if (w == null || !w.MaySend) return TableReactionResult.Unavailable;
        if (w.Phase == TableReactionPhase.Closed) return TableReactionResult.Closed;
        var prior = OwnChoice(c, tx, w);
        if (prior != null) return prior == presetId ? TableReactionResult.Replay : TableReactionResult.Conflict;
        if (w.Phase != TableReactionPhase.Choosing) return TableReactionResult.Closed;
        using var insert = Cmd(c, tx, """
            INSERT INTO table_reaction_choices_v1(match_id,sender_seat,preset_id) VALUES(@match,@seat,@preset)
            """, ("match", matchId), ("seat", (short)w.Seat), ("preset", presetId!));
        RequireOne(insert); tx.Commit();
        return TableReactionResult.Accepted;
    }

    // Each player may privately mute an original seat. Neither that player
    // nor other seats are notified. No mute event is added to game history.
    internal TableReactionResult SetMute(Guid matchId, Guid authenticatedAccount, int mutedSeat, bool muted)
    {
        if (mutedSeat is < 0 or > 3) return TableReactionResult.Invalid;
        using var c = Open(); using var tx = c.BeginTransaction();
        var w = Context(c, tx, matchId, authenticatedAccount);
        if (w == null) return TableReactionResult.Unavailable;
        if (w.Phase == TableReactionPhase.Closed) return TableReactionResult.Closed;
        if (w.Seat == mutedSeat) return TableReactionResult.Invalid;
        using var change = Cmd(c, tx, muted ? """
            INSERT INTO table_reaction_mutes_v1(match_id,viewer_seat,muted_seat)
            VALUES(@match,@seat,@target) ON CONFLICT DO NOTHING
            """ : """
            DELETE FROM table_reaction_mutes_v1 WHERE match_id=@match AND viewer_seat=@seat AND muted_seat=@target
            """, ("match", matchId), ("seat", (short)w.Seat), ("target", (short)mutedSeat));
        var changed = change.ExecuteNonQuery(); tx.Commit();
        return changed == 1 ? TableReactionResult.Accepted : TableReactionResult.Replay;
    }

    // Before the common deadline, projection includes only your own choice and
    // mute settings: never other choices, counts, click times or order. A
    // released batch has at most four entries in canonical seat order.
    internal TableReactionView? Read(Guid matchId, Guid authenticatedAccount)
    {
        if (!policy.Valid || matchId == Guid.Empty || authenticatedAccount == Guid.Empty) return null;
        using var c = Open();
        // Do not contend on shared match/window locks while choices are hidden.
        // One MVCC statement observes only the caller's own authorized state.
        // Once released, the existing locked path records authorized exposure.
        if (ReadChoosing(c, matchId, authenticatedAccount) is { } choosing) return choosing;
        using var tx = c.BeginTransaction();
        var w = Context(c, tx, matchId, authenticatedAccount);
        if (w == null) return null;
        if (w.Phase == TableReactionPhase.Closed)
            return new(TableReactionCatalog.View.Revision, w.Phase, w.Seat, false, 0, null, [], [], []);
        var own = OwnChoice(c, tx, w);
        if (own != null && TableReactionCatalog.Find(own) == null) return null;
        var muted = Seats(c, tx, "SELECT muted_seat FROM table_reaction_mutes_v1 WHERE match_id=@match AND viewer_seat=@seat ORDER BY muted_seat", w);
        var items = new List<TableReactionItem>();
        var reported = Array.Empty<int>();
        if (w.Phase == TableReactionPhase.Released)
        {
            using (var query = Cmd(c, tx, """
                SELECT ch.sender_seat,ch.preset_id FROM table_reaction_choices_v1 ch
                JOIN table_reaction_seats_v1 s ON s.match_id=ch.match_id AND s.seat=ch.sender_seat AND s.may_send
                WHERE ch.match_id=@match AND NOT EXISTS(SELECT 1 FROM table_reaction_mutes_v1 m
                WHERE m.match_id=ch.match_id AND m.viewer_seat=@seat AND m.muted_seat=ch.sender_seat)
                ORDER BY ch.sender_seat
                """, ("match", matchId), ("seat", (short)w.Seat)))
            using (var reader = query.ExecuteReader())
                while (reader.Read())
                {
                    var id = reader.GetString(1);
                    if (TableReactionCatalog.Find(id) == null) return null;
                    items.Add(new(reader.GetInt16(0), id));
                }
            foreach (var item in items.Where(x => x.Seat != w.Seat))
            {
                using var exposure = Cmd(c, tx, """
                    INSERT INTO table_reaction_exposures_v1(match_id,viewer_seat,sender_seat)
                    VALUES(@match,@seat,@sender) ON CONFLICT DO NOTHING
                    """, ("match", matchId), ("seat", (short)w.Seat), ("sender", (short)item.Seat));
                exposure.ExecuteNonQuery();
            }
            reported = Seats(c, tx, "SELECT sender_seat FROM table_reaction_reports_v1 WHERE match_id=@match AND viewer_seat=@seat ORDER BY sender_seat", w);
        }
        tx.Commit();
        var deadline = w.Phase == TableReactionPhase.Choosing ? w.ReleaseAt : w.ExpiresAt;
        var remaining = (int)Math.Ceiling((deadline - w.Now).TotalMilliseconds);
        return new(TableReactionCatalog.View.Revision, w.Phase, w.Seat,
            w.MaySend && own == null && w.Phase == TableReactionPhase.Choosing,
            remaining, own, muted, items.AsReadOnly(), reported);
    }

    private TableReactionView? ReadChoosing(NpgsqlConnection c, Guid matchId, Guid account)
    {
        using var query = new NpgsqlCommand("""
            SELECT s.seat,s.may_send,w.release_at,statement_timestamp(),
              (SELECT ch.preset_id FROM table_reaction_choices_v1 ch
               WHERE ch.match_id=w.match_id AND ch.sender_seat=s.seat),
              ARRAY(SELECT m.muted_seat FROM table_reaction_mutes_v1 m
               WHERE m.match_id=w.match_id AND m.viewer_seat=s.seat ORDER BY m.muted_seat)
            FROM table_reaction_windows_v1 w
            JOIN recorded_matches r ON r.id=w.match_id AND r.audit_sequence=w.terminal_sequence AND r.game_mode='free'
            JOIN table_reaction_seats_v1 s ON s.match_id=w.match_id AND s.account_id=@account
            JOIN match_participants p ON p.match_id=s.match_id AND p.seat=s.seat AND p.account_id=s.account_id
            JOIN accounts a ON a.id=s.account_id AND a.status='active'
            WHERE w.match_id=@match AND w.policy_revision=@policy
              AND w.release_at=w.terminal_at+(@choose * interval '1 second')
              AND w.expires_at=w.release_at+(@read * interval '1 second')
              AND statement_timestamp()>=w.terminal_at AND statement_timestamp()<w.release_at
            """, c);
        query.Parameters.AddWithValue("account",account);
        query.Parameters.AddWithValue("match",matchId);
        query.Parameters.AddWithValue("policy",policy.Revision);
        query.Parameters.AddWithValue("choose",policy.ChooseSeconds);
        query.Parameters.AddWithValue("read",policy.ReadSeconds);
        using var row=query.ExecuteReader();
        if(!row.Read())return null;
        int seat=row.GetInt16(0);bool maySend=row.GetBoolean(1);
        var release=row.GetFieldValue<DateTimeOffset>(2);var now=row.GetFieldValue<DateTimeOffset>(3);
        string? own=row.IsDBNull(4)?null:row.GetString(4);
        if(own!=null&&TableReactionCatalog.Find(own)==null)return null;
        var muted=row.GetFieldValue<short[]>(5).Select(x=>(int)x).ToArray();
        if(row.Read())return null;
        return new(TableReactionCatalog.View.Revision, TableReactionPhase.Choosing, seat,
            maySend&&own==null, (int)Math.Ceiling((release-now).TotalMilliseconds),own,muted,[],[]);
    }

    // One immutable report per previously exposed other-seat receipt, no
    // free-text evidence or automatic punishment. Moderation owns adjudication.
    internal TableReactionResult Report(Guid matchId, Guid authenticatedAccount, int senderSeat, string reason)
    {
        if (senderSeat is < 0 or > 3 || reason is not ("harassment" or "suspected-signaling" or "other-policy"))
            return TableReactionResult.Invalid;
        using var c = Open(); using var tx = c.BeginTransaction();
        var w = Context(c, tx, matchId, authenticatedAccount);
        if (w == null) return TableReactionResult.Unavailable;
        if (w.Phase != TableReactionPhase.Released) return TableReactionResult.Closed;
        if (senderSeat == w.Seat) return TableReactionResult.Invalid;
        using (var guard = Cmd(c, tx, """
            SELECT EXISTS(SELECT 1 FROM table_reaction_exposures_v1
            WHERE match_id=@match AND viewer_seat=@seat AND sender_seat=@sender)
            """, ("match", matchId), ("seat", (short)w.Seat), ("sender", (short)senderSeat)))
            if (guard.ExecuteScalar() is not true) return TableReactionResult.Unavailable;
        using (var prior = Cmd(c, tx, """
            SELECT reason FROM table_reaction_reports_v1
            WHERE match_id=@match AND viewer_seat=@seat AND sender_seat=@sender
            """, ("match", matchId), ("seat", (short)w.Seat), ("sender", (short)senderSeat)))
            if (prior.ExecuteScalar() is string previous)
                return previous == reason ? TableReactionResult.Replay : TableReactionResult.Conflict;
        using var insert = Cmd(c, tx, """
            INSERT INTO table_reaction_reports_v1(match_id,viewer_seat,sender_seat,reason,reported_at)
            VALUES(@match,@seat,@sender,@reason,@now)
            """, ("match", matchId), ("seat", (short)w.Seat), ("sender", (short)senderSeat), ("reason", reason), ("now", w.Now));
        RequireOne(insert); tx.Commit();
        return TableReactionResult.Accepted;
    }

    // Match->window->account lock order; check exact durable authorization
    // again after acquiring locks and derive the current time on the server.
    private Window? Context(NpgsqlConnection c, NpgsqlTransaction tx, Guid matchId, Guid account)
    {
        if (!policy.Valid || matchId == Guid.Empty || account == Guid.Empty) return null;
        using (var guard = Cmd(c, tx, "SELECT id FROM recorded_matches WHERE id=@match AND game_mode='free' FOR UPDATE", ("match", matchId)))
            if (guard.ExecuteScalar() == null) return null;
        int seat; bool maySend; DateTimeOffset release, expires;
        using (var q = Cmd(c, tx, """
            SELECT s.seat,s.may_send,w.release_at,w.expires_at FROM table_reaction_windows_v1 w
            JOIN recorded_matches r ON r.id=w.match_id AND r.audit_sequence=w.terminal_sequence
            JOIN table_reaction_seats_v1 s ON s.match_id=w.match_id
            JOIN match_participants p ON p.match_id=s.match_id AND p.seat=s.seat AND p.account_id=s.account_id
            WHERE w.match_id=@match AND s.account_id=@account AND w.policy_revision=@policy
                AND w.release_at=w.terminal_at+(@choose * interval '1 second')
                AND w.expires_at=w.release_at+(@read * interval '1 second')
            FOR UPDATE OF w
            """, ("match", matchId), ("account", account), ("policy", policy.Revision),
            ("choose", policy.ChooseSeconds), ("read", policy.ReadSeconds)))
        using (var row = q.ExecuteReader())
        {
            if (!row.Read()) return null;
            seat = row.GetInt16(0); maySend = row.GetBoolean(1);
            release = row.GetFieldValue<DateTimeOffset>(2); expires = row.GetFieldValue<DateTimeOffset>(3);
            if (row.Read()) return null;
        }
        using (var active = Cmd(c, tx,
            "SELECT id FROM accounts WHERE id=@account AND status='active' FOR UPDATE", ("account", account)))
            if (active.ExecuteScalar() == null) return null;
        using var clock = Cmd(c, tx, "SELECT clock_timestamp()");
        var now = clock.ExecuteScalar();
        return now is DateTime dt && dt.Kind == DateTimeKind.Utc
            ? new(matchId, seat, maySend, release, expires, new DateTimeOffset(dt)) : null;
    }
    private static string? OwnChoice(NpgsqlConnection c, NpgsqlTransaction tx, Window w)
    {
        using var q = Cmd(c, tx, "SELECT preset_id FROM table_reaction_choices_v1 WHERE match_id=@match AND sender_seat=@seat",
            ("match", w.MatchId), ("seat", (short)w.Seat));
        return q.ExecuteScalar() as string;
    }
    private static int[] Seats(NpgsqlConnection c, NpgsqlTransaction tx, string sql, Window w)
    {
        using var q = Cmd(c, tx, sql, ("match", w.MatchId), ("seat", (short)w.Seat));
        using var r = q.ExecuteReader(); var result = new List<int>();
        while (r.Read()) result.Add(r.GetInt16(0));
        return result.ToArray();
    }
    private NpgsqlConnection Open() { var c = new NpgsqlConnection(connectionString); c.Open(); return c; }
    private static void RequireOne(NpgsqlCommand cmd)
    { if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Unexpected table reaction write count"); }
    private static NpgsqlCommand Cmd(NpgsqlConnection c, NpgsqlTransaction tx, string sql, params (string Name, object Value)[] args)
    {
        var cmd = new NpgsqlCommand(sql, c, tx);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg.Name, arg.Value);
        return cmd;
    }
}
