using Hokmnameh.Core;
using Hokmnameh.Unity;

internal static class PracticeDifficultyPresentationSmoke
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Difficulty presentation: " + detail);
    }
    internal static void Run()
    {
        var names = PracticeDifficultyPresentation.ToolbarLabels();
        Require(names.SequenceEqual(new[] { "Beginner", "Intermediate", "Hard" }), "picker order");
        names[0] = "tampered";
        Require(PracticeDifficultyPresentation.ToolbarLabels()[0] == "Beginner", "immutable picker");
        Require(PracticeDifficultyPresentation.Clamp(-1) == HokmBot.Beginner &&
            PracticeDifficultyPresentation.Clamp(9) == HokmBot.Hard, "bounded picker");
        string[] keys = { "beginner", "intermediate", "hard" };
        foreach (bool online in new[] { false, true })
            for (int level = HokmBot.Beginner; level <= HokmBot.Hard; level++)
                Require(PracticeDifficultyPresentation.TryPractice(online, level, out var text, out var parts) &&
                    parts.SequenceEqual(new[] { online ? "online" : "offline", keys[level] }) &&
                    text.EndsWith(PracticeDifficultyPresentation.ToolbarLabels()[level], StringComparison.Ordinal) &&
                    PracticeDifficultyPresentation.Clamp(level) == level, "accepted level and atlas label");
        Require(!PracticeDifficultyPresentation.TryPractice(true, 3, out _, out _) &&
            !PracticeDifficultyPresentation.TryPractice(false, -1, out _, out _), "invalid level not shown");
        Require(PracticeDifficultyPresentation.LanReplacementDifficulty == HokmBot.Intermediate, "fixed LAN policy");
        for (int seat = 1; seat <= 3; seat++)
            Require(PracticeDifficultyPresentation.TryLanReplacement(seat,out var text,out var parts) &&
                text.Contains("Intermediate", StringComparison.Ordinal) &&
                parts.SequenceEqual(new[] { "seat", "n" + (seat+1), "lan-replacement", keys[PracticeDifficultyPresentation.LanReplacementDifficulty] }),
                "one-based seat and actual replacement level");
        Require(!PracticeDifficultyPresentation.TryLanReplacement(0,out _,out _) &&
            !PracticeDifficultyPresentation.TryLanReplacement(4,out _,out _), "invalid replacement seat not shown");
        Console.WriteLine("PASS: S05-W02-T03 pregame three-level picker, accepted practice labels and LAN replacement policy parity");
    }
}
