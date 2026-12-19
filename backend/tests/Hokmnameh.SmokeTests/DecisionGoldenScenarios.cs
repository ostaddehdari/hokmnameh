using Hokmnameh.Core;

namespace Hokmnameh.Api;

// Synthetic replay and ex-ante invariant fixtures. Every case has a fixed
// hand/public history or a deterministic, isolated fixture E-04 transcript.
internal static class DecisionGoldenScenarios
{
    internal static int Run()
    {
        int scenarios = 0;
        void Case(string name, Action fixture)
        {
            fixture();
            scenarios++;
            Console.WriteLine("PASS: AI-01 " + name);
        }

        int[] mixed = [0, 1, 13, 14, 15, 16, 26, 27, 28, 29, 39, 40, 41];
        int[] voidSpades = [13, 14, 15, 16, 17, 26, 27, 28, 29, 39, 40, 41, 42];
        var lead = Card(0, mixed, mixed, [], 0);
        var follow = Card(1, mixed, [0, 1], [new(0, 12)], 0);
        var afterTrick = Card(1, [0, 2, 5, 6, 13, 14, 26, 27, 39, 40, 41, 42],
            [0, 2, 5, 6, 13, 14, 26, 27, 39, 40, 41, 42], [new(0, 1), new(1, 11), new(2, 3), new(3, 4)], 2);
        var trump = Trump(0, [0, 1, 12, 14, 27], 0);

        Case("01 open lead", () => AcceptCard(lead, mixed));
        Case("02 must follow", () => AcceptCard(follow, [0, 1]));
        Case("03 void can discard or cut", () =>
            AcceptCard(Card(1, voidSpades, voidSpades, [new(0, 12)], 39), voidSpades));
        Case("04 partner currently winning", () =>
            AcceptCard(Card(2, mixed, [0, 1], [new(0, 12), new(1, 5)], 1), [0, 1]));
        Case("05 opponent currently winning", () =>
            AcceptCard(Card(2, mixed, [0, 1], [new(0, 5), new(1, 12)], 1), [0, 1]));
        Case("06 partner already cut the lead", () =>
            AcceptCard(Card(3, voidSpades, voidSpades, [new(0, 12), new(1, 43), new(2, 6)], 40), voidSpades));
        Case("07 forced follow has zero regret", () =>
        {
            int[] hand = [0, 13, 14, 15, 16, 17, 26, 27, 28, 29, 39, 40, 41];
            var report = AcceptCard(Card(1, hand, [0], [new(0, 12)], 0), [0]);
            Require(report.EstimatedRegret == 0 && report.RegretLower == 0 && report.RegretUpper == 0);
        });
        Case("08 synthetic uncertainty is repeatable and hand order independent", () =>
        {
            var a = AcceptCard(follow, [0, 1]);
            var b = AcceptCard(follow with
            {
                Observation = follow.Observation with { Hand = mixed.Reverse().ToArray() }
            }, [0, 1]);
            Require(a.Options.SequenceEqual(b.Options) && a.EstimatedRegret == b.EstimatedRegret &&
                a.RegretLower == b.RegretLower && a.RegretUpper == b.RegretUpper);
        });
        Case("09 new lead follows the publicly known trick winner", () =>
            AcceptCard(afterTrick, afterTrick.Observation.Hand));
        Case("10 reject decision before actor turn", () => RejectCard(follow with
        {
            Observation = follow.Observation with { Seat = 2 }
        }));
        Case("11 reject duplicate held card", () => RejectCard(lead with
        {
            Observation = lead.Observation with { Hand = [0, 0, .. mixed.Skip(2)] }
        }));
        Case("12 reject already revealed card in hand", () => RejectCard(follow with
        {
            Observation = follow.Observation with { Hand = [12, .. mixed.Skip(1)] }
        }));
        Case("13 reject a suggested illegal discard", () => RejectCard(follow with { ChosenValue = 13 }));
        Case("14 reject repeated revealed card", () => RejectCard(Card(2, mixed, [0, 1], [new(0, 12), new(1, 12)], 0)));
        Case("15 reject own hand inconsistent with a prior observed void", () =>
        {
            int[] hand = [0, 2, 5, 6, 14, 26, 27, 39, 40, 41, 42, 44];
            RejectCard(Card(1, hand, hand, [new(0, 1), new(1, 43), new(2, 3), new(3, 4)], 2));
        });
        Case("16 trump selection with five cards at seat zero", () => AcceptTrump(trump));
        Case("17 trump selection with five cards at seat one", () => AcceptTrump(Trump(1, [13, 17, 24, 2, 40], 1)));
        Case("18 trump selection with five cards at seat two", () => AcceptTrump(Trump(2, [26, 29, 34, 3, 15], 2)));
        Case("19 trump selection with five cards at seat three", () => AcceptTrump(Trump(3, [39, 43, 48, 4, 17], 3)));
        Case("20 reject trump choice by another seat", () => RejectTrump(trump with
        {
            Observation = trump.Observation with { Seat = 1 }
        }));
        Case("21 reject cards dealt after trump selection", () => RejectTrump(trump with
        {
            Observation = trump.Observation with { Hand = [0, 1, 12, 14, 27, 28] }
        }));
        Case("22 reject duplicate card in the initial packet", () => RejectTrump(trump with
        {
            Observation = trump.Observation with { Hand = [0, 1, 12, 14, 14] }
        }));
        Case("23 reject future trump and played cards in a pre-choice view", () => RejectTrump(trump with
        {
            Observation = trump.Observation with { Trump = 0, EarlierRoundPlays = [new(0, 12)] }
        }));
        Case("24 active match cannot expose an observation", () =>
        {
            using var bundle = Replay(terminal: false, new());
            try { MatchReplay.ObserveFinishedMatch(bundle, 0); }
            catch (GameRuleException) { return; }
            throw new InvalidOperationException("Active decision replay returned a report");
        });
        Case("25 finished replay excludes automatic choices and future information", () =>
        {
            var expected = new List<ReviewedDecisionV2>();
            using var bundle = Replay(terminal: true, expected);
            var actual = MatchReplay.ObserveFinishedMatch(bundle, 0);
            Require(actual.Count > 1 && actual.Count == expected.Count &&
                bundle.Events.Any(e => e.ActorSeat == 0 && e.Kind == "card-auto-played") &&
                actual.Any(e => e.Observation.Kind == DecisionKindV1.PlayCard &&
                    e.Observation.EarlierRoundPlays.Count > 0));
            for (int i = 0; i < actual.Count; i++)
            {
                var a = actual[i];
                var b = expected[i];
                var metadata = a.Observation with { Hand = b.Observation.Hand, LegalChoices = b.Observation.LegalChoices,
                    EarlierRoundPlays = b.Observation.EarlierRoundPlays };
                Require(a.ChosenValue == b.ChosenValue && metadata == b.Observation &&
                    a.Observation.Hand.SequenceEqual(b.Observation.Hand) &&
                    a.Observation.LegalChoices.SequenceEqual(b.Observation.LegalChoices) &&
                    a.Observation.EarlierRoundPlays.SequenceEqual(b.Observation.EarlierRoundPlays));
            }
        });
        Case("26 known synthetic perturbations, no false certainty", () =>
        {
            var own=new PairedWinChanges();var partner=new PairedWinChanges();
            for(int i=0;i<128;i++)
            {
                own.Add(false,i<32);
                partner.Add(true,i>=32);
            }
            var evidence=PairedWinChanges.Evidence(64,128,own,partner);
            Require(evidence.HiddenDealVariation.Estimate==0.5&&evidence.HiddenDealVariation.Upper==0.5&&
                evidence.HiddenDealVariation.Lower<0.5&&evidence.OwnContinuationDelta.Estimate==0.25&&
                evidence.PartnerContinuationDelta.Estimate==-0.25&&
                evidence.OwnContinuationDelta.Lower<0.25&&evidence.OwnContinuationDelta.Upper>0.25&&
                evidence.PartnerContinuationDelta.Lower< -0.25&&evidence.PartnerContinuationDelta.Upper> -0.25);
            var extremes=PairedWinChanges.Evidence(128,128,default,default);
            Require(extremes.HiddenDealVariation.Estimate==0&&extremes.HiddenDealVariation.Upper>0&&
                extremes.OwnContinuationDelta.Lower<0&&extremes.OwnContinuationDelta.Upper>0);
            bool invalid=false;
            try{_ = PairedWinChanges.Evidence(0,0,default,default);}catch(ArgumentOutOfRangeException){invalid=true;}
            Require(invalid);
        });
        Case("27 ex-ante option invariance and explicit interpretation metadata", () =>
        {
            var first=DecisionQualityReport.Evaluate(follow)??throw new InvalidOperationException("missing fixture report");
            var second=DecisionQualityReport.Evaluate(follow with {ChosenValue=1},includeCoach:true)
                ??throw new InvalidOperationException("missing counterfactual choice report");
            Require(first.Options.Select(o=>o.WinRate).SequenceEqual(second.Options.Select(o=>o.WinRate))&&
                first.Options.Select(o=>o.Best).SequenceEqual(second.Options.Select(o=>o.Best)));
            var match=new DecisionQualityMatchReport(DecisionQualityReport.Version,1,1,1,[first]);
            var json=System.Text.Json.JsonSerializer.Serialize(match,new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            using var document=System.Text.Json.JsonDocument.Parse(json);
            var root=document.RootElement;
            Require(root.GetProperty("uncertaintyScope").GetString()=="simulation-sampling-only"&&
                root.GetProperty("sensitivityMeaning").GetString()=="separate-model-perturbations-not-causal-attribution"&&
                !root.GetProperty("usesFinalOutcomeAsDecisionEvidence").GetBoolean());
        });
        return scenarios;
    }

    private static ReviewedDecisionV2 Card(int seat, int[] hand, int[] legal,
        PublicDecisionPlayV2[] history, int choice) =>
        new(new(2 + history.Length, seat, 1, 0, DecisionKindV1.PlayCard, 3, 0, 0, hand, legal, history), choice);

    private static ReviewedDecisionV2 Trump(int seat, int[] hand, int choice) =>
        new(new(6, seat, 7, seat, DecisionKindV1.SelectTrump, null, 6, 6, hand, [0, 1, 2, 3], []), choice);

    private static CardDecisionBaselineResult AcceptCard(ReviewedDecisionV2 decision, IReadOnlyList<int> legal)
    {
        var result = CardDecisionBaseline.Evaluate(decision) ?? throw new InvalidOperationException("Valid card fixture rejected");
        Require(result.Samples == 128 && result.Model == CardDecisionBaseline.Version &&
            result.Options.Select(o => o.Card).SequenceEqual(legal.Order()) &&
            result.ChosenCard == decision.ChosenValue && legal.Contains(result.BestCard) &&
            result.Options.All(o => Interval(o.Estimate, o.Lower, o.Upper)) &&
            Interval(result.EstimatedRegret, result.RegretLower, result.RegretUpper));
        return result;
    }

    private static void AcceptTrump(ReviewedDecisionV2 decision)
    {
        var result = TrumpDecisionBaseline.Evaluate(decision) ?? throw new InvalidOperationException("Valid trump fixture rejected");
        Require(result.Samples == 128 && result.Model == TrumpDecisionBaseline.Version &&
            result.Options.Select(o => o.Trump).SequenceEqual(Enumerable.Range(0, 4)) &&
            result.ChosenTrump == decision.ChosenValue && result.BestTrump is >= 0 and <= 3 &&
            result.Options.All(o => Interval(o.Estimate, o.Lower, o.Upper)));
    }

    private static void RejectCard(ReviewedDecisionV2 decision) => Require(CardDecisionBaseline.Evaluate(decision) == null);
    private static void RejectTrump(ReviewedDecisionV2 decision) => Require(TrumpDecisionBaseline.Evaluate(decision) == null);
    private static bool Interval(double estimate, double lower, double upper) =>
        0 <= lower && lower <= estimate + 1e-12 && estimate <= upper + 1e-12 && upper <= 1;
    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("AI-01 golden invariant failed");
    }

