namespace Hokmnameh.Api;

internal enum RankedBehaviorFact
{
    ExplicitLeave = 1, HumanCompletion, Interrupted, VerifiedReport
}

internal enum RankedBehaviorCorrectionReason
{
    InvalidEvidence = 1, Misattributed, ReviewOverturned
}

internal enum RankedBehaviorWriteDecision
{
    AppendOrigin, AppendCorrection, AlreadyRecorded, Conflict
}

// A match outcome is keyed by the match and account, regardless of ResultId.
// Verified reports use the canonical adjudicated case ID, globally (AccountId is
// empty in this key), not each report submission or a new request ID.
internal readonly record struct RankedBehaviorLedgerKey(bool IsReport, Guid SourceId, Guid AccountId);
internal sealed record RankedBehaviorOrigin(RankedBehaviorLedgerKey Key, Guid MatchId, Guid AccountId,
    int Seat, RankedBehaviorFact Fact, Guid EvidenceId, long? TerminalSequence,
    long? ExplicitLeaveSequence, Guid? ReviewerId);

internal sealed record RankedBehaviorCorrection(RankedBehaviorOrigin Original, Guid ReviewerId,
    Guid DecisionId, RankedBehaviorCorrectionReason Reason);

// Internal reference contract only: trusted evidence from a separately verified
// ranked match or authorized human adjudication. Nothing here authorizes the
// reviewer, applies sanctions, changes cups/credits or stores any data.
internal sealed class RankedBehaviorLedgerReceipt
{
    public RankedBehaviorOrigin Original { get; }
    public RankedBehaviorCorrection? Correction { get; }

    private RankedBehaviorLedgerReceipt(RankedBehaviorOrigin original, RankedBehaviorCorrection? correction = null)
    {
        Original = original;
        Correction = correction;
    }

    // A trusted caller supplies the verified terminal sequence and the first
    // committed explicit-leave event for this seat, if any. Automatic turns,
    // timeout and transport failures are not proof of explicit leave. A human
    // completion fact requires separate affirmative evidence of completion.
    public static RankedBehaviorLedgerReceipt FromAdjudicatedMatch(string gameMode, Guid matchId,
        Guid accountId, int seat, Guid resultId, long terminalSequence, long? firstExplicitLeaveSequence,
        bool humanCompletionConfirmed)
    {
        RequireRanked(gameMode);
        var fact = firstExplicitLeaveSequence.HasValue ? RankedBehaviorFact.ExplicitLeave :
            humanCompletionConfirmed ? RankedBehaviorFact.HumanCompletion : RankedBehaviorFact.Interrupted;
        var row = new RankedBehaviorOrigin(new(false, matchId, accountId), matchId, accountId, seat,
            fact, resultId, terminalSequence, firstExplicitLeaveSequence, null);
        if (!ValidOrigin(row)) throw new ArgumentException("Invalid authoritative ranked match evidence.");
        return new(row);
    }

    // A canonical reviewed case, not a client complaint. Authentication, case
    // verification and reviewer authority must be checked by the future caller.
    public static RankedBehaviorLedgerReceipt FromVerifiedReport(string gameMode, Guid matchId,
        Guid subjectAccountId, int subjectSeat, Guid caseId, Guid decisionId, Guid reviewerId)
    {
        RequireRanked(gameMode);
        var row = new RankedBehaviorOrigin(new(true, caseId, Guid.Empty), matchId, subjectAccountId,
            subjectSeat, RankedBehaviorFact.VerifiedReport, decisionId, null, null, reviewerId);
        if (!ValidOrigin(row)) throw new ArgumentException("Invalid independently verified report.");
        return new(row);
    }

    // A separate authorized review can void the effect of one origin; it does
    // not delete or rewrite the evidence or fabricate a new completion. The full
    // origin is bound to the correction and must match committed history.
    public static RankedBehaviorLedgerReceipt FromHumanCorrection(RankedBehaviorOrigin original,
        Guid reviewerId, Guid decisionId, RankedBehaviorCorrectionReason reason)
    {
        ArgumentNullException.ThrowIfNull(original);
        var correction = new RankedBehaviorCorrection(original, reviewerId, decisionId, reason);
        if (!ValidCorrection(correction)) throw new ArgumentException("Invalid independent correction.");
        return new(original, correction);
    }

    // A storage adapter must lock the canonical key; read complete history of
    // both origin and correction (all result/decision IDs); enforce unique keys
    // and append only under that same transaction. For report cases, do not
    // filter the history by subject, or a changed subject could be accepted.
    // A recorded exact retry remains a no-op even after a human correction.
    public RankedBehaviorWriteDecision CompareCommittedHistory(
        IReadOnlyCollection<RankedBehaviorOrigin> origins,
        IReadOnlyCollection<RankedBehaviorCorrection> corrections)
    {
        ArgumentNullException.ThrowIfNull(origins);
        ArgumentNullException.ThrowIfNull(corrections);
        if (origins.Count == 0)
            return corrections.Count == 0 && Correction is null
                ? RankedBehaviorWriteDecision.AppendOrigin : RankedBehaviorWriteDecision.Conflict;
        if (origins.Count != 1 || origins.Single() != Original || corrections.Count > 1)
            return RankedBehaviorWriteDecision.Conflict;
        if (corrections.Count == 1)
        {
            var committed = corrections.Single();
            if (committed is null || committed.Original != Original || !ValidCorrection(committed))
                return RankedBehaviorWriteDecision.Conflict;
            return Correction is null || Correction == committed
                ? RankedBehaviorWriteDecision.AlreadyRecorded : RankedBehaviorWriteDecision.Conflict;
        }
        return Correction is null ? RankedBehaviorWriteDecision.AlreadyRecorded : RankedBehaviorWriteDecision.AppendCorrection;
    }

    private static void RequireRanked(string mode)
    {
        if (mode != "ranked") throw new ArgumentException("Only ranked evidence is accepted.", nameof(mode));
    }

    private static bool ValidOrigin(RankedBehaviorOrigin row)
    {
        if (row.MatchId == Guid.Empty || row.AccountId == Guid.Empty || row.Key.SourceId == Guid.Empty ||
            row.EvidenceId == Guid.Empty || row.Seat is < 0 or > 3) return false;
        if (row.Key.IsReport)
            return row.Key.AccountId == Guid.Empty && row.Fact == RankedBehaviorFact.VerifiedReport &&
                row.TerminalSequence is null && row.ExplicitLeaveSequence is null &&
                row.ReviewerId is Guid reviewer && reviewer != Guid.Empty && reviewer != row.AccountId;
        if (row.Key.SourceId != row.MatchId || row.Key.AccountId != row.AccountId ||
            row.TerminalSequence is not long terminal || terminal <= 0 || row.ReviewerId is not null)
            return false;
        return row.Fact == RankedBehaviorFact.ExplicitLeave
            ? row.ExplicitLeaveSequence is long leave && leave > 0 && leave < terminal
            : (row.Fact is RankedBehaviorFact.HumanCompletion or RankedBehaviorFact.Interrupted) &&
                row.ExplicitLeaveSequence is null;
    }

    private static bool ValidCorrection(RankedBehaviorCorrection row) =>
        row.Original is not null && ValidOrigin(row.Original) &&
        row.ReviewerId != Guid.Empty && row.ReviewerId != row.Original.AccountId &&
        row.DecisionId != Guid.Empty && row.DecisionId != row.Original.EvidenceId &&
        row.Reason is RankedBehaviorCorrectionReason.InvalidEvidence or
            RankedBehaviorCorrectionReason.Misattributed or RankedBehaviorCorrectionReason.ReviewOverturned;
}
