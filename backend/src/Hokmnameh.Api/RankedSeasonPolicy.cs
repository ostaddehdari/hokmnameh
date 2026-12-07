using System.Globalization;

namespace Hokmnameh.Api;

internal enum RankedLeague { Bronze, Silver, Gold, Diamond, Master, Legend }
internal readonly record struct RankedSeasonWindow(string Id, DateTimeOffset StartsAt, DateTimeOffset EndsBefore);

// Pure display/reset policy. This does not write a result, mutate cups, or activate seasons.
internal sealed class RankedSeasonPolicy
{
    private readonly int[] _minimumCups;
    private readonly int _retainBasisPoints;
    public string Version { get; }

    public RankedSeasonPolicy(string version, IReadOnlyList<int> minimumCups, int retainBasisPoints)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentNullException.ThrowIfNull(minimumCups);
        if (minimumCups.Count != 6)
            throw new ArgumentException("Six league thresholds are required.", nameof(minimumCups));
        var thresholds = minimumCups.ToArray();
        if (thresholds.Length != 6 || thresholds[0] != 0 ||
            Enumerable.Range(1, 5).Any(i => thresholds[i] <= thresholds[i - 1]))
            throw new ArgumentException("Six strictly ascending league thresholds starting at zero are required.", nameof(minimumCups));
        if (retainBasisPoints is < 0 or > 10000)
            throw new ArgumentOutOfRangeException(nameof(retainBasisPoints));
        Version = version;
        _minimumCups = thresholds;
        _retainBasisPoints = retainBasisPoints;
    }

    public static RankedSeasonWindow WindowContaining(DateTimeOffset instant)
    {
        var utc = instant.ToUniversalTime();
        int quarter = (utc.Month - 1) / 3 + 1;
        var start = new DateTimeOffset(utc.Year, 1 + (quarter - 1) * 3, 1, 0, 0, 0, TimeSpan.Zero);
        if (start.Year == 9999 && quarter == 4) throw new ArgumentOutOfRangeException(nameof(instant));
        return new RankedSeasonWindow(utc.Year.ToString("0000", CultureInfo.InvariantCulture) + "-Q" +
            quarter.ToString(CultureInfo.InvariantCulture), start, start.AddMonths(3));
    }

    public RankedLeague LeagueFor(int cups)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cups);
        for (int i = _minimumCups.Length - 1; i > 0; i--)
            if (cups >= _minimumCups[i]) return (RankedLeague)i;
        return RankedLeague.Bronze;
    }

    public int PreviewResetCups(int cups, int baselineCups)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cups);
        ArgumentOutOfRangeException.ThrowIfNegative(baselineCups);
        // Keep scores at/below baseline unchanged; a reset never grants cups.
        if (cups <= baselineCups) return cups;
        return baselineCups + (int)(((long)cups - baselineCups) * _retainBasisPoints / 10000L);
    }
}