    internal static ReplayBundleV1 Replay(bool terminal, List<ReviewedDecisionV2> expected, Guid? fixtureMatch = null, DateTimeOffset? fixtureAt = null)
    {
        var id = fixtureMatch ?? Guid.Parse("51100100-0000-0000-0000-000000000001");
        var at = fixtureAt ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var game = new HokmGame(id);
        var events = new List<MatchEventV1>();
        var proofs = new List<ReplayRoundSecretV1>();
        int ownChooses = 0;
        void Add(int seat, string kind, int value)
        {
            int sequence = events.Count + 1;
            events.Add(new(sequence, new Guid(sequence, 0, 0, new byte[8]), seat, ClassicRules.ImmutableId,
                at.AddSeconds(sequence), sequence, kind, value));
        }
        void Expect(DecisionKindV1 kind, int value, IReadOnlyList<PublicDecisionPlayV2> history)
        {
            var snapshot = game.Snapshot(0);
            expected.Add(new(new(events.Count, 0, snapshot.round, snapshot.hakem, kind,
                kind == DecisionKindV1.SelectTrump ? null : snapshot.trump,
                snapshot.matchPoints[0], snapshot.matchPoints[1], snapshot.hand,
                kind == DecisionKindV1.SelectTrump ? [0, 1, 2, 3] : game.LegalCards(0), history.ToArray()), value));
        }
        while (game.Phase != GamePhase.Finished)
        {
            int round = game.Round + 1;
            var seed = Enumerable.Range(1, 32).Select(x => (byte)(round + x)).ToArray();
            var nonce = new byte[16];
            using var shuffle = E04Shuffle.Create(id, (ulong)round, ClassicRules.ImmutableId, seed, nonce);
            proofs.Add(new(round, shuffle.Seed.ToArray(), shuffle.Nonce.ToArray(), shuffle.CommitmentHex,
                shuffle.CutIndex, E04Shuffle.AlgorithmId));
            int hakem = game.Hakem;
            game.StartRound(hakem, shuffle);
            Add(-1, "round-started", round);
            int trump = HokmBot.PickTrump(game.Snapshot(hakem));
            var publicHistory = new List<PublicDecisionPlayV2>();
            if (hakem == 0) Expect(DecisionKindV1.SelectTrump, trump, publicHistory);
            Add(hakem, "trump-selected", trump);
            game.ChooseTrump(hakem, trump);
            if (!terminal) break;
            while (game.Phase == GamePhase.Playing)
            {
                int seat = game.Turn;
                int card = game.LegalCards(seat).Min();
                bool automatic = seat != 0 || ownChooses++ % 2 == 0;
                if (!automatic) Expect(DecisionKindV1.PlayCard, card, publicHistory);
                Add(seat, automatic ? "card-auto-played" : "card-played", card);
                game.Play(seat, card);
                publicHistory.Add(new(seat, card));
            }
            Add(-1, "round-closed", round);
        }
        return new ReplayBundleV1(id, ClassicRules.ImmutableId, events.Count, events, proofs);
    }
}
