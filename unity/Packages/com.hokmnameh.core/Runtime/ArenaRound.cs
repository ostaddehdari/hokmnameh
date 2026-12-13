#nullable enable
using System;
using System.Collections.Generic;

namespace Hokmnameh.Core.Arena
{
    public enum ArenaPhase { ChooseTrump, VetoWindow, ChooseAfterVeto, OpeningWindow, Playing, Finished }
    public enum ArenaActionKind { ChooseTrump, DelegateTrump, VetoTrump, TransferLead, BreakSuit, PlayCard, Pass }
    public enum ArenaActionStatus { Accepted, Replayed, Invalid, Conflict, Stale, Expired, NotAllowed }

    public readonly struct ArenaActionResult
    {
        public ArenaActionStatus Status { get; }
        public int Revision { get; }

        internal ArenaActionResult(ArenaActionStatus status, int revision)
        {
            Status = status;
            Revision = revision;
        }
    }

    public readonly struct ArenaActionReceipt
    {
        public ArenaActionKind Kind { get; }
        public int Seat { get; }
        public int Value { get; }
        public int Revision { get; }
        public bool IsTimeout { get; }

        internal ArenaActionReceipt(ArenaActionKind kind, int seat, int value, int revision, bool timeout)
        {
            Kind = kind;
            Seat = seat;
            Value = value;
            Revision = revision;
            IsTimeout = timeout;
        }
    }

    public readonly struct ArenaCardPlay
    {
        public int Seat { get; }
        public int Card { get; }

        internal ArenaCardPlay(int seat, int card)
        {
            Seat = seat;
            Card = card;
        }
    }

    // Presentation receives copies of one seat's hand and public plays. The local
    // practice authority alone may select which seat it is entitled to project.
    public sealed class ArenaSeatSnapshot
    {
        public ArenaPhase Phase { get; }
        public int Revision { get; }
        public int YourSeat { get; }
        public int Hakem { get; }
        public int ActiveSeat { get; }
        public int Trump { get; }
        public int ProposedTrump { get; }
        public int RejectedTrump { get; }
        public long TurnDeadlineMs { get; }
        public long RemainingMs { get; }
        public int InitialCharges => ArenaRound.InitialCharges;
        public int YourCharges { get; }
        public int[] Hand { get; }
        public int[] LegalCards { get; }
        public int[] BreakSuitCards { get; }
        public ArenaActionKind[] AvailableActions { get; }
        public ArenaCardPlay[] Trick { get; }
        public ArenaCardPlay[] LastTrick { get; }
        public int Team0Tricks { get; }
        public int Team1Tricks { get; }
        public int WinnerTeam { get; }
        public ArenaActionReceipt? LastAction { get; }

        internal ArenaSeatSnapshot(ArenaRound game, int seat, long remaining, int charges,
            int[] hand, int[] legalCards, int[] breakSuitCards, ArenaActionKind[] actions,
            ArenaCardPlay[] trick, ArenaCardPlay[] lastTrick, int team0Tricks, int team1Tricks)
        {
            Phase = game.Phase;
            Revision = game.Revision;
            YourSeat = seat;
            Hakem = game.Hakem;
            ActiveSeat = game.ActiveSeat;
            Trump = game.Trump;
            ProposedTrump = game.ProposedTrump;
            RejectedTrump = game.RejectedTrump;
            TurnDeadlineMs = game.TurnDeadlineMs;
            RemainingMs = remaining;
            YourCharges = charges;
            Hand = hand;
            LegalCards = legalCards;
            BreakSuitCards = breakSuitCards;
            AvailableActions = actions;
            Trick = trick;
            LastTrick = lastTrick;
            Team0Tricks = team0Tricks;
            Team1Tricks = team1Tricks;
            WinnerTeam = game.WinnerTeam;
            LastAction = game.LastAction;
        }
    }

