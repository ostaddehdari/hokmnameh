using System.Text.Json;
using Hokmnameh.Core;

internal static class BotObservationIsolationSmoke
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Bot observation isolation: " + detail);
    }
    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true };

    internal static void Run()
    {
        int later = 0, checkedDecisions = 0;
        for (int fixture = 0; fixture < 24; fixture++)
        {
            var id = Guid.Parse($"00000000-0000-4000-9000-{fixture:X12}");
            byte[] seed = Enumerable.Range(0,32).Select(i => (byte)(i * 19 + fixture * 29)).ToArray();
            byte[] nonce = Enumerable.Range(0,16).Select(i => (byte)(i * 11 + fixture)).ToArray();
            using var original = E04Shuffle.Create(id, 1, ClassicRules.ImmutableId, seed, nonce, fixture+1);
            // Counterfactual only: two opponents trade hidden cards in the
            // first deal packet. Keep metadata fixed to isolate dependence on
            // hidden hands. This constructed deck is never persisted, published
            // or treated as an authentic shuffle proof.
            int[] swapped = (int[])original.Deck.Clone();
            (swapped[5], swapped[10]) = (swapped[10], swapped[5]);
            using var alternate = new E04Round(swapped, original.CommitmentHex, original.CutIndex,
                id, 1, seed, nonce);
            var first = new HokmGame(id);
            var second = new HokmGame(id);
            first.StartRound(0, original);
            second.StartRound(0, alternate);
            Require(!first.CardsInHandForAuthority(3).SequenceEqual(second.CardsInHandForAuthority(3)) &&
                !first.CardsInHandForAuthority(2).SequenceEqual(second.CardsInHandForAuthority(2)),
                "counterfactual actually differs in hidden cards");
            Require(JsonSerializer.Serialize(first.Snapshot(0), Options) ==
                JsonSerializer.Serialize(second.Snapshot(0), Options), "same preliminary legal observation");
            int trump = HokmBot.PickTrump(first,0);
            Require(trump == HokmBot.PickTrump(second,0), "trump unchanged by hidden deal");
            first.ChooseTrump(0,trump);
            second.ChooseTrump(0,trump);

            void Compare()
            {
                Require(first.Turn == 0 && second.Turn == 0, "observer's turn");
                Require(JsonSerializer.Serialize(first.Snapshot(0), Options) ==
                    JsonSerializer.Serialize(second.Snapshot(0), Options) &&
                    first.PublicPlayedMask() == second.PublicPlayedMask(), "same private and public knowledge");
                foreach (int level in new[] { HokmBot.Beginner, HokmBot.Intermediate, HokmBot.Hard })
                {
                    var card = HokmBot.ChooseCard(first,0,level);
                    Require(card == HokmBot.ChooseCard(second,0,level) &&
                        first.LegalCards(0).Contains(card) && second.LegalCards(0).Contains(card),
                        "hidden deal changed legal bot decision");
                    checkedDecisions++;
                }
            }

            Compare();
            // Advance both authorities with a common legal public action
            // sequence. Hidden swapped cards remain unplayed by construction.
            for (int step = 0; step < 12 && first.Phase == GamePhase.Playing && second.Phase == GamePhase.Playing; step++)
            {
                if (first.Turn != second.Turn) throw new InvalidOperationException("Public turn diverged");
                int seat = first.Turn;
                var shared = first.LegalCards(seat).Intersect(second.LegalCards(seat))
                    .Where(card => card != swapped[5] && card != swapped[10]).OrderBy(card => card).ToArray();
                if (shared.Length == 0) break;
                first.Play(seat, shared[0]);
                second.Play(seat, shared[0]);
                if (step >= 3 && first.Turn == 0 && first.Phase == GamePhase.Playing)
                {
                    Require(first.PublicPlayedMask() != 0, "nonempty public history");
                    Require(!first.CardsInHandForAuthority(3).SequenceEqual(second.CardsInHandForAuthority(3)),
                        "opponent hidden difference remains");
                    Compare();
                    later++;
                    break;
                }
            }
        }
        Require(later >= 12 && checkedDecisions >= 108, "counterfactual public-history coverage");
        Console.WriteLine($"PASS: S05-W02-T02 24 hidden-deal counterfactuals; {later} after shared public plays; {checkedDecisions} invariant legal bot choices");
    }
}
