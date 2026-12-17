using System;
using System.Collections.Generic;
using System.Globalization;

namespace Hokmnameh.Unity
{
    // Keep untrusted profile values from indexing an invalid avatar or crashing the HUD.
    public static class StarterAvatarId
    {
        public static IReadOnlyList<int> Bundled { get; } =
            Array.AsReadOnly(new[] { 1, 2, 3, 4, 5, 6, 7, 8 });

        public static string Id(int choice)
        {
            if (choice < 1 || choice > 8) throw new ArgumentOutOfRangeException(nameof(choice));
            return "avatar-" + choice.ToString("D2", CultureInfo.InvariantCulture);
        }

        public static bool Includes(IReadOnlyList<int> options, int current)
        {
            foreach (int choice in options)
                if (choice == current) return true;
            return false;
        }

        public static int Move(IReadOnlyList<int> options, int current, bool forward)
        {
            if (options.Count == 0) return current;
            int index = -1;
            for (int i = 0; i < options.Count; i++)
                if (options[i] == current) { index = i; break; }
            if (index < 0) return options[forward ? 0 : options.Count - 1];
            return options[(index + (forward ? 1 : -1) + options.Count) % options.Count];
        }

        public static int ParseOrDefault(string value)
        {
            if (value != null && value.StartsWith("avatar-", StringComparison.Ordinal) &&
                int.TryParse(value.Substring(7), out var number) && number >= 1 && number <= 8)
                return number;
            return 1;
        }
    }
}
