namespace Hokmnameh.Unity
{
    // Display strings only; XP, reputation and nickname remain independent data streams.
    public static class ProfileHudText
    {
        public static string Nickname(string value, bool rtl) =>
            string.IsNullOrWhiteSpace(value) ? (rtl ? "مهمان" : "Guest") : value;

        public static string Level(int value, bool rtl) =>
            (rtl ? "سطح " : "Lv ") + System.Math.Max(1, value);

        public static string Reputation(int value, bool rtl) =>
            (rtl ? "اعتبار " : "Rep ") + System.Math.Max(0, value);
    }
}
