using System;
using System.Globalization;

namespace Hokmnameh.Unity
{
    // Read-only labels for a future authenticated social overlay. Input must be a
    // current server projection for the selected geographic scope and season.
    // Missing/stale data is not a zero rank or score. No request or mutation API.
    internal static class SocialLeaderboardPresentation
    {
        internal enum Scope { Country, Province, City }
        internal enum Metric { Cups, Wins, WinRate }

        internal readonly struct Row
        {
            public readonly string Rank, Cups, Wins, Played, WinRate;
            public Row(string rank, string cups, string wins, string played, string winRate)
            {
                Rank = rank; Cups = cups; Wins = wins; Played = played; WinRate = winRate;
            }
        }

        internal static string ScopeLabel(Scope scope, bool rtl)
        {
            switch (scope)
            {
                case Scope.Country: return rtl ? "کشور" : "Country";
                case Scope.Province: return rtl ? "استان" : "Province";
                case Scope.City: return rtl ? "شهر" : "City";
                default: return "—";
            }
        }

        internal static string MetricLabel(Metric metric, bool rtl)
        {
            switch (metric)
            {
                case Metric.Cups: return rtl ? "کاپ" : "Cups";
                case Metric.Wins: return rtl ? "برد" : "Wins";
                case Metric.WinRate: return rtl ? "درصد برد" : "Win rate";
                default: return "—";
            }
        }

        internal static string Unavailable(bool rtl) =>
            rtl ? "دادهٔ تأییدشده در دسترس نیست" : "Verified data is unavailable";

        internal static Row ForRow(bool currentAuthorizedSample, int? rank, int? cups, int? wins,
            int? played, decimal? winPercent, bool rtl)
        {
            if (!currentAuthorizedSample || !rank.HasValue || rank <= 0 || !cups.HasValue || cups < 0 ||
                !wins.HasValue || wins < 0 || !played.HasValue || played < wins ||
                (played == 0 ? winPercent.HasValue :
                    !winPercent.HasValue || winPercent < 0m || winPercent > 100m))
                return new Row("—", "—", "—", "—", "—");

            // Percent is the server's value; display rounding is the only
            // transformation. No client result can create leaderboard points.
            var rate = winPercent.HasValue
                ? Localize(winPercent.Value.ToString("0.0", CultureInfo.InvariantCulture), rtl) +
                    (rtl ? "٪" : "%")
                : "—";
            return new Row(ProfileHudText.StatNumber(rank.Value, rtl), ProfileHudText.StatNumber(cups.Value, rtl),
                ProfileHudText.StatNumber(wins.Value, rtl), ProfileHudText.StatNumber(played.Value, rtl), rate);
        }

        private static string Localize(string value, bool rtl)
        {
            if (!rtl) return value;
            var buffer = value.ToCharArray();
            for (var i = 0; i < buffer.Length; i++)
            {
                if (buffer[i] >= '0' && buffer[i] <= '9') buffer[i] = (char)('۰' + buffer[i] - '0');
                else if (buffer[i] == '.') buffer[i] = '٫';
            }
            return new string(buffer);
        }
    }
}
