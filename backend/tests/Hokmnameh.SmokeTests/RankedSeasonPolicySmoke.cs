using Hokmnameh.Api;

internal static class RankedSeasonPolicySmoke
{
    internal static void Run(Action<bool, string> assert)
    {
        // Fixture values only; production league thresholds and retention remain policy-gated.
        var policy = new RankedSeasonPolicy("synthetic-v1", new[] {0,100,300,600,1000,1500}, 5000);
        var expected = new[] { RankedLeague.Bronze, RankedLeague.Silver, RankedLeague.Gold,
            RankedLeague.Diamond, RankedLeague.Master, RankedLeague.Legend };
        int[] thresholds = [0,100,300,600,1000,1500];
        for (int i = 0; i < thresholds.Length; i++)
        {
            assert(policy.LeagueFor(thresholds[i]) == expected[i], "league threshold " + expected[i]);
            if (i > 0) assert(policy.LeagueFor(thresholds[i] - 1) == expected[i - 1], "league below threshold " + expected[i]);
        }
        assert(policy.PreviewResetCups(99, 100) == 99 && policy.PreviewResetCups(100, 100) == 100 &&
            policy.PreviewResetCups(101, 100) == 100 && policy.PreviewResetCups(300, 100) == 200,
            "soft reset never grants cups and rounds excess deterministically");
        assert(policy.PreviewResetCups(int.MaxValue, 0) == int.MaxValue / 2,
            "soft reset handles maximum cups without overflow");
        var before = RankedSeasonPolicy.WindowContaining(new DateTimeOffset(2026, 12, 31, 23, 59, 59, TimeSpan.Zero));
        var after = RankedSeasonPolicy.WindowContaining(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        assert(before.Id == "2026-Q4" && before.EndsBefore == after.StartsAt && after.Id == "2027-Q1",
            "quarter boundary exact UTC calendar time");
        var sameInstant = RankedSeasonPolicy.WindowContaining(new DateTimeOffset(2027, 1, 1, 2, 30, 0, TimeSpan.FromHours(3.5)));
        assert(sameInstant.Id == "2026-Q4", "local timezone cannot alter season assignment");
        var supplied = new[] { 0,100,300,600,1000,1500 };
        var frozen = new RankedSeasonPolicy("fixture", supplied, 5000);
        supplied[1] = 5;
        assert(frozen.LeagueFor(5) == RankedLeague.Bronze, "policy copies immutable thresholds");
    }
}
