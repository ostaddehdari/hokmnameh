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

        // Unloaded and invalid data are absent, not an invented level or score.
        public static bool IsLevelKnown(int? value) => value.HasValue && value.Value >= 1;
        public static bool IsReputationKnown(int? value) => value.HasValue && value.Value >= 0;

        public static string StatLabel(bool level, bool rtl) =>
            level ? (rtl ? "سطح" : "Lv") : (rtl ? "اعتبار" : "Rep");

        public static string StatNumber(int value, bool rtl)
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            var digits = value.ToString(CultureInfo.InvariantCulture);
            if (!rtl) return digits;
            var localized = digits.ToCharArray();
            for (int i = 0; i < localized.Length; i++)
                localized[i] = (char)('۰' + localized[i] - '0');
            return new string(localized);
        }

        public static string Level(int value, bool rtl) =>
            StatLabel(true, rtl) + " " + (IsLevelKnown(value) ? StatNumber(value, rtl) : "—");

        public static string Reputation(int value, bool rtl) =>
            StatLabel(false, rtl) + " " + (IsReputationKnown(value) ? StatNumber(value, rtl) : "—");

        // Atlas renders logical parts from right to left. Reverse digits only
        // here, not in the logical text value or the stored numeric data.
        public static string[] AtlasStatParts(int value, bool level, bool includeLabel = true)
        {
            if (!(level ? IsLevelKnown(value) : IsReputationKnown(value)))
                throw new ArgumentOutOfRangeException(nameof(value));
            var digits = StatNumber(value, false);
            int offset = includeLabel ? 1 : 0;
            var parts = new string[digits.Length + offset];
            if (includeLabel) parts[0] = level ? "level" : "reputation";
            for (int i = 0; i < digits.Length; i++)
                parts[i + offset] = "d" + digits[digits.Length - 1 - i];
            return parts;
        }
    }
}
