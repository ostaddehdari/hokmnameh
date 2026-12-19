namespace Hokmnameh.Api;

internal enum RankedReviewSignalKind { RepeatedOpposition, ConcentratedWins, RepeatedReadyDecline }

// These are internal, bounded receipts from finalized ranked adjudication and
// authenticated Ready history. Transport metadata has no place in this contract.
internal sealed record RankedReviewMatch(Guid MatchId, Guid AdjudicationId, DateTimeOffset FinishedAt,
    Guid Team0First, Guid Team0Second, Guid Team1First, Guid Team1Second, int WinningTeam);

internal sealed record RankedReviewDecline(Guid ReservationId, RankedCommittedReadyAnswer Answer);
internal sealed record RankedReviewSignal(RankedReviewSignalKind Kind, Guid? OpponentId,
    IReadOnlyList<Guid> EvidenceIds);

internal sealed record RankedReviewBatch(Guid Subject, string PolicyVersion,
    DateTimeOffset WindowStartsAt, DateTimeOffset WindowEndsAt, IReadOnlyList<RankedReviewSignal> Signals);

// The authorized caller selects the time horizon and thresholds. These findings
// describe observed patterns, not intent, and have no penalty side effects.
internal sealed class RankedIntegrityReview
{
    internal const int MaximumReceipts = 256;
    private readonly string _policyVersion;
    private readonly TimeSpan _window;
    internal TimeSpan Window=>_window;
    private readonly int _repeatedOpposition, _concentratedWins, _readyDeclines;

    public RankedIntegrityReview(string policyVersion, TimeSpan window, int repeatedOpposition,
        int concentratedWins, int readyDeclines)
    {
        if (string.IsNullOrWhiteSpace(policyVersion) || policyVersion.Length > 64 ||
            window <= TimeSpan.Zero || window > TimeSpan.FromDays(90) ||
            repeatedOpposition is < 2 or > MaximumReceipts ||
            concentratedWins < repeatedOpposition || concentratedWins > MaximumReceipts ||
            readyDeclines is < 2 or > MaximumReceipts)
            throw new ArgumentException("Invalid ranked review policy.");
        (_policyVersion, _window, _repeatedOpposition, _concentratedWins, _readyDeclines) =
            (policyVersion, window, repeatedOpposition, concentratedWins, readyDeclines);
    }

    public RankedReviewBatch Evaluate(Guid subject, DateTimeOffset utcNow,
        IReadOnlyList<RankedReviewMatch> matches, IReadOnlyList<RankedReviewDecline> declines)
    {
        ArgumentNullException.ThrowIfNull(matches);
        ArgumentNullException.ThrowIfNull(declines);
        if (subject == Guid.Empty || utcNow.Offset != TimeSpan.Zero ||
            utcNow < DateTimeOffset.MinValue + _window ||
            matches.Count > MaximumReceipts || declines.Count > MaximumReceipts)
            throw new ArgumentException("Invalid ranked evidence scope.");
        var start = utcNow - _window;
        var encounters = new Dictionary<Guid, List<(Guid Evidence, bool Won)>>();
        var matchIds = new HashSet<Guid>();
        var reservationIds = new HashSet<Guid>();
        var evidenceIds = new HashSet<Guid>();
        foreach (var row in matches.OrderBy(x => x?.FinishedAt).ThenBy(x => x?.MatchId))
        {
            if (matchIds.Count >= MaximumReceipts || row is null || row.MatchId == Guid.Empty ||
                row.AdjudicationId == Guid.Empty || !matchIds.Add(row.MatchId) || !evidenceIds.Add(row.AdjudicationId) ||
                !InWindow(row.FinishedAt, start, utcNow) || row.WinningTeam is not (0 or 1))
                throw new ArgumentException("Invalid finalized ranked match receipt.", nameof(matches));

            Guid[] players = [row.Team0First, row.Team0Second, row.Team1First, row.Team1Second];
            int seat = Array.IndexOf(players, subject);
            if (seat < 0 || players.Contains(Guid.Empty) || players.Distinct().Count() != 4)
                throw new ArgumentException("Receipt does not describe the reviewing subject.", nameof(matches));

            int team = seat / 2;
            for (int i = (1 - team) * 2; i < (1 - team) * 2 + 2; i++)
            {
                if (!encounters.TryGetValue(players[i], out var history))
                    encounters.Add(players[i], history = new());
                history.Add((row.AdjudicationId, row.WinningTeam == team));
            }
        }

        var declineEvidence = new List<Guid>();
        foreach (var row in declines.OrderBy(x => x?.Answer.AnsweredAt).ThenBy(x => x?.ReservationId))
        {
            if (declineEvidence.Count >= MaximumReceipts || row is null || row.ReservationId == Guid.Empty ||
                !reservationIds.Add(row.ReservationId) || row.Answer.AccountId != subject ||
                row.Answer.TicketId == Guid.Empty || row.Answer.ReceiptId == Guid.Empty ||
                !evidenceIds.Add(row.Answer.ReceiptId) || row.Answer.Revision is < 1 or > 4 ||
                row.Answer.Decision != RankedReadyDecision.Decline || !InWindow(row.Answer.AnsweredAt, start, utcNow))
                throw new ArgumentException("Invalid authenticated Ready decline receipt.", nameof(declines));
            declineEvidence.Add(row.Answer.ReceiptId);
        }

        var signals = new List<RankedReviewSignal>();
        foreach (var (opponent, history) in encounters.OrderBy(x => x.Key))
        {
            if (history.Count >= _repeatedOpposition)
                signals.Add(new(RankedReviewSignalKind.RepeatedOpposition, opponent,
                    Array.AsReadOnly(history.Select(x => x.Evidence).ToArray())));
            // Limit this particular signal to unbroken concentration. One win
            // against a familiar opponent, or a mixed series, has no such signal.
            if (history.Count >= _concentratedWins && history.All(x => x.Won))
                signals.Add(new(RankedReviewSignalKind.ConcentratedWins, opponent,
                    Array.AsReadOnly(history.Select(x => x.Evidence).ToArray())));
        }
        if (declineEvidence.Count >= _readyDeclines)
            signals.Add(new(RankedReviewSignalKind.RepeatedReadyDecline, null, declineEvidence.AsReadOnly()));
        return new(subject, _policyVersion, start, utcNow, signals.AsReadOnly());
    }