    // One opt-in, unscored practice round. No Classic room, queue, replay
    // protocol, economy or persistent match accepts these commands.
    // The local host serializes commands and supplies monotonic authority time.
    public sealed class ArenaRound
    {
        public const string RulesetId = "hokm-arena-v1";
        public const string PracticePolicyId = "arena-editor-synthetic-v1";
        public const int InitialCharges = 2;
        public const int TrumpChoiceMs = 12_000;
        public const int VetoMs = 8_000;
        public const int OpeningMs = 6_000;
        public const int PlayMs = 20_000;

        private const int SeatCount = 4;
        private const int CardCount = 52;
        private const int TransitionLimit = 64;
        private const long MaxInitialTime = long.MaxValue - (TransitionLimit + 1L) * PlayMs;

        private readonly List<int>[] _hands =
        {
            new List<int>(13), new List<int>(13), new List<int>(13), new List<int>(13)
        };
        private readonly Queue<int> _undealt;
        private readonly List<ArenaCardPlay> _trick = new List<ArenaCardPlay>(4);
        private readonly List<ArenaCardPlay> _lastTrick = new List<ArenaCardPlay>(4);
        private readonly int[] _charges = { InitialCharges, InitialCharges, InitialCharges, InitialCharges };
        private readonly int[] _tricksWon = new int[2];
        private readonly bool[] _vetoPassed = new bool[SeatCount];
        private readonly Dictionary<(int Seat, Guid Id), CommittedAction> _actions =
            new Dictionary<(int Seat, Guid Id), CommittedAction>();
        private int _chooser;
        private bool _delegated;
        private long _authorityTimeMs;

        private readonly struct CommittedAction
        {
            public int ExpectedRevision { get; }
            public ArenaActionReceipt Receipt { get; }

            public CommittedAction(int expectedRevision, ArenaActionReceipt receipt)
            {
                ExpectedRevision = expectedRevision;
                Receipt = receipt;
            }
        }

        public Guid MatchId { get; }
        public int Hakem { get; }
        public int ActiveSeat { get; private set; }
        public ArenaPhase Phase { get; private set; }
        public int Revision { get; private set; } = 1;
        public long TurnDeadlineMs { get; private set; }
        public int ProposedTrump { get; private set; } = -1;
        public int RejectedTrump { get; private set; } = -1;
        public int Trump { get; private set; } = -1;
        public int WinnerTeam { get; private set; } = -1;
        public ArenaActionReceipt? LastAction { get; private set; }

        private ArenaRound(Guid matchId, int hakem, int[] experimentalDeck, long nowMs)
        {
            MatchId = matchId;
            Hakem = _chooser = ActiveSeat = hakem;
            _authorityTimeMs = nowMs;
            _undealt = new Queue<int>(experimentalDeck);
            DealPacket(5);
            Enter(ArenaPhase.ChooseTrump, hakem, nowMs, TrumpChoiceMs);
        }

        public static bool TryCreatePractice(string rulesetId, bool enabled, Guid matchId, int hakem,
            int[]? experimentalDeck, long nowMs, out ArenaRound? round)
        {
            round = null;
            if (!enabled || !string.Equals(rulesetId, RulesetId, StringComparison.Ordinal) ||
                matchId == Guid.Empty || !ValidSeat(hakem) || nowMs < 0 || nowMs > MaxInitialTime ||
                experimentalDeck == null || experimentalDeck.Length != CardCount)
                return false;

            var copied = (int[])experimentalDeck.Clone();
            var seen = new bool[CardCount];
            foreach (int card in copied)
            {
                if (!ValidCard(card) || seen[card]) return false;
                seen[card] = true;
            }

            round = new ArenaRound(matchId, hakem, copied, nowMs);
            return true;
        }

