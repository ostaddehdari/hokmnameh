using System;

namespace Hokmnameh.Unity
{
    // Keep untrusted profile values from indexing an invalid avatar or crashing the HUD.
    public static class StarterAvatarId
    {
        public static int ParseOrDefault(string value)
        {
            if (value != null && value.StartsWith("avatar-", StringComparison.Ordinal) &&
                int.TryParse(value.Substring(7), out var number) && number >= 1 && number <= 8)
                return number;
            return 1;
        }
    }
}
