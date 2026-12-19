namespace Hokmnameh.Api;

internal readonly record struct DecisionInterval(double Estimate, double Lower, double Upper);
internal readonly record struct DecisionPolicyEvidence(DecisionInterval HiddenDealVariation,
    DecisionInterval OwnContinuationDelta, DecisionInterval PartnerContinuationDelta);

// Paired differences on common independently drawn worlds. The bound covers
// all candidate differences by union bound when the best is sample-selected.
// It describes simulation sampling error only.
internal struct PairedWinChanges
{
    private int _netWins;

    internal void Add(bool baseline, bool alternative)
    {
        if (baseline != alternative) _netWins += alternative ? 1 : -1;
    }

    internal DecisionInterval Interval(int samples, int comparisons, bool nonNegative)
    {
        if (samples <= 0 || comparisons < 0 || Math.Abs((long)_netWins) > samples)
            throw new ArgumentOutOfRangeException(nameof(samples));
        if (comparisons == 0)
        {
            if (_netWins != 0) throw new ArgumentException("No comparisons cannot contain paired changes.");
            return new(0, 0, 0); // structural: exactly one legal option, not a confidence estimate
        }
        double estimate = (double)_netWins / samples;
        double width = Math.Sqrt(2 * Math.Log(2 * comparisons / 0.05) / samples);
        return new(estimate, Math.Max(nonNegative ? 0 : -1, estimate - width), Math.Min(1, estimate + width));
    }

    internal static DecisionPolicyEvidence Evidence(int wins, int samples, PairedWinChanges own, PairedWinChanges partner)
    {
        if (samples <= 0 || wins < 0 || wins > samples)
            throw new ArgumentOutOfRangeException(nameof(wins));
        var (p, lower, upper) = BaselineRound.WinInterval(wins, samples);
        // The modeled chance that two independent synthetic deals yield
        // different outcomes with the same action and continuation policy.
        static double Disagreement(double probability) => 2 * probability * (1 - probability);
        double lo = Disagreement(lower), hi = Disagreement(upper);
        var variation = new DecisionInterval(Disagreement(p), Math.Min(lo, hi),
            lower <= 0.5 && upper >= 0.5 ? 0.5 : Math.Max(lo, hi));
        return new(variation, own.Interval(samples, 2, nonNegative: false), partner.Interval(samples, 2, nonNegative: false));
    }
}
