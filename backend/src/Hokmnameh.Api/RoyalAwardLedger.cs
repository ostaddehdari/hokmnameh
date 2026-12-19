using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Hokmnameh.Api;

internal enum RoyalAwardCorrectionReason { VoidedResult = 1, MisattributedAward, ParticipationOverturned }
internal enum RoyalAwardLedgerWrite { Applied, Replay, Conflict }
internal sealed record RoyalAwardCorrection(Guid MatchId, Guid AccountId, Guid ResultId,
    Guid DecisionId, Guid ReviewerId, RoyalAwardCorrectionReason Reason, DateTimeOffset CorrectedAt);
internal readonly record struct RoyalReviewedAward(RoyalReviewGateStatus Review, RoyalStoredAward? AwardOutcome = null);
internal readonly record struct RoyalStoredAward(RoyalAwardStatus Status, RoyalPieceAward? Award = null,
    bool Compensated = false)
{
    // Proposed is the pure planner decision; this outcome is returned only after
    // its four writes have committed. Never treat it as authorization to grant again.
    internal bool NewlyCommitted => Status == RoyalAwardStatus.Proposed && Award is not null;
}

// Internal transaction boundary. Only a future authorized adjudication adapter may
// call this with its committed final result, versioned participation decision,
// committed match-start Focus and immutable published revision. This store is not
// registered with DI, does not accept client commands, and does not activate ranked.
internal sealed class RoyalAwardLedger(string connectionString)
{
    private sealed record Stored(RoyalPieceAward Award, Guid? CompensationId);
    private readonly record struct Progress(int Count, long Version);

    internal RoyalReviewedAward ApplyReviewed(Guid accountId, RoyalAdjudicatedMatch match, RoyalFocusAtStart? lockedFocus,
        RoyalPublishedCollection? publishedRevision, string participationPolicyRevision, RoyalAwardReviewReceipt? receipt)
    {
        ArgumentNullException.ThrowIfNull(match);
        var review = RoyalAwardReviewGate.Evaluate(accountId, match, participationPolicyRevision, receipt);
        return review == RoyalReviewGateStatus.Clear
            ? new(review, Apply(accountId, match, lockedFocus, publishedRevision, participationPolicyRevision))
            : new(review);
    }

    // The future ranked settlement coordinator must use this path, never the rehearsal overload
    // receiving caller-supplied focus and collection. A committed snapshot/revision is read under
    // the same transaction as result, ownership, progress and outbox.
    internal RoyalReviewedAward ApplyCommittedReviewed(Guid accountId,RoyalAdjudicatedMatch match,
        string participationPolicyRevision,RoyalAwardReviewReceipt? receipt)
    {
        ArgumentNullException.ThrowIfNull(match);
        var review=RoyalAwardReviewGate.Evaluate(accountId,match,participationPolicyRevision,receipt);
        return review==RoyalReviewGateStatus.Clear
            ?new(review,Apply(accountId,match,null,null,participationPolicyRevision,true)):new(review);
    }