    private static bool InWindow(DateTimeOffset time, DateTimeOffset start, DateTimeOffset end) =>
        time != default && time.Offset == TimeSpan.Zero && time >= start && time <= end;
}

internal enum RankedReviewStatus { AwaitingReviewer, ClarificationRequested, ClosedWithoutAction }
internal enum RankedAppealStatus { Pending, Accepted, Declined }
internal sealed record RankedIntegrityReviewView(Guid CaseId, int Revision, string PolicyVersion,
    IReadOnlyList<RankedReviewSignalKind> SignalTypes, RankedReviewStatus Status, RankedAppealStatus? Appeal);

// Trusted case transitions for a store that binds callers to authenticated
// accounts and distinct, authorized reviewers and writes via revision CAS.
internal sealed class RankedIntegrityCase
{
    private readonly RankedReviewBatch _batch;
    private readonly Guid? _reviewer;
    private readonly Guid? _appealReceipt;
    private readonly RankedAppealStatus? _appealStatus;

    public Guid CaseId { get; }
    public int Revision { get; }
    public RankedReviewStatus Status { get; }

    private RankedIntegrityCase(Guid id, RankedReviewBatch batch, int revision, RankedReviewStatus status,
        Guid? reviewer = null, Guid? appealReceipt = null, RankedAppealStatus? appealStatus = null)
    {
        CaseId = id;
        _batch = batch;
        Revision = revision;
        Status = status;
        _reviewer = reviewer;
        _appealReceipt = appealReceipt;
        _appealStatus = appealStatus;
    }

    public static RankedIntegrityCase Open(Guid caseId, RankedReviewBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (caseId == Guid.Empty || batch.Subject == Guid.Empty || batch.Signals is not { Count: > 0 })
            throw new ArgumentException("A nonempty authorized review is required.");
        var frozen = batch with { Signals = Array.AsReadOnly(batch.Signals.Select(signal =>
            signal with { EvidenceIds = Array.AsReadOnly(signal.EvidenceIds.ToArray()) }).ToArray()) };
        return new(caseId, frozen, 0, RankedReviewStatus.AwaitingReviewer);
    }

    public RankedIntegrityCase Review(Guid authorizedReviewer, int expectedRevision, bool requestClarification)
    {
        CheckRevision(expectedRevision);
        if (Status != RankedReviewStatus.AwaitingReviewer || authorizedReviewer == Guid.Empty ||
            authorizedReviewer == _batch.Subject)
            throw new InvalidOperationException("A distinct authorized reviewer is required.");
        return new(CaseId, _batch, Revision + 1,
            requestClarification ? RankedReviewStatus.ClarificationRequested : RankedReviewStatus.ClosedWithoutAction,
            authorizedReviewer);
    }

    public RankedIntegrityCase Appeal(Guid authenticatedSubject, Guid receiptId, int expectedRevision)
    {
        if (authenticatedSubject != _batch.Subject || receiptId == Guid.Empty)
            throw new InvalidOperationException("An appeal requires the authenticated subject.");
        if (_appealReceipt == receiptId) return this;
        CheckRevision(expectedRevision);
        if (Status != RankedReviewStatus.ClarificationRequested || _appealReceipt != null)
            throw new InvalidOperationException("The case cannot accept a new appeal.");
        return new(CaseId, _batch, Revision + 1, Status, _reviewer, receiptId, RankedAppealStatus.Pending);
    }

    public RankedIntegrityCase ResolveAppeal(Guid authorizedReviewer, int expectedRevision, bool accepted)
    {
        CheckRevision(expectedRevision);
        if (_appealStatus != RankedAppealStatus.Pending || authorizedReviewer == Guid.Empty ||
            authorizedReviewer == _batch.Subject || authorizedReviewer == _reviewer)
            throw new InvalidOperationException("An independent authorized reviewer is required.");
        return new(CaseId, _batch, Revision + 1, RankedReviewStatus.ClosedWithoutAction, _reviewer,
            _appealReceipt, accepted ? RankedAppealStatus.Accepted : RankedAppealStatus.Declined);
    }

    public RankedIntegrityReviewView? ReadOwn(Guid authenticatedSubject) =>
        authenticatedSubject == _batch.Subject
            ? new(CaseId, Revision, _batch.PolicyVersion,
                Array.AsReadOnly(_batch.Signals.Select(x => x.Kind).Distinct().Order().ToArray()), Status, _appealStatus)
            : null;

    // Actor auth and staff role authorization belong to the provider. This
    // evidence reference is never returned from the subject-scoped projection.
    internal RankedReviewBatch ReviewEvidence => _batch;

    private void CheckRevision(int revision)
    {
        if (revision != Revision) throw new InvalidOperationException("Stale ranked review revision.");
    }
}