        public ArenaSeatSnapshot Snapshot(int seat, long nowMs)
        {
            if (!ValidSeat(seat)) throw new ArgumentOutOfRangeException(nameof(seat));
            long remaining = Phase == ArenaPhase.Finished
                ? 0
                : Math.Max(0, TurnDeadlineMs - Math.Max(nowMs, _authorityTimeMs));

            int[] legal = Phase == ArenaPhase.Playing && seat == ActiveSeat && remaining > 0
                ? LegalCards(seat)
                : Array.Empty<int>();
            int[] breakSuitCards = remaining > 0 && MayAct(seat, ArenaActionKind.BreakSuit, legal)
                ? _hands[seat].FindAll(card => Array.IndexOf(legal, card) < 0).ToArray()
                : Array.Empty<int>();
            var actions = new List<ArenaActionKind>(2);
            if (remaining > 0)
            {
                foreach (ArenaActionKind action in AllActions)
                    if (MayAct(seat, action, legal)) actions.Add(action);
            }

            return new ArenaSeatSnapshot(this, seat, remaining, _charges[seat], _hands[seat].ToArray(),
                legal, breakSuitCards, actions.ToArray(), _trick.ToArray(), _lastTrick.ToArray(),
                _tricksWon[0], _tricksWon[1]);
        }

        public ArenaActionResult Submit(int seat, Guid actionId, int expectedRevision,
            ArenaActionKind kind, int value, long nowMs)
        {
            if (!ValidSeat(seat) || actionId == Guid.Empty || !ValidPayload(kind, value))
                return Result(ArenaActionStatus.Invalid);

            // Retry is bound to the acting seat, request ID and entire payload.
            // Check before deadline/revision so a lost acknowledgement can be recovered.
            var key = (seat, actionId);
            if (_actions.TryGetValue(key, out var previous))
                return previous.ExpectedRevision == expectedRevision &&
                    previous.Receipt.Kind == kind && previous.Receipt.Value == value
                    ? new ArenaActionResult(ArenaActionStatus.Replayed, previous.Receipt.Revision)
                    : Result(ArenaActionStatus.Conflict);

            if (nowMs < _authorityTimeMs)
                return Result(ArenaActionStatus.Invalid);
            // Observe trusted host time even if this command is stale or late.
            // It cannot be followed by a new command using an earlier clock.
            _authorityTimeMs = nowMs;
            if (expectedRevision != Revision) return Result(ArenaActionStatus.Stale);
            if (Phase == ArenaPhase.Finished) return Result(ArenaActionStatus.NotAllowed);
            if (nowMs >= TurnDeadlineMs) return Result(ArenaActionStatus.Expired);

            var legal = Phase == ArenaPhase.Playing && seat == ActiveSeat ? LegalCards(seat) : Array.Empty<int>();
            if (!MayAct(seat, kind, legal) || !AllowedValue(seat, kind, value, legal))
                return Result(ArenaActionStatus.NotAllowed);
            if (_actions.Count >= TransitionLimit) return Result(ArenaActionStatus.NotAllowed);

            Apply(kind, seat, value, nowMs, timeout: false);
            var receipt = Publish(kind, seat, value, timeout: false);
            _actions.Add(key, new CommittedAction(expectedRevision, receipt));
            return Result(ArenaActionStatus.Accepted);
        }

        // Expiry happens at the previous deadline, not at the poll time. A long
        // pause cannot extend a window or leave a round stuck without a legal move.
        public bool AdvanceTime(long nowMs)
        {
            if (nowMs < _authorityTimeMs) return false;
            _authorityTimeMs = nowMs;
            bool changed = false;
            while (Phase != ArenaPhase.Finished && nowMs >= TurnDeadlineMs)
            {
                long expiredAt = TurnDeadlineMs;
                var kind = ArenaActionKind.Pass;
                int seat = ActiveSeat, value = -1;
                switch (Phase)
                {
                    case ArenaPhase.ChooseTrump:
                    case ArenaPhase.ChooseAfterVeto:
                        kind = ArenaActionKind.ChooseTrump;
                        value = RejectedTrump == 0 ? 1 : 0;
                        break;
                    case ArenaPhase.Playing:
                        kind = ArenaActionKind.PlayCard;
                        var legal = LegalCards(seat);
                        value = legal[0];
                        foreach (int card in legal) value = Math.Min(value, card);
                        break;
                }

                Apply(kind, seat, value, expiredAt, timeout: true);
                Publish(kind, seat, value, timeout: true);
                changed = true;
            }

            return changed;
        }

