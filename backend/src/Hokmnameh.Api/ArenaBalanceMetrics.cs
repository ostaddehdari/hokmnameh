using Hokmnameh.Core.Arena;

namespace Hokmnameh.Api;

internal sealed record ArenaBalanceSeat(
    IReadOnlySet<ArenaActionKind> Opportunities,
    IReadOnlySet<ArenaActionKind> Selections,
    bool Won);

internal sealed record ArenaPowerBalanceReport(
    ArenaActionKind Power,
    long? EligibleSeatRounds,
    long? SelectedSeatRounds,
    double? SelectionRate,
    long? WinningSelections,
    double? WinRateOnSelection,
    long? ExposedSeatRounds,
    long? ComplaintSeatRounds,
    double? ComplaintRate)
{
    // A descriptive review state, not an approved balance threshold.
    public string ReviewState => SelectionRate.HasValue && WinRateOnSelection.HasValue && ComplaintRate.HasValue
        ? "descriptive-review-ready"
        : SelectionRate.HasValue || WinRateOnSelection.HasValue || ComplaintRate.HasValue
            ? "partial-denominators" : "insufficient-denominators";
}

internal sealed record ArenaBalanceReport(
    string Format,
    string RulesetId,
    string ExperimentRevision,
    int MinimumDenominator,
    ArenaPowerBalanceReport[] Powers)
{
    public string Interpretation => "consented-completed-seat-rounds-descriptive-not-causal";
    public string ComplaintDenominator => "all-seats-in-rounds-exposed-to-power";
}

internal sealed class ArenaBalanceMetrics
{
    private const int MinimumDenominator = 10;
    private const int RevisionLimit = 32;
    private static readonly ArenaActionKind[] Powers =
    [
        ArenaActionKind.DelegateTrump, ArenaActionKind.VetoTrump,
        ArenaActionKind.TransferLead, ArenaActionKind.BreakSuit
    ];

    private readonly object _gate = new();
    private readonly Dictionary<string, PowerTotals[]> _byRevision = new(StringComparer.Ordinal);

    internal static bool IsPower(ArenaActionKind power) => Array.IndexOf(Powers, power) >= 0;

    // The round authority supplies one observation per seat only after a round
    // with four opted-in seats finishes. It owns the completion receipt.
    internal bool RecordCompletion(string experimentRevision, IReadOnlyList<ArenaBalanceSeat> seats)
    {
        if (!ArenaRollout.IsValidRevision(experimentRevision) || seats.Count != 4 ||
            seats[0].Won != seats[2].Won || seats[1].Won != seats[3].Won || seats[0].Won == seats[1].Won ||
            seats.Any(seat => !seat.Opportunities.All(IsPower) || !seat.Selections.IsSubsetOf(seat.Opportunities)))
            return false;

        lock (_gate)
        {
            if (!_byRevision.TryGetValue(experimentRevision, out var totals))
            {
                if (_byRevision.Count >= RevisionLimit) return false;
                totals = Powers.Select(_ => new PowerTotals()).ToArray();
                _byRevision.Add(experimentRevision, totals);
            }

            for (int i = 0; i < Powers.Length; i++)
            {
                var power = Powers[i];
                var row = totals[i];
                bool exposed = false;
                foreach (var seat in seats)
                {
                    if (seat.Opportunities.Contains(power)) row.EligibleSeatRounds++;
                    if (!seat.Selections.Contains(power)) continue;
                    exposed = true;
                    row.SelectedSeatRounds++;
                    if (seat.Won) row.WinningSelections++;
                }

                if (exposed) row.ExposedSeatRounds += seats.Count;
            }
            return true;
        }
    }

    // The retained round verifies membership, opt-in, exposure and the unique
    // per-seat/power complaint receipt before recording the aggregate.
    internal bool RecordComplaint(string experimentRevision, ArenaActionKind power)
    {
        int index = Array.IndexOf(Powers, power);
        if (index < 0 || !ArenaRollout.IsValidRevision(experimentRevision)) return false;
        lock (_gate)
        {
            if (!_byRevision.TryGetValue(experimentRevision, out var totals)) return false;
            var row = totals[index];
            if (row.ComplaintSeatRounds >= row.ExposedSeatRounds) return false;
            row.ComplaintSeatRounds++;
            return true;
        }
    }

    internal ArenaBalanceReport? Summary(string experimentRevision)
    {
        if (!ArenaRollout.IsValidRevision(experimentRevision)) return null;
        lock (_gate)
        {
            _byRevision.TryGetValue(experimentRevision, out var totals);
            var powers = Powers.Select((power, index) => Report(power, totals?[index])).ToArray();
            return new ArenaBalanceReport("arena-balance-v1", ArenaRound.RulesetId,
                experimentRevision, MinimumDenominator, powers);
        }
    }

    private static ArenaPowerBalanceReport Report(ArenaActionKind power, PowerTotals? row)
    {
        if (row is null) return new(power, null, null, null, null, null, null, null, null);

        bool selectionVisible = row.EligibleSeatRounds >= MinimumDenominator;
        bool winsVisible = row.SelectedSeatRounds >= MinimumDenominator;
        bool complaintsVisible = row.ExposedSeatRounds >= MinimumDenominator;
        return new ArenaPowerBalanceReport(
            power,
            selectionVisible ? row.EligibleSeatRounds : null,
            selectionVisible ? row.SelectedSeatRounds : null,
            selectionVisible ? (double)row.SelectedSeatRounds / row.EligibleSeatRounds : null,
            winsVisible ? row.WinningSelections : null,
            winsVisible ? (double)row.WinningSelections / row.SelectedSeatRounds : null,
            complaintsVisible ? row.ExposedSeatRounds : null,
            complaintsVisible ? row.ComplaintSeatRounds : null,
            complaintsVisible ? (double)row.ComplaintSeatRounds / row.ExposedSeatRounds : null);
    }

    private sealed class PowerTotals
    {
        internal long EligibleSeatRounds;
        internal long SelectedSeatRounds;
        internal long WinningSelections;
        internal long ExposedSeatRounds;
        internal long ComplaintSeatRounds;
    }
}
