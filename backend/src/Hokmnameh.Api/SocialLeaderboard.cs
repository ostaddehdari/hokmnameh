namespace Hokmnameh.Api;

internal enum SocialLeaderboardScope { Country, Province, City }
internal enum SocialLeaderboardMetric { Cups, Wins, WinRate }
internal sealed record SocialLeaderboardFilter(SocialLeaderboardScope Scope, SocialRegionPath Region);
internal sealed record SocialRankedSeasonStats(Guid AccountId, string SeasonId, int Cups, int Played, int Wins);
internal sealed record SocialLeaderboardCandidate(SocialProfileSnapshot Profile, SocialFriendPair? ViewerPair,
    SocialRankedSeasonStats Stats);
internal sealed record SocialLeaderboardRow(int Rank, Guid PublicProfileId, string Nickname, string AvatarId,
    int Cups, int Played, int Wins, decimal? WinPercent);

// Projection over a complete, viewer-authorized consistent snapshot. Ranked
// statistics have to come from committed adjudication, not practice/local play,
// client input, or a guessed score. Nothing here publishes a route.
internal static class SocialLeaderboard
{
    internal static IReadOnlyList<SocialLeaderboardRow>? Project(Guid authorizedViewer,
        RankedSeasonWindow season, SocialLeaderboardFilter filter, SocialLeaderboardMetric metric,
        IReadOnlyCollection<SocialLeaderboardCandidate>? candidates)
    {
        if (authorizedViewer == Guid.Empty || !SocialClubSeasonScores.Canonical(season) ||
            !ValidFilter(filter) || !Enum.IsDefined(metric) || candidates is null)
            return null;

        var accounts = new HashSet<Guid>();
        var publicIds = new HashSet<Guid>();
        var rows = new List<(SocialPublicProfile Profile, SocialRankedSeasonStats Stats, decimal? WinRate)>();
        foreach (var candidate in candidates)
        {
            // Incomplete, foreign, malformed or duplicate source rows do not
            // produce a misleading ranking. No hidden/private row is emitted.
            if (candidate is null || !SocialProfileProjection.Valid(candidate.Profile) ||
                candidate.Stats is not { } stats ||
                stats.AccountId != candidate.Profile.Privacy.AccountId || stats.SeasonId != season.Id ||
                stats.Cups < 0 || stats.Played < 0 || stats.Wins < 0 || stats.Wins > stats.Played ||
                !accounts.Add(stats.AccountId) || !publicIds.Add(candidate.Profile.PublicProfileId))
                return null;
            var privacy = candidate.Profile.Privacy;
            if (privacy.Visibility != SocialVisibility.Public || !privacy.AllowLeaderboard)
                continue;
            if (stats.AccountId != authorizedViewer &&
                (candidate.ViewerPair is null || !candidate.ViewerPair.Matches(authorizedViewer, stats.AccountId)))
                return null;
            var view = SocialProfileProjection.ForViewer(authorizedViewer, candidate.Profile, candidate.ViewerPair);
            if (view?.Region is null || !InScope(view.Region, filter))
                continue;
            decimal? rate = stats.Played == 0 ? null : 100m * stats.Wins / stats.Played;
            if (metric == SocialLeaderboardMetric.WinRate && !rate.HasValue)
                continue;
            rows.Add((view, stats, rate));
        }

        decimal MetricValue((SocialPublicProfile Profile, SocialRankedSeasonStats Stats, decimal? WinRate) row) =>
            metric switch
            {
                SocialLeaderboardMetric.Cups => row.Stats.Cups,
                SocialLeaderboardMetric.Wins => row.Stats.Wins,
                SocialLeaderboardMetric.WinRate => row.WinRate!.Value,
                _ => throw new InvalidOperationException()
            };
        var ordered = rows.OrderByDescending(MetricValue)
            .ThenBy(row => row.Profile.PublicProfileId).ToArray();
        int rank = 0;
        decimal preceding = -1;
        var result = new List<SocialLeaderboardRow>(ordered.Length);
        for (int i = 0; i < ordered.Length; i++)
        {
            var row = ordered[i];
            decimal current = MetricValue(row);
            if (current != preceding) rank = i + 1;
            preceding = current;
            // Even an opted-in user's geography is not copied to each row.
            // The caller already has the scope of this board.
            result.Add(new(rank, row.Profile.PublicProfileId, row.Profile.Nickname,
                row.Profile.AvatarId, row.Stats.Cups, row.Stats.Played, row.Stats.Wins, row.WinRate));
        }
        return result.AsReadOnly();
    }

    private static bool ValidFilter(SocialLeaderboardFilter? filter) =>
        filter?.Region is { } region && SocialRegionPath.Valid(region) && (filter.Scope switch
        {
            SocialLeaderboardScope.Country => region.Province is null && region.City is null,
            SocialLeaderboardScope.Province => region.Province is not null && region.City is null,
            SocialLeaderboardScope.City => region.Province is not null && region.City is not null,
            _ => false
        });

    private static bool InScope(SocialRegionPath consented, SocialLeaderboardFilter filter) =>
        consented.Country == filter.Region.Country && (filter.Scope switch
        {
            SocialLeaderboardScope.Country => true,
            SocialLeaderboardScope.Province => consented.Province == filter.Region.Province,
            SocialLeaderboardScope.City => consented.Province == filter.Region.Province &&
                consented.City == filter.Region.City,
            _ => false
        });
}
