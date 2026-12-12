using System.Text.Json.Serialization;
using System.Threading.Channels;
using Hokmnameh.Core;

namespace Hokmnameh.Api;

// Internal work token. A future authenticated producer must bind the seat to
// the account and pin a finished audit sequence; no client-supplied seats.
internal readonly record struct DecisionReviewKey(Guid MatchId, int Seat, long FinalSequence);
internal enum ReviewAdmission { Accepted, InFlight, Busy, Invalid }
internal enum ReviewOutcome { Evaluated, NotVerified }

internal readonly record struct DecisionReviewSummary(long BeforeSequence, int Round,
    DecisionKindV1 Kind, string Model, int Samples, double ChosenEstimate, double BestEstimate,
    double ChosenLower, double ChosenUpper,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DecisionQualityEntry? Quality = null);

internal sealed record DecisionReviewResult(DecisionReviewKey Key, ReviewOutcome Outcome,
    int Observed, int Inspected, IReadOnlyList<DecisionReviewSummary> Summaries);

// Bounded, process-local worker primitive. Not registered on the web host;
// neither live room mutations nor match requests run review work.
internal sealed class DecisionReviewQueue
{
    private readonly Channel<DecisionReviewKey> _pending;
    private readonly HashSet<(Guid MatchId, int Seat)> _inFlight = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _worker = new(1, 1);
    private readonly int _capacity, _decisionBudget, _sequenceBudget;

    internal DecisionReviewQueue(int capacity, int decisionBudget, int sequenceBudget)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(decisionBudget);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sequenceBudget);
        _capacity = capacity;
        _decisionBudget = decisionBudget;
        _sequenceBudget = sequenceBudget;
        _pending = Channel.CreateBounded<DecisionReviewKey>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            AllowSynchronousContinuations = false
        });
    }

    internal ReviewAdmission TrySchedule(DecisionReviewKey key)
    {
        if (key.MatchId == Guid.Empty || key.Seat is < 0 or > 3 ||
            key.FinalSequence <= 0 || key.FinalSequence > _sequenceBudget)
            return ReviewAdmission.Invalid;
        var id = (key.MatchId, key.Seat);
        lock (_gate)
        {
            if (_inFlight.Contains(id)) return ReviewAdmission.InFlight;
            if (_inFlight.Count >= _capacity) return ReviewAdmission.Busy;
            _inFlight.Add(id);
            if (_pending.Writer.TryWrite(key)) return ReviewAdmission.Accepted;
            _inFlight.Remove(id);
            return ReviewAdmission.Busy;
        }
    }

    // Only the trusted worker supplies the replay loader, which must honor the
    // pinned ID and event bound. The queue retains neither the loader nor any
    // replay/secret/hand data. Failures and cancellation release the reservation.
    internal async Task<DecisionReviewResult> RunNextAsync(
        Func<Guid, long, ReplayBundleV1> loadPinned, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(loadPinned);
        await _worker.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var key = await _pending.Reader.ReadAsync(cancellation).ConfigureAwait(false);
            try
            {
                return await Task.Run(() => Evaluate(key, loadPinned, _decisionBudget, cancellation), cancellation).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate) _inFlight.Remove((key.MatchId, key.Seat));
            }
        }
        finally { _worker.Release(); }
    }

    internal static DecisionReviewResult Evaluate(DecisionReviewKey key,
        Func<Guid, long, ReplayBundleV1> loadPinned, int decisionBudget, CancellationToken cancellation)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(decisionBudget);
        IReadOnlyList<ReviewedDecisionV2> decisions;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            using var replay = loadPinned(key.MatchId, key.FinalSequence);
            if (replay.MatchId != key.MatchId || replay.AuditSequence != key.FinalSequence ||
                replay.Events.Count != key.FinalSequence)
                return NotVerified(key);
            // Verifies the stream and GamePhase.Finished before the model runs.
            decisions = MatchReplay.ObserveFinishedMatch(replay, key.Seat);
        }
        catch (GameRuleException) { return NotVerified(key); }

        int inspected = Math.Min(decisions.Count, decisionBudget);
        var summaries = new List<DecisionReviewSummary>(inspected);
        for (int i = 0; i < inspected; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var decision = decisions[(int)((long)i * decisions.Count / inspected)];
            var view = decision.Observation;
            if (CardDecisionBaseline.Evaluate(decision, cancellation) is { } cards)
            {
                var chosen = cards.Options.First(x => x.Card == cards.ChosenCard);
                var best = cards.Options.First(x => x.Card == cards.BestCard);
                summaries.Add(new(view.BeforeSequence, view.Round, view.Kind, cards.Model, cards.Samples,
                    chosen.Estimate, best.Estimate, Math.Min(chosen.Lower, chosen.Estimate),
                    Math.Max(chosen.Upper, chosen.Estimate)));
            }
            else if (TrumpDecisionBaseline.Evaluate(decision, cancellation) is { } trumps)
            {
                var chosen = trumps.Options.First(x => x.Trump == trumps.ChosenTrump);
                var best = trumps.Options.First(x => x.Trump == trumps.BestTrump);
                summaries.Add(new(view.BeforeSequence, view.Round, view.Kind, trumps.Model, trumps.Samples,
                    chosen.Estimate, best.Estimate, Math.Min(chosen.Lower, chosen.Estimate),
                    Math.Max(chosen.Upper, chosen.Estimate)));
            }
        }

        cancellation.ThrowIfCancellationRequested();
        return new(key, ReviewOutcome.Evaluated, decisions.Count, inspected, summaries.AsReadOnly());
    }

    private static DecisionReviewResult NotVerified(DecisionReviewKey key) =>
        new(key, ReviewOutcome.NotVerified, 0, 0, Array.Empty<DecisionReviewSummary>());
}
