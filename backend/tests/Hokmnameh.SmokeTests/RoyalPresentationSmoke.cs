using Hokmnameh.Unity;
using Kind = Hokmnameh.Unity.RoyalShowcasePresentation.ContentKind;

internal static class RoyalPresentationSmoke
{
    internal static void Run(Action<bool, string> assert)
    {
        assert(!RoyalShowcasePresentation.TryPresent(false, "Hidden", "asset", Kind.Fiction, true, out var hidden)
            && hidden.Title == null && hidden.AssetKey == null, "private or stale showcase exposes no artwork fields");
        assert(RoyalShowcasePresentation.TryPresent(true, "تاج‌شکسته", "crown_v1", Kind.Fiction, true, out var fa)
            && fa.Title == "تاج‌شکسته" && fa.Classification == "افسانه‌ای", "Persian joiner preserved and fiction identified");
        assert(RoyalShowcasePresentation.TryPresent(true, "Reviewed title", "portrait-v2", Kind.ReviewedHistorical, false, out var en)
            && en.Classification == "Reviewed historical content", "historical classification is explicit");
        assert(!RoyalShowcasePresentation.TryPresent(true, "Hidden\u202e title", "asset", Kind.Fiction, false, out _), "bidirectional override rejected");
        assert(!RoyalShowcasePresentation.TryPresent(true, "Hidden\u2066 title", "asset", Kind.Fiction, false, out _), "direction isolate rejected");
        assert(!RoyalShowcasePresentation.TryPresent(true, "Title", "../private", Kind.Fiction, true, out _)
            && !RoyalShowcasePresentation.TryPresent(true, "Title", "https://host/image", Kind.Fiction, true, out _)
            && !RoyalShowcasePresentation.TryPresent(true, "Title", "asset", (Kind)99, true, out _), "unsafe asset keys and unreviewed classifications fail closed");
        var unknown = SocialLeaderboardPresentation.ForRow(false, 1, 200, 10, 20, 50, true);
        assert(unknown.Rank == "—" && unknown.Cups == "—" && unknown.Wins == "—" && unknown.Played == "—" && unknown.WinRate == "—", "stale social projection masks all metrics");
        var zero = SocialLeaderboardPresentation.ForRow(true, 1, 0, 0, 0, null, false);
        assert(zero.Rank == "1" && zero.Cups == "0" && zero.WinRate == "—", "verified zero differs from unknown rate");
        var valid = SocialLeaderboardPresentation.ForRow(true, 2, 100, 1, 3, 33.3m, true);
        assert(valid.Rank == "۲" && valid.WinRate == "۳۳٫۳٪", "Persian numbers and percentage display correctly");
        var invalid = SocialLeaderboardPresentation.ForRow(true, 2, 100, 4, 3, 100, false);
        assert(invalid.Rank == "—" && invalid.WinRate == "—", "inconsistent score sample suppressed");
    }
}
