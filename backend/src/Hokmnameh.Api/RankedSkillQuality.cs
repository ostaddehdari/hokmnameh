namespace Hokmnameh.Api;

// Internal snapshots from the future adjudicated ranking store, never from client JSON.
internal readonly record struct RankedSkill(double Mean, double Uncertainty);
internal readonly record struct RankedSkillEstimate(double Team0Win, double LowerBound, double UpperBound)
{
    public double WorstSide => Math.Max(UpperBound, 1d - LowerBound);
}

// Prototype quality model, not an observed confidence interval or a rating writer.
// No economy, season cups, identity metadata or party bonus enters the model.
internal sealed class RankedSkillQuality
{
    private const double MaxMagnitude = 1_000_000d;
    public string Version { get; }
    private readonly double _performanceScale;
    private readonly double _uncertaintyMultiplier;

    public RankedSkillQuality(string version, double performanceScale, double uncertaintyMultiplier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (!double.IsFinite(performanceScale) || performanceScale < 0.001d || performanceScale > MaxMagnitude)
            throw new ArgumentOutOfRangeException(nameof(performanceScale));
        if (!double.IsFinite(uncertaintyMultiplier) || uncertaintyMultiplier <= 0d || uncertaintyMultiplier > 10d)
            throw new ArgumentOutOfRangeException(nameof(uncertaintyMultiplier));
        Version = version;
        _performanceScale = performanceScale;
        _uncertaintyMultiplier = uncertaintyMultiplier;
    }

    public RankedSkillEstimate? Estimate(RankedSkill a, RankedSkill b, RankedSkill c, RankedSkill d)
    {
        if (!Valid(a) || !Valid(b) || !Valid(c) || !Valid(d)) return null;
        double gap = a.Mean + b.Mean - c.Mean - d.Mean;
        double spread = _uncertaintyMultiplier * Math.Sqrt(
            Square(a.Uncertainty) + Square(b.Uncertainty) + Square(c.Uncertainty) + Square(d.Uncertainty));
        return new RankedSkillEstimate(Probability(gap), Probability(gap - spread), Probability(gap + spread));
    }

    // Adapter for RankedCandidateSelection. An approved policy supplies the same
    // envelope rule for every composition and an independent network eligibility gate.
    public Func<RankedLineup, decimal?> CreateEvaluator(IReadOnlyDictionary<Guid, RankedSkill> skills,
        double maximumFavoredSide, Func<RankedLineup, bool> networkEligible)
    {
        ArgumentNullException.ThrowIfNull(skills);
        ArgumentNullException.ThrowIfNull(networkEligible);
        if (!double.IsFinite(maximumFavoredSide) || maximumFavoredSide < 0.5d || maximumFavoredSide >= 1d)
            throw new ArgumentOutOfRangeException(nameof(maximumFavoredSide));
        if (skills.Count > RankedCandidateSelection.BatchLimit * 2)
            throw new ArgumentOutOfRangeException(nameof(skills));
        var snapshot = new Dictionary<Guid, RankedSkill>(skills);
        return lineup =>
        {
            if (!snapshot.TryGetValue(lineup.Team0First.AccountId, out var a) ||
                !snapshot.TryGetValue(lineup.Team0Second.AccountId, out var b) ||
                !snapshot.TryGetValue(lineup.Team1First.AccountId, out var c) ||
                !snapshot.TryGetValue(lineup.Team1Second.AccountId, out var d))
                return null;

            var estimate = Estimate(a, b, c, d);
            if (estimate is not { } signal || signal.WorstSide > maximumFavoredSide || !networkEligible(lineup))
                return null;
            // Under the hard limit, prefer a tighter worst-side estimate at equal queue priority.
            return (decimal)(signal.WorstSide - 0.5d);
        };
    }

    private static double Square(double value) => value * value;
    internal static bool Valid(RankedSkill skill) =>
        double.IsFinite(skill.Mean) && Math.Abs(skill.Mean) <= MaxMagnitude &&
        double.IsFinite(skill.Uncertainty) && skill.Uncertainty > 0d && skill.Uncertainty <= MaxMagnitude;

    private double Probability(double gap)
    {
        double x = gap / _performanceScale;
        // The negative exponential branch never overflows at the numeric extremes.
        if (x >= 0d) return 1d / (1d + Math.Exp(-x));
        double t = Math.Exp(x);
        return t / (1d + t);
    }
}