        private static readonly ArenaActionKind[] AllActions =
        {
            ArenaActionKind.ChooseTrump, ArenaActionKind.DelegateTrump, ArenaActionKind.VetoTrump,
            ArenaActionKind.TransferLead, ArenaActionKind.BreakSuit, ArenaActionKind.PlayCard, ArenaActionKind.Pass
        };

        private bool MayAct(int seat, ArenaActionKind action, int[] legal)
        {
            switch (Phase)
            {
                case ArenaPhase.ChooseTrump:
                    return seat == _chooser && action == ArenaActionKind.ChooseTrump ||
                        seat == Hakem && !_delegated && _charges[seat] >= 1 && action == ArenaActionKind.DelegateTrump;
                case ArenaPhase.ChooseAfterVeto:
                    return seat == _chooser && action == ArenaActionKind.ChooseTrump;
                case ArenaPhase.VetoWindow:
                    return TeamOf(seat) != TeamOf(Hakem) && !_vetoPassed[seat] &&
                        (action == ArenaActionKind.Pass || action == ArenaActionKind.VetoTrump && _charges[seat] >= 1);
                case ArenaPhase.OpeningWindow:
                    return seat == Hakem &&
                        (action == ArenaActionKind.Pass || action == ArenaActionKind.TransferLead && _charges[seat] >= 1);
                case ArenaPhase.Playing:
                    return seat == ActiveSeat &&
                        (action == ArenaActionKind.PlayCard && legal.Length > 0 ||
                         action == ArenaActionKind.BreakSuit && _charges[seat] >= 2 &&
                         legal.Length > 0 && legal.Length < _hands[seat].Count);
                default:
                    return false;
            }
        }

        private bool AllowedValue(int seat, ArenaActionKind kind, int value, int[] legal)
        {
            switch (kind)
            {
                case ArenaActionKind.ChooseTrump:
                    return value != RejectedTrump;
                case ArenaActionKind.PlayCard:
                    return Array.IndexOf(legal, value) >= 0;
                case ArenaActionKind.BreakSuit:
                    return _hands[seat].Contains(value) && Array.IndexOf(legal, value) < 0;
                default:
                    return true;
            }
        }

        private void Apply(ArenaActionKind kind, int seat, int value, long atMs, bool timeout)
        {
            switch (kind)
            {
                case ArenaActionKind.ChooseTrump:
                    ProposedTrump = value;
                    if (Phase == ArenaPhase.ChooseAfterVeto) ConfirmTrump(atMs);
                    else Enter(ArenaPhase.VetoWindow, -1, atMs, VetoMs);
                    return;
                case ArenaActionKind.DelegateTrump:
                    _charges[seat]--;
                    _delegated = true;
                    _chooser = ActiveSeat = PartnerOf(seat);
                    return;
                case ArenaActionKind.VetoTrump:
                    _charges[seat]--;
                    RejectedTrump = ProposedTrump;
                    ProposedTrump = -1;
                    Enter(ArenaPhase.ChooseAfterVeto, _chooser, atMs, TrumpChoiceMs);
                    return;
                case ArenaActionKind.TransferLead:
                    _charges[seat]--;
                    Enter(ArenaPhase.Playing, PartnerOf(seat), atMs, PlayMs);
                    return;
                case ArenaActionKind.Pass:
                    if (Phase == ArenaPhase.OpeningWindow)
                        Enter(ArenaPhase.Playing, Hakem, atMs, PlayMs);
                    else
                    {
                        if (!timeout) _vetoPassed[seat] = true;
                        if (timeout || _vetoPassed[(Hakem + 1) % SeatCount] && _vetoPassed[(Hakem + 3) % SeatCount])
                            ConfirmTrump(atMs);
                    }
                    return;
                case ArenaActionKind.BreakSuit:
                    _charges[seat] -= 2;
                    Play(seat, value, atMs);
                    return;
                case ArenaActionKind.PlayCard:
                    Play(seat, value, atMs);
                    return;
            }
        }

