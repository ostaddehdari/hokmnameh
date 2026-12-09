using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace Hokmnameh.Core
{
    // One rules engine shared by ASP.NET match workers and Android LAN-hosted Unity games.
    // All card values are integers 0..51. Only the match authority owns hidden hands.
    public enum GamePhase { Waiting = 0, ChoosingTrump = 1, Playing = 2, Finished = 3, DealingSecond = 4, DealingFinal = 5 }
    public enum Suit { Spades = 0, Hearts = 1, Diamonds = 2, Clubs = 3 }

    [Serializable]
    public sealed class CardPlayed
    {
        public int seat;
        public int card;
        public CardPlayed() { }
        public CardPlayed(int seat, int card) { this.seat = seat; this.card = card; }
    }

    [Serializable]
    public sealed class GameSnapshot
    {
        public int phase;
        public int yourSeat;
        public int hakem;
        public int turn;
        public int trump = -1;
        public int round;
        public int[] hand = new int[0];
        public int[] handCounts = new int[4];
        public int[] tricksWon = new int[2];
        public int[] matchPoints = new int[2];
        public CardPlayed[] trick = new CardPlayed[0];
        public CardPlayed[] lastTrick = new CardPlayed[0];
        // Public follow-suit observations for this round: bit (1 << suit) means
        // this seat visibly failed to follow that suit in an earlier trick.
        public int[] observedVoidSuits = new int[4];
        public int lastTrickWinner = -1;
        public int winnerTeam = -1;
        public int ledSuit = -1;
        public string ruleset = ClassicRules.ImmutableId;
        public string shuffleAlgorithmId = E04Shuffle.AlgorithmId;
        public string shuffleCommitment = "";
        public int cutIndex;
        public string dealPlanVersion = E04DealPlan.Version;
        public int dealCursor;
    }

    public sealed class GameRuleException : Exception
    {
        public GameRuleException(string message) : base(message) { }
    }

    public static class ClassicRules
    {
        public const string ImmutableId = "iranian-hokm-classic-v1";
        public const int PreliminaryCardsPerSeat = 5;
        public const int CardsPerSeat = 13;
        public const int TricksToWinRound = 7;
        public const int MatchTargetPoints = 7;

        public static int RoundPoints(int winningTeam, int hakemTeam, int losingTeamTricks)
        {
            if (winningTeam < 0 || winningTeam > 1) throw new ArgumentOutOfRangeException("winningTeam");
            if (hakemTeam < 0 || hakemTeam > 1) throw new ArgumentOutOfRangeException("hakemTeam");
            if (losingTeamTricks < 0 || losingTeamTricks > 6) throw new ArgumentOutOfRangeException("losingTeamTricks");
            if (losingTeamTricks != 0) return 1;
            return winningTeam == hakemTeam ? 2 : 3;
        }

        public static int NextHakem(int currentHakem, int winningTeam)
        {
            if (currentHakem < 0 || currentHakem > 3) throw new ArgumentOutOfRangeException("currentHakem");
            if (winningTeam < 0 || winningTeam > 1) throw new ArgumentOutOfRangeException("winningTeam");
            return currentHakem % 2 == winningTeam ? currentHakem : (currentHakem + 1) % 4;
        }

        public static int[] LegalCards(IList<int> hand, int ledSuit)
        {
            if (hand == null) throw new ArgumentNullException("hand");
            if (ledSuit < -1 || ledSuit > 3) throw new ArgumentOutOfRangeException("ledSuit");
            var all = new List<int>();
            var follow = new List<int>();
            foreach (var card in hand)
            {
                if (card < 0 || card >= 52) throw new ArgumentOutOfRangeException("hand");
                all.Add(card);
                if (ledSuit >= 0 && HokmGame.SuitOf(card) == ledSuit) follow.Add(card);
            }
            return follow.Count > 0 ? follow.ToArray() : all.ToArray();
        }
    }

    public sealed class HokmGame
    {
        private readonly List<int>[] hands = { new List<int>(), new List<int>(), new List<int>(), new List<int>() };
        private readonly List<CardPlayed> trick = new List<CardPlayed>();
        private readonly List<CardPlayed> lastTrick = new List<CardPlayed>();
        private readonly Queue<int> undealt = new Queue<int>();
        private readonly int[] tricksWon = { 0, 0 };
        private readonly int[] points = { 0, 0 };
        private readonly HashSet<int> played = new HashSet<int>();
        private readonly int[] observedVoidSuits = new int[4];
        private readonly Guid matchId;
        public string ShuffleCommitment { get; private set; } = "";
        public string ShuffleAlgorithmId { get { return E04Shuffle.AlgorithmId; } }
        public int CutIndex { get; private set; }
        private readonly List<int> dealCursors = new List<int>();
        public int[] DealCursors { get { return dealCursors.ToArray(); } }
        public HokmGame() : this(Guid.NewGuid()) { }
        public HokmGame(Guid matchId)
        {
            if (matchId == Guid.Empty) throw new ArgumentException("Match ID required", "matchId");
            this.matchId = matchId;
        }
        public GamePhase Phase { get; private set; } = GamePhase.Waiting;
        public int Hakem { get; private set; }
        public int Turn { get; private set; }
        public int Trump { get; private set; } = -1;
        public int Round { get; private set; }
        public int WinnerTeam { get; private set; } = -1;
        public int LastTrickWinner { get; private set; } = -1;
        public int[] Score { get { return (int[])points.Clone(); } }
        public int[] Tricks { get { return (int[])tricksWon.Clone(); } }
        public int CurrentTrickCount { get { return trick.Count; } }
        public static int SuitOf(int card) { return card / 13; }
        public static int RankOf(int card) { return (card % 13) + 2; }
        public static int TeamOf(int seat) { return seat % 2; }

        public void StartRound(int hakem)
        {
            using (var shuffle = E04Shuffle.CreateRandom(matchId, (ulong)(Round + 1), ClassicRules.ImmutableId))
                StartRound(hakem, shuffle);
        }

        // Authority may persist the sealed proof and event before calling this overload.
        public void StartRound(int hakem, E04Round shuffle)
        {
            if (hakem < 0 || hakem > 3) throw new ArgumentOutOfRangeException("hakem");
            if (Phase != GamePhase.Waiting) throw new GameRuleException("Round already active");
            if (Phase == GamePhase.Finished) throw new GameRuleException("Match finished");
            if (shuffle == null || shuffle.MatchId != matchId || shuffle.RoundNumber != (ulong)(Round + 1) ||
                shuffle.Deck.Length != 52 || shuffle.Seed.Length != 32 || shuffle.Nonce.Length != 16)
                throw new GameRuleException("Prepared E04 round does not match game context");
            Hakem = hakem; Turn = hakem; Trump = -1; WinnerTeam = -1; LastTrickWinner = -1;
            Round++; trick.Clear(); lastTrick.Clear(); undealt.Clear(); played.Clear();
            dealCursors.Clear();
            tricksWon[0] = tricksWon[1] = 0;
            Array.Clear(observedVoidSuits, 0, observedVoidSuits.Length);
            foreach (var h in hands) h.Clear();
            // The commitment is fixed before any seat receives a card. No seed enters a snapshot.
            ShuffleCommitment = shuffle.CommitmentHex; CutIndex = shuffle.CutIndex;
            for (int i = 0; i < 52; ++i) undealt.Enqueue(shuffle.Deck[i]);
            DealPacket(E04DealPlan.PacketSize(0));
            dealCursors.Add(E04DealPlan.Cursor(0));
            Phase = GamePhase.ChoosingTrump;
            AssertInvariant();
        }

        public void ChooseTrump(int seat, int suit)
        {
            SelectTrump(seat, suit);
            AdvanceDeal();
            AdvanceDeal();
        }

        // V2 authorities persist each transition separately; V1 can use the atomic wrapper above.
        public void SelectTrump(int seat, int suit)
        {
            if (Phase != GamePhase.ChoosingTrump || seat != Hakem) throw new GameRuleException("Only hakem chooses trump now");
            if (suit < 0 || suit > 3) throw new GameRuleException("Invalid trump suit");
            Trump = suit;
            Phase = GamePhase.DealingSecond;
            AssertInvariant();
        }

        public void AdvanceDeal()
        {
            int stage = Phase == GamePhase.DealingSecond ? 1 : Phase == GamePhase.DealingFinal ? 2 : -1;
            if (stage < 0) throw new GameRuleException("No deal stage pending");
            DealPacket(E04DealPlan.PacketSize(stage));
            dealCursors.Add(E04DealPlan.Cursor(stage));
            Phase = stage == 1 ? GamePhase.DealingFinal : GamePhase.Playing;
            if (Phase == GamePhase.Playing) Turn = Hakem;
            AssertInvariant();
        }

        private void DealPacket(int cardsPerSeat)
        {
            for (int offset = 0; offset < 4; ++offset)
                for (int card = 0; card < cardsPerSeat; ++card)
                    hands[E04DealPlan.Seat(Hakem, offset)].Add(undealt.Dequeue());
        }

        public int[] LegalCards(int seat)
        {
            if (seat < 0 || seat > 3) throw new ArgumentOutOfRangeException("seat");
            if (Phase != GamePhase.Playing) return new int[0];
            return ClassicRules.LegalCards(hands[seat], trick.Count == 0 ? -1 : SuitOf(trick[0].card));
        }

        public void Play(int seat, int card)
        {
            if (Phase != GamePhase.Playing || seat != Turn) throw new GameRuleException("Not your turn");
            if (card < 0 || card >= 52 || !hands[seat].Contains(card)) throw new GameRuleException("Card not held");
            bool legal = false;
            foreach (int c in LegalCards(seat)) if (c == card) legal = true;
            if (!legal) throw new GameRuleException("Must follow led suit");
            hands[seat].Remove(card);
            if (!played.Add(card)) throw new InvalidOperationException("Duplicate played card");
            // This is public information at the moment the card is played.
            // The rules have already proved the seat had no led-suit card.
            if (trick.Count > 0 && SuitOf(card) != SuitOf(trick[0].card))
                observedVoidSuits[seat] |= 1 << SuitOf(trick[0].card);
            trick.Add(new CardPlayed(seat, card));
            if (trick.Count < 4) { Turn = (seat + 1) % 4; AssertInvariant(); return; }
            var winner = DetermineTrickWinner(trick, Trump);
            LastTrickWinner = winner;
            lastTrick.Clear();
            foreach (var move in trick) lastTrick.Add(new CardPlayed(move.seat, move.card));
            trick.Clear();
            tricksWon[TeamOf(winner)]++;
            if (tricksWon[TeamOf(winner)] >= ClassicRules.TricksToWinRound)
            {
                int winningTeam = TeamOf(winner);
                int increment = ClassicRules.RoundPoints(winningTeam, TeamOf(Hakem), tricksWon[1 - winningTeam]);
                points[winningTeam] += increment;
                if (points[winningTeam] >= ClassicRules.MatchTargetPoints) { WinnerTeam = winningTeam; Phase = GamePhase.Finished; }
                else
                {
                    Phase = GamePhase.Waiting;
                    Hakem = ClassicRules.NextHakem(Hakem, winningTeam);
                }
            }
            else Turn = winner;
            AssertInvariant();
        }

        public static int DetermineTrickWinner(IList<CardPlayed> cards, int trump)
        {
            if (cards == null || cards.Count != 4) throw new GameRuleException("Expected four cards");
            int lead = SuitOf(cards[0].card), bestSeat = -1, best = -1;
            var seats = new HashSet<int>();
            foreach (var p in cards)
            {
                if (!seats.Add(p.seat)) throw new GameRuleException("Duplicate seat in trick");
                int power = SuitOf(p.card) == trump ? 100 + RankOf(p.card)
                    : SuitOf(p.card) == lead ? 20 + RankOf(p.card) : 0;
                if (power > best) { best = power; bestSeat = p.seat; }
            }
            return bestSeat;
        }

        public GameSnapshot Snapshot(int seat)
        {
            if (seat < 0 || seat > 3) throw new ArgumentOutOfRangeException("seat");
            var v = new GameSnapshot();
            v.phase = (int)Phase; v.yourSeat = seat; v.hakem = Hakem; v.turn = Turn;
            v.trump = Trump; v.round = Round; v.winnerTeam = WinnerTeam;
            v.shuffleAlgorithmId = ShuffleAlgorithmId;
            v.shuffleCommitment = ShuffleCommitment; v.cutIndex = CutIndex;
            v.dealCursor = dealCursors.Count == 0 ? 0 : dealCursors[dealCursors.Count - 1];
            v.lastTrickWinner = LastTrickWinner;
            v.hand = hands[seat].ToArray();
            for (int i = 0; i < 4; i++) v.handCounts[i] = hands[i].Count;
            v.tricksWon = (int[])tricksWon.Clone(); v.matchPoints = (int[])points.Clone();
            v.trick = trick.ToArray(); v.lastTrick = lastTrick.ToArray();
            v.observedVoidSuits = (int[])observedVoidSuits.Clone();
            v.ledSuit = trick.Count == 0 ? -1 : SuitOf(trick[0].card);
            return v;
        }

        // Only cards already revealed by a play in the current round; no seed, undealt cards or hands.
        internal ulong PublicPlayedMask()
        {
            ulong mask = 0;
            foreach (int card in played) mask |= 1UL << card;
            return mask;
        }

        public int[] CardsInHandForAuthority(int seat) { return hands[seat].ToArray(); }

        public void AssertInvariant()
        {
            var seen = new HashSet<int>();
            int total = 0;
            foreach (var h in hands)
                foreach (var c in h)
                {
                    if (c < 0 || c >= 52 || !seen.Add(c)) throw new InvalidOperationException("Invalid/duplicate hand card");
                    total++;
                }
            foreach (var c in undealt)
            {
                if (!seen.Add(c)) throw new InvalidOperationException("Duplicate undealt card"); total++;
            }
            foreach (var c in played)
            {
                if (!seen.Add(c)) throw new InvalidOperationException("Duplicate played card"); total++;
            }
            if (Phase != GamePhase.Waiting || Round > 0)
                if (total != 52) throw new InvalidOperationException("Cards missing from round");
            if (Round > 0 && Phase is (GamePhase.ChoosingTrump or GamePhase.DealingSecond or GamePhase.DealingFinal or GamePhase.Playing))
            {
                int stage = dealCursors.Count - 1;
                if (stage < 0 || stage > 2 || dealCursors[stage] != E04DealPlan.Cursor(stage) ||
                    undealt.Count != 52 - E04DealPlan.Cursor(stage))
                    throw new InvalidOperationException("E04 deal cursor invariant");
                int expected = stage == 0 ? 5 : stage == 1 ? 9 : 13;
                for (int seat = 0; seat < 4; seat++)
                    if (hands[seat].Count > ClassicRules.CardsPerSeat ||
                        (Phase != GamePhase.Playing || played.Count == 0) && hands[seat].Count != expected)
                        throw new InvalidOperationException("E04 hand count invariant");
            }
        }
    }
}
