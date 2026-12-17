using System;
using System.Globalization;
using Hokmnameh.Core;

namespace Hokmnameh.Unity
{
    // One policy for both the visible level badges and the LAN host's replacement.
    internal static class PracticeDifficultyPresentation
    {
        internal const int LanReplacementDifficulty = HokmBot.Intermediate;
        private static readonly string[] Names = { "Beginner", "Intermediate", "Hard" };
        private static readonly string[] Keys = { "beginner", "intermediate", "hard" };

        internal static int Clamp(int level) =>
            level < HokmBot.Beginner ? HokmBot.Beginner : level > HokmBot.Hard ? HokmBot.Hard : level;

        internal static string[] ToolbarLabels() => (string[])Names.Clone();

        internal static bool TryPractice(bool online, int level, out string text, out string[] labels)
        {
            text = "";
            labels = Array.Empty<string>();
            if (level < HokmBot.Beginner || level > HokmBot.Hard) return false;
            text = (online ? "Online practice: " : "Offline practice: ") + Names[level];
            labels = new[] { online ? "online" : "offline", Keys[level] };
            return true;
        }

        internal static bool TryLanReplacement(int seat, out string text, out string[] labels)
        {
            text = "";
            labels = Array.Empty<string>();
            if (seat < 1 || seat > 3) return false;
            string display = (seat + 1).ToString(CultureInfo.InvariantCulture);
            text = "Table seat " + display + ": replacement bot (" + Names[LanReplacementDifficulty] + ")";
            labels = new[] { "seat", "n" + display, "lan-replacement", Keys[LanReplacementDifficulty] };
            return true;
        }
    }
}
