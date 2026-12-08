using System;
using System.Globalization;

namespace Hokmnameh.Unity
{
    // Display strings only; XP, reputation and nickname remain independent data streams.
    public static class ProfileHudText
    {
        public static string Nickname(string value, bool rtl) =>
            string.IsNullOrWhiteSpace(value) ? (rtl ? "مهمان" : "Guest") : value;

        // Shorten only the visible label; retain the complete stored nickname
        // for edit and the tooltip. Text-element boundaries keep composed
        // characters together. The renderer owns shaping and direction.
        public static string FitNickname(string value, bool rtl, Func<string, bool> fits)
        {
            var full = Nickname(value, rtl);
            if (fits(full)) return full;
            const string ellipsis = "…";
            if (!fits(ellipsis)) return "";
            int[] elements = StringInfo.ParseCombiningCharacters(full);
            for (int i = elements.Length-1; i > 0; i--)
            {
                var shortened = full.Substring(0, elements[i]) + ellipsis;
                if (fits(shortened)) return shortened;
            }
            return ellipsis;
        }

        public static string Level(int value, bool rtl) =>
            (rtl ? "سطح " : "Lv ") + System.Math.Max(1, value);

        public static string Reputation(int value, bool rtl) =>
            (rtl ? "اعتبار " : "Rep ") + System.Math.Max(0, value);
    }
}