        private void ConfirmTrump(long atMs)
        {
            Trump = ProposedTrump;
            DealPacket(4);
            DealPacket(4);
            Enter(ArenaPhase.OpeningWindow, Hakem, atMs, OpeningMs);
        }

        private void DealPacket(int count)
        {
            for (int offset = 0; offset < SeatCount; offset++)
                for (int card = 0; card < count; card++)
                    _hands[(Hakem + SeatCount - offset) % SeatCount].Add(_undealt.Dequeue());
        }

        private int[] LegalCards(int seat)
        {
            var hand = _hands[seat];
            if (_trick.Count == 0) return hand.ToArray();

            int lead = SuitOf(_trick[0].Card);
            var follows = hand.FindAll(card => SuitOf(card) == lead);
            return follows.Count > 0 ? follows.ToArray() : hand.ToArray();
        }

        private void Play(int seat, int card, long atMs)
        {
            _hands[seat].Remove(card);
            _trick.Add(new ArenaCardPlay(seat, card));
            if (_trick.Count < SeatCount)
            {
                Enter(ArenaPhase.Playing, (seat + 1) % SeatCount, atMs, PlayMs);
                return;
            }

            int lead = SuitOf(_trick[0].Card);
            int winningSeat = -1, bestPower = -1;
            foreach (var move in _trick)
            {
                int suit = SuitOf(move.Card), rank = (move.Card % 13) + 2;
                int power = suit == Trump ? 100 + rank : suit == lead ? 20 + rank : 0;
                if (power <= bestPower) continue;
                bestPower = power;
                winningSeat = move.Seat;
            }

            _lastTrick.Clear();
            _lastTrick.AddRange(_trick);
            _trick.Clear();
            int team = TeamOf(winningSeat);
            if (++_tricksWon[team] == 7)
            {
                WinnerTeam = team;
                Enter(ArenaPhase.Finished, -1, 0, 0);
            }
            else Enter(ArenaPhase.Playing, winningSeat, atMs, PlayMs);
        }

        private void Enter(ArenaPhase phase, int activeSeat, long atMs, int durationMs)
        {
            Phase = phase;
            ActiveSeat = activeSeat;
            TurnDeadlineMs = atMs + durationMs;
        }

        private ArenaActionReceipt Publish(ArenaActionKind kind, int seat, int value, bool timeout)
        {
            var receipt = new ArenaActionReceipt(kind, seat, value, ++Revision, timeout);
            LastAction = receipt;
            return receipt;
        }

        private ArenaActionResult Result(ArenaActionStatus status) => new ArenaActionResult(status, Revision);

        private static bool ValidPayload(ArenaActionKind kind, int value)
        {
            switch (kind)
            {
                case ArenaActionKind.ChooseTrump:
                    return value >= 0 && value <= 3;
                case ArenaActionKind.PlayCard:
                case ArenaActionKind.BreakSuit:
                    return ValidCard(value);
                case ArenaActionKind.DelegateTrump:
                case ArenaActionKind.VetoTrump:
                case ArenaActionKind.TransferLead:
                case ArenaActionKind.Pass:
                    return value == -1;
                default:
                    return false;
            }
        }

        private static int PartnerOf(int seat) => (seat + 2) % SeatCount;
        private static int TeamOf(int seat) => seat % 2;
        private static int SuitOf(int card) => card / 13;
        private static bool ValidSeat(int seat) => seat >= 0 && seat < SeatCount;
        private static bool ValidCard(int card) => card >= 0 && card < CardCount;
    }
}
