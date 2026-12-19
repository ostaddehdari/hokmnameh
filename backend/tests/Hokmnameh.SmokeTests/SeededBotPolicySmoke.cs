using System.Diagnostics;
using Hokmnameh.Core;

internal static class SeededBotPolicySmoke
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Bot policy: " + detail);
    }

    internal static void Run()
    {
        int decisions = 0;
        double maxMs = 0;
        for (int fixture = 0; fixture < 16; fixture++)
        {
            int f = fixture;
            var id = Guid.Parse($"00000000-0000-4000-8000-{f:X12}");
            byte[] seed = Enumerable.Range(0,32).Select(i => (byte)(i * 13 + f * 17)).ToArray();
            byte[] nonce = Enumerable.Range(0,16).Select(i => (byte)(i * 7 + f)).ToArray();
            foreach (int level in new[] { HokmBot.Beginner, HokmBot.Intermediate, HokmBot.Hard })
            {
                var first = Round(id, seed, nonce, f, level, ref decisions, ref maxMs);
                var again = Round(id, seed, nonce, f, level, ref decisions, ref maxMs);
                Require(first.SequenceEqual(again), "seeded trace varies across identical rounds");
            }
        }
        Require(decisions >= 16 * 3 * 2 * 28, "full-round coverage");
        // Each bounded policy has a very small fixed hand/deck search. A generous
        // wall-clock ceiling catches stalls, not minor shared-runner scheduling noise.
        Require(maxMs < 500, "decision exceeded isolated 500ms smoke budget");
        Console.WriteLine($"PASS: S05-W02-T01 16 seeded deals x three difficulty levels x two runs; {decisions} legal decisions, maximum {maxMs:F3}ms");
    }

    private static int[] Round(Guid id, byte[] seed, byte[] nonce, int fixture, int level,
        ref int decisions, ref double maxMs)
    {
        var game = new HokmGame(id);
        using (var deal = E04Shuffle.Create(id, 1, ClassicRules.ImmutableId, seed, nonce, fixture + 1))
            game.StartRound(fixture % 4, deal);
        int trump = HokmBot.PickTrump(game, game.Hakem);
        Require(trump is >= 0 and <= 3 && trump == HokmBot.PickTrump(game.Snapshot(game.Hakem)), "deterministic trump");
        game.ChooseTrump(game.Hakem, trump);
        var trace = new List<int> { trump };
        while (game.Phase == GamePhase.Playing && trace.Count <= 52)
        {
            int seat = game.Turn;
            var view = game.Snapshot(seat);
            int[] before = (int[])view.hand.Clone();
            int[] legal = game.LegalCards(seat);
            long begin = Stopwatch.GetTimestamp();
            int card = HokmBot.ChooseCard(game, seat, level);
            maxMs = Math.Max(maxMs, Stopwatch.GetElapsedTime(begin).TotalMilliseconds);
            decisions++;
            int observationCard = HokmBot.ChooseCard(view, level);
            Require(legal.Contains(card) && legal.Contains(observationCard), "illegal card");
            Require(observationCard == HokmBot.ChooseCard(view, level) &&
                before.SequenceEqual(view.hand), "snapshot policy mutated observation or is nondeterministic");
            trace.Add(seat * 52 + card);
            game.Play(seat, card);
        }
        Require(game.Phase is GamePhase.Waiting or GamePhase.Finished &&
            game.Tricks.Max() == ClassicRules.TricksToWinRound, "round did not resolve");
        trace.Add(game.Score[0]);
        trace.Add(game.Score[1]);
        return trace.ToArray();
    }
}