    private RoyalStoredAward Apply(Guid accountId, RoyalAdjudicatedMatch match, RoyalFocusAtStart? lockedFocus,
        RoyalPublishedCollection? publishedRevision, string participationPolicyRevision,bool committedOnly=false)
    {
        ArgumentNullException.ThrowIfNull(match);
        if(accountId==Guid.Empty||match.MatchId==Guid.Empty||!ValidId(participationPolicyRevision)||match.Seats is null)
            return new(RoyalAwardStatus.Conflict);
        using var c=Open();using var tx=c.BeginTransaction();
        try
        {
            var plan=ApplyInTransaction(c,tx,accountId,match,lockedFocus,publishedRevision,participationPolicyRevision,committedOnly);
            if(plan.Status is RoyalAwardStatus.Proposed or RoyalAwardStatus.Replay)tx.Commit();
            return plan;
        }
        catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.UniqueViolation)
        {return new(RoyalAwardStatus.Conflict);}
    }

    // Internal coordinator must use committed Focus, not rehearsal arguments.
    internal static RoyalReviewedAward ApplyCommittedReviewedInTransaction(NpgsqlConnection c,NpgsqlTransaction tx,
        Guid accountId,RoyalAdjudicatedMatch match,string participationPolicyRevision,RoyalAwardReviewReceipt? receipt)
    {
        var review=RoyalAwardReviewGate.Evaluate(accountId,match,participationPolicyRevision,receipt);
        return review==RoyalReviewGateStatus.Clear
            ?new(review,ApplyInTransaction(c,tx,accountId,match,null,null,participationPolicyRevision,true,true)):new(review);
    }

    private static RoyalStoredAward ApplyInTransaction(NpgsqlConnection c,NpgsqlTransaction tx,
        Guid accountId,RoyalAdjudicatedMatch match,RoyalFocusAtStart? lockedFocus,
        RoyalPublishedCollection? publishedRevision,string participationPolicyRevision,bool committedOnly,bool coordinated=false)
    {
        ArgumentNullException.ThrowIfNull(match);
        if (accountId == Guid.Empty || match.MatchId == Guid.Empty ||
            !ValidId(participationPolicyRevision) || match.Seats is null)
            return new(RoyalAwardStatus.Conflict);

        // Defensive snapshot; caller cannot mutate the evidence during the write.
        match = match with { Seats = match.Seats.ToArray() };
        if (!Lock(c, tx, match.MatchId, accountId)) return new(RoyalAwardStatus.Conflict);
        if(!coordinated)
        {
            using var settled=Command(c,tx,"SELECT EXISTS(SELECT 1 FROM ranked_settlement_batches_v1 WHERE match_id=@match)",("match",match.MatchId));
            if(settled.ExecuteScalar() is true)return new(RoyalAwardStatus.Conflict);
        }
        if(committedOnly)
        {
            using(var active=Command(c,tx,"SELECT EXISTS(SELECT 1 FROM accounts WHERE id=@account AND status='active')",("account",accountId)))
                if(active.ExecuteScalar() is not true)return new(RoyalAwardStatus.Conflict);
            // Exact four-row snapshot (including null Focus) is required. A
            // later Pause cannot rewrite the collection already frozen at start.
            using(var snapshot=Command(c,tx,"""
                SELECT account_id,collection_id,revision,focus_version,locked_at
                FROM royal_match_focus_v1 WHERE match_id=@match
                """,("match",match.MatchId)))
            {
                using var row=snapshot.ExecuteReader();var accounts=new HashSet<Guid>();
                while(row.Read())
                {
                    var a=row.GetGuid(0);
                    if(!accounts.Add(a)||!match.Seats.Any(s=>s is not null&&s.AccountId==a)||row.GetFieldValue<DateTimeOffset>(4)!=match.StartedAt)
                        return new(RoyalAwardStatus.Conflict);
                    if(a==accountId&&!row.IsDBNull(1))lockedFocus=new(match.MatchId,a,row.GetString(1),row.GetString(2),
                        row.GetInt64(3),match.StartedAt);
                }
                if(accounts.Count!=4||!accounts.Contains(accountId))return new(RoyalAwardStatus.Conflict);
            }
            if(lockedFocus!=null)
                publishedRevision=PostgresRoyalRegistry.Read(c,tx,new(lockedFocus.CollectionId,lockedFocus.CollectionRevision))?.Definition;
        }
        using (var victory = Command(c, tx, """
            SELECT EXISTS (SELECT 1 FROM royal_victory_records_v1
                WHERE match_id=@match AND (account_id=@account OR result_id<>@result))
            """, ("match", match.MatchId), ("account", accountId), ("result", match.ResultId)))
            if (victory.ExecuteScalar() is true) return new(RoyalAwardStatus.Conflict);
        var prior = ReadPrior(c, tx, match.MatchId, accountId);
        var collection = publishedRevision?.Collection;
        if (collection != null && (!ValidId(collection.CollectionId) || !ValidId(collection.Revision)))
            return new(RoyalAwardStatus.Conflict);
        var owned = collection == null ? Array.Empty<string>() :
            ReadActivePieces(c, tx, accountId, collection.CollectionId, collection.Revision);
        if (collection != null && owned.Any(piece => !collection.ContainsPiece(piece)))
            return new(RoyalAwardStatus.Conflict);
        var plan = RoyalLegacyAwards.Plan(accountId, match, lockedFocus, collection, owned, prior?.Award);
        if (plan.Status is not (RoyalAwardStatus.Proposed or RoyalAwardStatus.Replay))
            return new(plan.Status);
        // Proposed/replayed plans require the immutable, durable ranked match
        // roster and terminal facts, not merely an in-memory MatchEnded payload.
        if (!MatchesRecordedRoster(c, tx, match) || plan.Award is not { } award ||
            !ValidId(award.PieceId))
            return new(RoyalAwardStatus.Conflict);

        var fingerprint = EvidenceFingerprint(match, participationPolicyRevision);
        if (!BindResult(c, tx, match, fingerprint, plan.Status == RoyalAwardStatus.Proposed))
            return new(RoyalAwardStatus.Conflict);

        var progress = ReadProgress(c, tx, accountId, award.CollectionId, award.CollectionRevision);
        if (progress.Count != owned.Length || (prior is not null && progress.Version == 0))
            return new(RoyalAwardStatus.Conflict);
        if (plan.Status == RoyalAwardStatus.Replay)
        {
            if (prior is null || !HasOutbox(c, tx, award, "piece-awarded") ||
                (prior.CompensationId.HasValue && !HasOutbox(c, tx, award, "piece-compensated")))
                return new(RoyalAwardStatus.Conflict);
            // Historical retry never grants a new piece, even after compensation
            // or re-earning the same piece in a later eligible match.
            return new(RoyalAwardStatus.Replay, award, prior.CompensationId.HasValue);
        }

        if (progress.Version == long.MaxValue) return new(RoyalAwardStatus.Conflict);
        using (var insert = Command(c, tx, """
            INSERT INTO royal_piece_awards_v1(match_id,account_id,result_id,collection_id,collection_revision,piece_id,focus_version)
            VALUES (@match,@account,@result,@collection,@revision,@piece,@focus)
            """, ("match", award.MatchId), ("account", award.AccountId), ("result", award.ResultId),
            ("collection", award.CollectionId), ("revision", award.CollectionRevision),
            ("piece", award.PieceId), ("focus", award.FocusVersion)))
            RequireOne(insert);
        using (var piece = Command(c, tx, """
            INSERT INTO royal_player_pieces_v1(match_id,account_id,collection_id,collection_revision,piece_id)
            VALUES (@match,@account,@collection,@revision,@piece)
            """, ("match", award.MatchId), ("account", award.AccountId), ("collection", award.CollectionId),
            ("revision", award.CollectionRevision), ("piece", award.PieceId)))
            RequireOne(piece);
        WriteProgress(c, tx, award, progress, checked(progress.Count + 1));
        AppendOutbox(c, tx, award, null);
        return new(RoyalAwardStatus.Proposed, award);

    }

    // This is an explicit reviewed correction to an exact historical award;
    // a later ordinary match loss cannot request compensation. The caller is
    // responsible for authenticating the reviewer and authorizing the decision.
    internal RoyalAwardLedgerWrite Compensate(RoyalAwardCorrection correction)
    {
        ArgumentNullException.ThrowIfNull(correction);
        var reason = CorrectionReason(correction.Reason);
        if (correction.MatchId == Guid.Empty || correction.AccountId == Guid.Empty ||
            correction.ResultId == Guid.Empty || correction.DecisionId == Guid.Empty ||
            correction.DecisionId == correction.ResultId || correction.ReviewerId == Guid.Empty ||
            correction.ReviewerId == correction.AccountId || reason == null ||
            correction.CorrectedAt == default || correction.CorrectedAt.Offset != TimeSpan.Zero)
            return RoyalAwardLedgerWrite.Conflict;
        using var c = Open();
        using var tx = c.BeginTransaction();
        try
        {
            if (!Lock(c, tx, correction.MatchId, correction.AccountId))
                return RoyalAwardLedgerWrite.Conflict;
            var prior = ReadPrior(c, tx, correction.MatchId, correction.AccountId);
            if (prior is null || prior.Award.ResultId != correction.ResultId ||
                !HasOutbox(c, tx, prior.Award, "piece-awarded"))
                return RoyalAwardLedgerWrite.Conflict;

            using (var chronology = Command(c, tx, """
                SELECT EXISTS (SELECT 1 FROM royal_award_results_v1
                    WHERE match_id=@match AND result_id=@result AND adjudicated_at <= @corrected)
                """, ("match", correction.MatchId), ("result", correction.ResultId),
                ("corrected", correction.CorrectedAt)))
                if (chronology.ExecuteScalar() is not true) return RoyalAwardLedgerWrite.Conflict;

            var award = prior.Award;
            var owned = ReadActivePieces(c, tx, award.AccountId, award.CollectionId, award.CollectionRevision);
            var progress = ReadProgress(c, tx, award.AccountId, award.CollectionId, award.CollectionRevision);
            if (progress.Count != owned.Length || progress.Version == 0) return RoyalAwardLedgerWrite.Conflict;
            // Exact decision retries remain no-ops, even after later awards.
            if (prior.CompensationId is Guid existing)
            {
                if (existing != correction.DecisionId || !HasOutbox(c, tx, award, "piece-compensated"))
                    return RoyalAwardLedgerWrite.Conflict;
                using var replay = Command(c, tx, """
                    SELECT EXISTS (SELECT 1 FROM royal_award_compensations_v1
                        WHERE match_id=@match AND account_id=@account AND decision_id=@decision
                        AND reviewer_id=@reviewer AND reason=@reason AND corrected_at=@corrected)
                    """, ("match", correction.MatchId), ("account", correction.AccountId),
                    ("decision", correction.DecisionId), ("reviewer", correction.ReviewerId),
                    ("reason", reason), ("corrected", correction.CorrectedAt));
                if (replay.ExecuteScalar() is not true) return RoyalAwardLedgerWrite.Conflict;
                tx.Commit();
                return RoyalAwardLedgerWrite.Replay;
            }

            if (progress.Version == long.MaxValue || !owned.Contains(award.PieceId, StringComparer.Ordinal))
                return RoyalAwardLedgerWrite.Conflict;
            using (var append = Command(c, tx, """
                INSERT INTO royal_award_compensations_v1(match_id,account_id,decision_id,reviewer_id,reason,corrected_at)
                VALUES (@match,@account,@decision,@reviewer,@reason,@corrected)
                """, ("match", correction.MatchId), ("account", correction.AccountId),
                ("decision", correction.DecisionId), ("reviewer", correction.ReviewerId),
                ("reason", reason), ("corrected", correction.CorrectedAt)))
                RequireOne(append);
            using (var deactivate = Command(c, tx, """
                UPDATE royal_player_pieces_v1 SET compensation_id=@decision
                WHERE match_id=@match AND account_id=@account AND compensation_id IS NULL
                """, ("match", correction.MatchId), ("account", correction.AccountId),
                ("decision", correction.DecisionId)))
                RequireOne(deactivate);
            WriteProgress(c, tx, award, progress, checked(progress.Count - 1));
            AppendOutbox(c, tx, award, correction.DecisionId);
            tx.Commit();
            return RoyalAwardLedgerWrite.Applied;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            tx.Rollback();
            return RoyalAwardLedgerWrite.Conflict;
        }
    }

    // Own-account appeal receipt only. No auto-reversal, sanction, deadline,
    // public endpoint or reviewer decision is implemented by this method.
    internal RoyalAwardLedgerWrite RequestAppeal(Guid authorizedAccount, Guid matchId,
        Guid compensationId, string reason)
    {
        if (authorizedAccount == Guid.Empty || matchId == Guid.Empty || compensationId == Guid.Empty ||
            reason is not ("result" or "participation" or "ownership" or "other"))
            return RoyalAwardLedgerWrite.Conflict;
        using var c = Open();
        using var tx = c.BeginTransaction();
        if (!Lock(c, tx, matchId, authorizedAccount)) return RoyalAwardLedgerWrite.Conflict;
        var prior = ReadPrior(c, tx, matchId, authorizedAccount);
        if (prior?.CompensationId != compensationId) return RoyalAwardLedgerWrite.Conflict;
        using (var read = Command(c, tx, """
            SELECT reason FROM royal_award_appeals_v1
            WHERE match_id=@match AND account_id=@account AND compensation_id=@decision
            """, ("match", matchId), ("account", authorizedAccount), ("decision", compensationId)))
        {
            if (read.ExecuteScalar() is string original)
            {
                if (original != reason) return RoyalAwardLedgerWrite.Conflict;
                tx.Commit();
                return RoyalAwardLedgerWrite.Replay;
            }
        }
        using var insert = Command(c, tx, """
            INSERT INTO royal_award_appeals_v1(match_id,account_id,compensation_id,reason)
            VALUES (@match,@account,@decision,@reason)
            """, ("match", matchId), ("account", authorizedAccount), ("decision", compensationId), ("reason", reason));
        RequireOne(insert);
        tx.Commit();
        return RoyalAwardLedgerWrite.Applied;
    }

    // Use this under the same account lock and transaction as a future
    // completion/claim verification. Do not construct entitlements from the
    // award/outbox notification alone; a compensation may have intervened.
    internal static string[] ReadActivePieces(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId,
        string collectionId, string revision)
    {
        using var query = Command(c, tx, """
            SELECT piece_id FROM royal_player_pieces_v1
            WHERE account_id=@account AND collection_id=@collection AND collection_revision=@revision
              AND compensation_id IS NULL ORDER BY piece_id
            """, ("account", accountId), ("collection", collectionId), ("revision", revision));
        using var reader = query.ExecuteReader();
        var pieces = new List<string>();
        while (reader.Read()) pieces.Add(reader.GetString(0));
        return pieces.ToArray();
    }

    private NpgsqlConnection Open()
    {
        var c = new NpgsqlConnection(connectionString);
        try { c.Open(); return c; }
        catch { c.Dispose(); throw; }
    }

    private static bool Lock(NpgsqlConnection c, NpgsqlTransaction tx, Guid matchId, Guid accountId)
    {
        // Same ordering as PostgresMatchStore: match then account. Serializes
        // concurrent wins across matches for one account and corrections/replays.
        using var match = Command(c, tx, "SELECT id FROM recorded_matches WHERE id=@match FOR UPDATE", ("match", matchId));
        if (match.ExecuteScalar() is not Guid) return false;
        using var account = Command(c, tx, "SELECT id FROM accounts WHERE id=@account FOR UPDATE", ("account", accountId));
        return account.ExecuteScalar() is Guid;
    }

    private static Stored? ReadPrior(NpgsqlConnection c, NpgsqlTransaction tx, Guid matchId, Guid accountId)
    {
        using var query = Command(c, tx, """
            SELECT a.result_id,a.collection_id,a.collection_revision,a.piece_id,a.focus_version,
                   p.match_id,p.compensation_id,x.decision_id
            FROM royal_piece_awards_v1 a
            LEFT JOIN royal_player_pieces_v1 p USING(match_id,account_id)
            LEFT JOIN royal_award_compensations_v1 x USING(match_id,account_id)
            WHERE a.match_id=@match AND a.account_id=@account
            """, ("match", matchId), ("account", accountId));
        using var reader = query.ExecuteReader();
        if (!reader.Read()) return null;
        Guid? inactive = reader.IsDBNull(6) ? null : reader.GetGuid(6);
        Guid? correction = reader.IsDBNull(7) ? null : reader.GetGuid(7);
        if (reader.IsDBNull(5) || inactive != correction)
            throw new InvalidOperationException("Royal award and ownership history disagree.");
        var award = new RoyalPieceAward(matchId, reader.GetGuid(0), accountId, reader.GetString(1),
            reader.GetString(2), reader.GetString(3), reader.GetInt64(4));
        return new(award, inactive);
    }

    internal static bool MatchesRecordedRoster(NpgsqlConnection c, NpgsqlTransaction tx, RoyalAdjudicatedMatch result)
    {
        if(!RankedTerminalProducer.MatchesResult(c,tx,result))return false;
        using (var match = Command(c, tx, """
            SELECT EXISTS (SELECT 1 FROM recorded_matches
                WHERE id=@match AND game_mode='ranked' AND started_at=@started
                AND ended_at > started_at AND ended_at<=@adjudicated AND @adjudicated<=now()
                AND audit_checksum IS NOT NULL AND length(audit_checksum)>0 AND winning_team=@winner)
            """, ("match", result.MatchId), ("started", result.StartedAt), ("adjudicated", result.AdjudicatedAt),
            ("winner", (short)result.WinningTeam)))
            if (match.ExecuteScalar() is not true) return false;
        using var roster = Command(c, tx, """
            SELECT account_id,seat FROM match_participants WHERE match_id=@match ORDER BY seat
            """, ("match", result.MatchId));
        using var reader = roster.ExecuteReader();
        var seats = result.Seats.ToDictionary(s => s.AccountId);
        int count = 0;
        while (reader.Read())
        {
            if (reader.IsDBNull(0) || reader.GetInt16(1) != count ||
                !seats.Remove(reader.GetGuid(0), out var expected) || expected.Team != count % 2) return false;
            count++;
        }
        return count == 4 && seats.Count == 0;
    }

    private static byte[] EvidenceFingerprint(RoyalAdjudicatedMatch match, string policy)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        writer.Write("royal-ranked-award-v1");
        writer.Write(match.MatchId.ToByteArray());
        writer.Write(match.ResultId.ToByteArray());
        writer.Write(match.StartedAt.UtcDateTime.Ticks);
        writer.Write(match.AdjudicatedAt.UtcDateTime.Ticks);
        writer.Write(match.WinningTeam);
        writer.Write(policy);
        foreach (var seat in match.Seats.OrderBy(s => s.AccountId))
        {
            writer.Write(seat.AccountId.ToByteArray());
            writer.Write(seat.Team);
            writer.Write(seat.OriginalHuman);
            writer.Write(seat.ParticipationApproved);
            writer.Write(seat.DeliberateLeave);
        }
        writer.Flush();
        return SHA256.HashData(bytes.ToArray());
    }

    private static bool BindResult(NpgsqlConnection c, NpgsqlTransaction tx, RoyalAdjudicatedMatch match,
        byte[] fingerprint, bool allowInsert)
    {
        using (var existing = Command(c, tx, """
            SELECT result_id,evidence_fingerprint FROM royal_award_results_v1 WHERE match_id=@match
            """, ("match", match.MatchId)))
        using (var reader = existing.ExecuteReader())
        {
            if (reader.Read()) return reader.GetGuid(0) == match.ResultId &&
                CryptographicOperations.FixedTimeEquals(reader.GetFieldValue<byte[]>(1), fingerprint);
        }
        if (!allowInsert) return false;
        using var insert = Command(c, tx, """
            INSERT INTO royal_award_results_v1(match_id,result_id,adjudicated_at,evidence_fingerprint)
            VALUES (@match,@result,@adjudicated,@fingerprint)
            """, ("match", match.MatchId), ("result", match.ResultId),
            ("adjudicated", match.AdjudicatedAt), ("fingerprint", fingerprint));
        RequireOne(insert);
        return true;
    }

    private static Progress ReadProgress(NpgsqlConnection c, NpgsqlTransaction tx, Guid accountId,
        string collectionId, string revision)
    {
        using var query = Command(c, tx, """
            SELECT active_pieces,version FROM royal_collection_progress_v1
            WHERE account_id=@account AND collection_id=@collection AND collection_revision=@revision
            """, ("account", accountId), ("collection", collectionId), ("revision", revision));
        using var reader = query.ExecuteReader();
        return reader.Read() ? new(reader.GetInt32(0), reader.GetInt64(1)) : new(0, 0);
    }

    private static void WriteProgress(NpgsqlConnection c, NpgsqlTransaction tx, RoyalPieceAward award,
        Progress prior, int newCount)
    {
        if (prior.Version == 0)
        {
            using var insert = Command(c, tx, """
                INSERT INTO royal_collection_progress_v1(account_id,collection_id,collection_revision,active_pieces,version)
                VALUES (@account,@collection,@revision,@count,1)
                """, ("account", award.AccountId), ("collection", award.CollectionId),
                ("revision", award.CollectionRevision), ("count", newCount));
            RequireOne(insert);
        }
        else
        {
            using var update = Command(c, tx, """
                UPDATE royal_collection_progress_v1 SET active_pieces=@count,version=version+1
                WHERE account_id=@account AND collection_id=@collection AND collection_revision=@revision
                  AND active_pieces=@prior_count AND version=@prior_version
                """, ("account", award.AccountId), ("collection", award.CollectionId),
                ("revision", award.CollectionRevision), ("count", newCount),
                ("prior_count", prior.Count), ("prior_version", prior.Version));
            RequireOne(update);
        }
    }

    private static bool HasOutbox(NpgsqlConnection c, NpgsqlTransaction tx, RoyalPieceAward award, string kind)
    {
        using var query = Command(c, tx, """
            SELECT EXISTS (SELECT 1 FROM royal_award_outbox_v1
                WHERE match_id=@match AND account_id=@account AND kind=@kind)
            """, ("match", award.MatchId), ("account", award.AccountId), ("kind", kind));
        return query.ExecuteScalar() is true;
    }

    private static void AppendOutbox(NpgsqlConnection c, NpgsqlTransaction tx, RoyalPieceAward award, Guid? correction)
    {
        using var append = correction.HasValue
            ? Command(c, tx, """
                INSERT INTO royal_award_outbox_v1(match_id,account_id,kind,compensation_id)
                VALUES (@match,@account,'piece-compensated',@decision)
                """, ("match", award.MatchId), ("account", award.AccountId), ("decision", correction.Value))
            : Command(c, tx, """
                INSERT INTO royal_award_outbox_v1(match_id,account_id,kind)
                VALUES (@match,@account,'piece-awarded')
                """, ("match", award.MatchId), ("account", award.AccountId));
        RequireOne(append);
    }

    private static bool ValidId(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 128;
    private static string? CorrectionReason(RoyalAwardCorrectionReason reason) => reason switch
    {
        RoyalAwardCorrectionReason.VoidedResult => "voided-result",
        RoyalAwardCorrectionReason.MisattributedAward => "misattributed-award",
        RoyalAwardCorrectionReason.ParticipationOverturned => "participation-overturned",
        _ => null
    };

    private static void RequireOne(NpgsqlCommand cmd)
    {
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Royal transaction precondition changed.");
    }

    private static NpgsqlCommand Command(NpgsqlConnection c, NpgsqlTransaction tx, string sql,
        params (string Name, object Value)[] parameters)
    {
        var cmd = new NpgsqlCommand(sql, c, tx);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
}
