using System;
using System.Collections.Generic;
using System.Globalization;
using Hokmnameh.Core;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // Private seat snapshot in, existing authority command callbacks out. No game state is advanced here.
    internal sealed class MatchTableView
    {
        private readonly struct TurnStamp : IEquatable<TurnStamp>
        {
            private readonly int _round, _seat, _trick, _won0, _won1;
            public TurnStamp(GameSnapshot s)
            {
                _round = s.round; _seat = s.turn; _trick = s.trick.Length;
                _won0 = s.tricksWon[0]; _won1 = s.tricksWon[1];
            }
            public bool Equals(TurnStamp other) => _round == other._round && _seat == other._seat &&
                _trick == other._trick && _won0 == other._won0 && _won1 == other._won1;
        }

        // Practice only: remember cards already put on the public table.
        // A missing observation stays a gap; review never reconstructs hands or changes authority.
        private const int MaxTricks = PracticeReviewRules.MaxTricks;
        private readonly struct PlayedCard
        {
            public readonly int Seat, Card;
            public PlayedCard(int seat, int card) { Seat = seat; Card = card; }
        }

        private sealed class ObservedTrick
        {
            public readonly PlayedCard[] Cards;
            public readonly int Winner;
            public readonly int Trump;
            public ObservedTrick(PlayedCard[] cards, int winner, int trump)
            {
                Cards = cards;
                Winner = winner;
                Trump = trump;
            }
        }

        private readonly ObservedTrick[] _practiceTricks = new ObservedTrick[MaxTricks];
        private readonly ObservedTrick[] _previousPracticeTricks = new ObservedTrick[MaxTricks];
        private int _practiceRound, _practiceTrickHighWater, _previousPracticeRound, _previousPracticeTrickCount;
        private bool _practiceRoundClosed, _previousPracticeRoundClosed;
        private bool _showPracticeTricks;
        private bool _showMotionSettings;
        // Zero follows the newest trick; an explicit number stays put while play advances.
        private int _reviewCurrentTrick, _reviewPreviousTrick;

        private readonly DealAnimationController _deal = new DealAnimationController();
        private readonly ClassicCardFace _face = new ClassicCardFace();
        private readonly MatchStatusFa _statusFa = new MatchStatusFa();
        private readonly MatchStatusFa _practiceReviewFa = new MatchStatusFa("PracticeReviewFa", 3f);
        private readonly MatchStatusFa _practiceCoverageFa = new MatchStatusFa("PracticeReviewCoverageFa", 3f);
        private readonly MatchStatusFa _keyboardFa = new MatchStatusFa("PracticeKeyboardFa");
        private readonly MatchStatusFa _practiceRuleFa = new MatchStatusFa("PracticeTurnRuleFa");
        private bool _keyboardSelection, _keyboardConfirmHeld;
        private int _selected = -1;
        private TurnStamp _selectionTurn;
        private GUIStyle _plain, _turn, _paper, _redPaper, _cardButton;
        private Texture2D _felt;
        private TableFeltTheme _feltTheme;
        private Texture2D _faAtlas;
        private Dictionary<string, RectInt> _faLabels;
        private bool _faRead;
        private static readonly Color32 TableShadow = new Color32(9, 24, 27, 255);
        private static readonly Color32 ActiveSeatBackground = new Color32(31, 51, 48, 255);
        private static readonly Color32 CardPaper = new Color32(250, 239, 213, 255);
        private static readonly Color32 UnavailableCardPaper = new Color32(169, 184, 177, 255);
        private static readonly Color32 WinnerOutline = new Color32(255, 202, 97, 255);
        private static readonly string[] SuitNames = { "Spades", "Hearts", "Diamonds", "Clubs" };
        private static readonly string[] MotionModes = { "Reduced", "Fast", "Normal", "Cinematic" };
        private static readonly string[] SuitMarks = { "♠", "♥", "♦", "♣" };
        // Camera elevation above the table plane. Use a shallow, bounded perspective
        // for the horizontal pinhole scale; keep the labels and cards readable in 2D.
        private const float TableElevationDegrees = 75f;
        private static readonly float TableDepth = .65f * Mathf.Cos(TableElevationDegrees * Mathf.Deg2Rad);
        private static readonly float TableForeshortening = Mathf.Sin(TableElevationDegrees * Mathf.Deg2Rad);

        public void ClearSelection()
        {
            _selected = -1;
            _keyboardSelection = _keyboardConfirmHeld = false;
        }
        public void NotePendingCut() => _deal.NotePendingCut();
        public void RequireFreshDealBaseline() => _deal.RequireFreshBaseline();
        public void SuppressMotion() => _deal.SuppressMotion();

        public void ReleasePresentation()
        {
            if (_felt != null) UnityEngine.Object.Destroy(_felt);
            _felt = null;
            _face.Release();
        }

        public void Reset()
        {
            ClearSelection();
            _deal.Reset();
            _showMotionSettings = false;
            ClearPracticeHistory();
        }

        public void ClearPracticeHistory()
        {
            _practiceRound = 0;
            _practiceTrickHighWater = 0;
            _previousPracticeRound = 0;
            _previousPracticeTrickCount = 0;
            _practiceRoundClosed = _previousPracticeRoundClosed = false;
            _showPracticeTricks = false;
            _reviewCurrentTrick = _reviewPreviousTrick = 0;
            Array.Clear(_previousPracticeTricks, 0, _previousPracticeTricks.Length);
            Array.Clear(_practiceTricks, 0, _practiceTricks.Length);
        }

        public void Draw(GameSnapshot view, bool canAct, bool offlinePractice, bool persian, bool authorityFresh, CardBackPalette back,
            TableFeltTheme feltTheme, GUIStyle heading,
            SafeAreaFrame frame, Action<int> trump, Action<int> play, Action rematch, Action academy,
            SponsoredSkinPresentation sponsor = null, bool localSponsorAllowed = false)
        {
            InitStyles();
            if (persian && !_faRead) LoadPersianLabels();
            bool wasEnabled = GUI.enabled;
            var phase = (GamePhase)view.phase;
            if (offlinePractice) BeginPracticeRound(view.round);
            var stamp = new TurnStamp(view);
            bool playing = MatchInputPolicy.CanAct(phase, GamePhase.Playing, view.turn, view.yourSeat, authorityFresh, canAct, wasEnabled);
            int[] legal = playing ? ClassicRules.LegalCards(view.hand, view.ledSuit) : Array.Empty<int>();
            if (!playing || !_selectionTurn.Equals(stamp) || Array.IndexOf(legal, _selected) < 0)
                ClearSelection();

            StatusLine(persian, "Round " + view.round + "     Score " + view.matchPoints[0] + " : " + view.matchPoints[1],
                _plain, 33, "round", Num(view.round), "divider", "score", "team", Num(1), "colon",
                Num(view.matchPoints[0]), "divider", "team", Num(2), "colon", Num(view.matchPoints[1]));
            if (phase == GamePhase.Finished)
            {
                StatusLine(persian, "Team " + (view.winnerTeam + 1) + " wins", heading, 60,
                    "team", Num(view.winnerTeam + 1), "wins");
                StatusLine(persian, "Final score " + view.matchPoints[0] + " : " + view.matchPoints[1], _plain, 33,
                    "final-score", "team", Num(1), "colon", Num(view.matchPoints[0]), "divider",
                    "team", Num(2), "colon", Num(view.matchPoints[1]));
                if (offlinePractice)
                {
                    const string noRewards = "Offline practice does not award online XP, coins, or rank.";
                    if (TryFa(persian, noRewards, out var notice))
                        PaintFa(GUILayoutUtility.GetRect(0f, 30f, GUILayout.ExpandWidth(true)), notice, _plain.normal.textColor);
                    else GUILayout.Label(noRewards, _plain, GUILayout.Height(30));
                    if (ActionButton(persian, "Play again", "Play again", 48)) rematch();
                    if (ActionButton(persian, "Back to Academy", "Back to Academy", 44)) academy();
                    DrawPracticeTricks(persian, finished: true);
                }
                return;
            }

            DrawDealControls(persian);
            double visualNow = Time.unscaledTimeAsDouble;
            if (authorityFresh)
                _deal.Observe(view.round, view.yourSeat, view.dealCursor, view.cutIndex, phase,
                    view.trick.Length != 0 || view.lastTrick.Length != 0, offlinePractice, visualNow);
            else _deal.SuppressMotion();
            DrawSeats(GUILayoutUtility.GetRect(0f, 245f, GUILayout.ExpandWidth(true)), view, visualNow, persian, back, feltTheme,
                authorityFresh && !offlinePractice ? sponsor : null, localSponsorAllowed);
            DrawTrumpAndTricks(view, persian);
            if (view.trick.Length == 0 && view.lastTrick.Length > 0 && view.lastTrickWinner >= 0 && view.lastTrickWinner < 4)
            {
                string winner = view.lastTrickWinner == view.yourSeat ? "You" :
                    (view.lastTrickWinner - view.yourSeat + 4) % 4 == 2 ? "Your partner" : "Seat " + (view.lastTrickWinner + 1);
                string[] winnerParts = view.lastTrickWinner == view.yourSeat ? new[] { "you", "won-last" } :
                    (view.lastTrickWinner - view.yourSeat + 4) % 4 == 2 ? new[] { "partner", "won-last" } :
                    new[] { "seat", Num(view.lastTrickWinner + 1), "won-last" };
                StatusLine(persian, winner + " won the last trick", _turn, 27, winnerParts);
            }
            bool choosing = phase == GamePhase.ChoosingTrump;
            if (choosing && view.yourSeat == view.hakem)
            {
                GUILayout.BeginHorizontal();
                bool mayChoose = MatchInputPolicy.CanAct(phase, GamePhase.ChoosingTrump, view.hakem, view.yourSeat, authorityFresh, canAct, wasEnabled);
                GUI.enabled = mayChoose;
                for (int visual = 0; visual < SuitNames.Length; ++visual)
                {
                    int suit = persian ? SuitNames.Length - 1 - visual : visual;
                    if (TrumpButton(persian, suit) && mayChoose) trump(suit);
                }
                GUI.enabled = wasEnabled;
                GUILayout.EndHorizontal();
            }
            string hint = playing ? "Choose a legal card, then confirm" :
                choosing ? view.yourSeat == view.hakem && canAct ? "Choose hokm" : "Choosing hokm" :
                phase == GamePhase.DealingSecond || phase == GamePhase.DealingFinal
                    ? "Waiting for the deal" : "Waiting for the next turn";
            var hintStyle = playing ? _turn : _plain;
            if (offlinePractice && authorityFresh && playing && legal.Length > 0)
                DrawPracticeRule(persian, view.ledSuit, legal, hintStyle);
            else if (offlinePractice && authorityFresh && choosing && canAct &&
                view.yourSeat == view.hakem && view.hand.Length == ClassicRules.PreliminaryCardsPerSeat)
                DrawPracticeRuleLine(persian, "first-five", "Choose trump from your first five.", hintStyle);
            else if (TryFa(persian, hint, out var hintCrop))
                PaintFa(GUILayoutUtility.GetRect(0f, 28f, GUILayout.ExpandWidth(true)), hintCrop, hintStyle.normal.textColor);
            else GUILayout.Label(hint, hintStyle, GUILayout.Height(28));
            bool keyboardActive = offlinePractice && authorityFresh && playing && wasEnabled &&
                !_showMotionSettings && !_showPracticeTricks && legal.Length > 0;
            if (!keyboardActive && _keyboardSelection) ClearSelection();
            bool keyboardConfirm = false;
            if (keyboardActive)
            {
                keyboardConfirm = UsePracticeCardKeys(legal, stamp, persian);
                if (persian && _keyboardFa.HasLabel("choose-and-confirm"))
                    _keyboardFa.TryDraw(GUILayoutUtility.GetRect(0f, 27f, GUILayout.ExpandWidth(true)),
                        _plain.normal.textColor, "choose-and-confirm");
                else
                    GUILayout.Label("Left / Right: select  ·  Enter: confirm", _plain, GUILayout.Height(27));
            }
            // Reserve room for the scroll bar and gaps. Prefer fewer columns on narrow
            // safe areas, using the same physical hit area for enabled and disabled cards.
            int columns = HandColumns(frame, view.hand.Length);
            float cardHeight = Mathf.Clamp(48f / frame.Scale, 58f, 78f);
            for (int start = 0; start < view.hand.Length; start += columns)
            {
                GUILayout.BeginHorizontal();
                for (int offset = 0; offset < columns; offset++)
                {
                    // Unity lays controls out physically left to right. Mirror each
                    // row in Persian, including padding on the incomplete last row.
                    int handIndex = start + (persian ? columns - 1 - offset : offset);
                    if (handIndex >= view.hand.Length)
                    {
                        GUILayout.Label("", _cardButton, GUILayout.Height(cardHeight), GUILayout.ExpandWidth(true));
                        continue;
                    }
                    int card = view.hand[handIndex];
                    bool isLegal = playing && Array.IndexOf(legal, card) >= 0;
                    GUI.enabled = wasEnabled && isLegal;
                    if (GUILayout.Button("", _cardButton, GUILayout.Height(cardHeight), GUILayout.ExpandWidth(true)))
                    {
                        _keyboardSelection = _keyboardConfirmHeld = false;
                        _selected = card;
                        _selectionTurn = stamp;
                    }
                    GUI.enabled = wasEnabled;
                    if (Event.current.type == EventType.Repaint)
                    {
                        // Render over the same hit area; selection/authority guards above
                        // remain unchanged. Muting only illegal cards on the player's turn
                        // preserves hand readability while other players act.
                        Rect rect = GUILayoutUtility.GetLastRect();
                        if (card == _selected) Fill(rect, WinnerOutline);
                        var face = new Rect(rect.x + 3, rect.y + 3, Mathf.Max(0, rect.width - 6), rect.height - 6);
                        Fill(face, playing && !isLegal ? UnavailableCardPaper : CardPaper);
                        _face.Draw(face, card, _paper, _redPaper);
                    }
                }
                GUILayout.EndHorizontal();
            }
            if (phase == GamePhase.Playing)
            {
                GUI.enabled = wasEnabled && playing && _selected >= 0;
                string cardLabel = _selected >= 0 ? CardText(_selected) : null;
                bool tapped = ActionButton(persian, "Play selected card", cardLabel == null ? "Play selected card" : "Play " + cardLabel,
                        49, cardLabel);
                if ((tapped || keyboardConfirm) && MatchInputPolicy.CanConfirm(playing, _selected, legal))
                {
                    int card = _selected;
                    ClearSelection();
                    play(card);
                }
                GUI.enabled = wasEnabled;
            }
            if (offlinePractice) DrawPracticeTricks(persian, finished: false);
        }

        private void DrawPracticeRule(bool persian, int ledSuit, int[] legal, GUIStyle style)
        {
            if (ledSuit < 0 || ledSuit >= SuitNames.Length)
            {
                DrawPracticeRuleLine(persian, "lead", "You lead. Any card is legal.", style);
                return;
            }

            // The same Core legal list drives the buttons. No rankings or inferences
            // about another seat enter the lesson.
            bool follows = HokmGame.SuitOf(legal[0]) == ledSuit;
            string suit = SuitNames[ledSuit];
            DrawPracticeRuleLine(persian, (follows ? "follow-" : "void-") + suit,
                follows ? "You have " + suit + ". Follow suit." :
                    "No " + suit + ". Any card, even trump.", style);
        }

        private void DrawPracticeRuleLine(bool persian, string key, string english, GUIStyle style)
        {
            if (persian && _practiceRuleFa.HasLabel(key))
                _practiceRuleFa.TryDraw(GUILayoutUtility.GetRect(0f, 28f, GUILayout.ExpandWidth(true)),
                    style.normal.textColor, key);
            else
                GUILayout.Label(english, style, GUILayout.Height(28));
        }

        // Practice shortcuts are deliberately separate from LAN and online input.
        // Arrow keys only select from displayed legal cards. A distinct Enter
        // down/up pair confirms the highlighted card through the same callback.
        private bool UsePracticeCardKeys(int[] legal, TurnStamp stamp, bool rightToLeft)
        {
            var e = Event.current;
            if ((e.type != EventType.KeyDown && e.type != EventType.KeyUp) ||
                e.alt || e.control || e.command || e.shift || GUIUtility.hotControl != 0)
                return false;

            var key = e.keyCode;
            if (e.type == EventType.KeyDown && (key == KeyCode.LeftArrow || key == KeyCode.RightArrow))
            {
                int index = Array.IndexOf(legal, _selected);
                // LegalCards preserves hand order. Follow the mirrored physical
                // direction in Persian and take the same wrap across row boundaries.
                int step = (key == KeyCode.RightArrow) != rightToLeft ? 1 : -1;
                index = index < 0 ? (step > 0 ? 0 : legal.Length - 1) :
                    (index + step + legal.Length) % legal.Length;
                _selected = legal[index];
                _selectionTurn = stamp;
                _keyboardSelection = true;
                _keyboardConfirmHeld = false;
                GUIUtility.keyboardControl = 0;
                e.Use();
                return false;
            }
            if (!_keyboardSelection) return false;
            if (key == KeyCode.Escape && e.type == EventType.KeyDown)
            {
                ClearSelection();
                e.Use();
                return false;
            }
            if (key != KeyCode.Return && key != KeyCode.KeypadEnter) return false;

            bool confirm = e.type == EventType.KeyUp && _keyboardConfirmHeld;
            _keyboardConfirmHeld = e.type == EventType.KeyDown;
            e.Use();
            return confirm;
        }

        private static int HandColumns(SafeAreaFrame frame, int cardCount)
        {
            const int maxColumns = 7;
            const float logicalSpacing = 8f;
            const float logicalSideAllowance = 28f;
            const float targetPixels = 48f;
            float cell = Mathf.Max(56f, targetPixels / frame.Scale) + logicalSpacing;
            int capacity = Mathf.Clamp(Mathf.FloorToInt((frame.Width - logicalSideAllowance) / cell), 1, maxColumns);
            if (cardCount <= 0) return 1;

            // Balance the rows so a 13-card hand doesn't end in a single card on its own
            // when only six columns fit. Keep each card bound to its original hand index.
            int rows = (cardCount + capacity - 1) / capacity;
            return (cardCount + rows - 1) / rows;
        }

        private void BeginPracticeRound(int round)
        {
            if (round <= 0 || _practiceRound == round) return;
            if (round == _practiceRound + 1 && _practiceTrickHighWater > 0)
            {
                Array.Copy(_practiceTricks, _previousPracticeTricks, MaxTricks);
                _previousPracticeRound = _practiceRound;
                _previousPracticeTrickCount = _practiceTrickHighWater;
                _previousPracticeRoundClosed = _practiceRoundClosed;
            }
            else
            {
                Array.Clear(_previousPracticeTricks, 0, _previousPracticeTricks.Length);
                _previousPracticeRound = 0;
                _previousPracticeTrickCount = 0;
                _previousPracticeRoundClosed = false;
            }
            _practiceRound = round;
            _practiceRoundClosed = false;
            _reviewCurrentTrick = _reviewPreviousTrick = 0;
            _practiceTrickHighWater = 0;
            Array.Clear(_practiceTricks, 0, _practiceTricks.Length);
        }

        public void ObservePracticeTrick(GameSnapshot view)
        {
            if (view.round <= 0 || view.round < _practiceRound || view.ruleset != ClassicRules.ImmutableId ||
                view.tricksWon?.Length != 2 ||
                view.tricksWon[0] is < 0 or > ClassicRules.TricksToWinRound ||
                view.tricksWon[1] is < 0 or > ClassicRules.TricksToWinRound) return;
            BeginPracticeRound(view.round);
            int count = view.tricksWon[0] + view.tricksWon[1];
            if (count < 1 || count > MaxTricks || count < _practiceTrickHighWater) return;
            _practiceTrickHighWater = count; // Jumped counts deliberately leave gaps.
            _practiceRoundClosed |= view.tricksWon[0] == ClassicRules.TricksToWinRound ||
                view.tricksWon[1] == ClassicRules.TricksToWinRound;
            if (_practiceTricks[count - 1] != null ||
                !PracticeReviewRules.IsConsistent(view.lastTrick, view.lastTrickWinner, view.trump) ||
                view.tricksWon[HokmGame.TeamOf(view.lastTrickWinner)] == 0) return;

            // Keep presentation data only; never hold a snapshot or read private hands.
            var cards = new PlayedCard[4];
            for (int i = 0; i < cards.Length; i++)
            {
                var move = view.lastTrick[i];
                cards[i] = new PlayedCard(move.seat, move.card);
            }
            _practiceTricks[count - 1] = new ObservedTrick(cards, view.lastTrickWinner, view.trump);
        }

        public void DrawFinishedPracticeReview(bool persian) => DrawPracticeTricks(persian, finished: true);

        private void DrawPracticeTricks(bool persian, bool finished)
        {
            // Fixed header remains visible even when the new round has not played a card.
            var title = _showPracticeTricks ? "Hide practice trick history" : "Show practice trick history";
            if (ActionButton(persian, title, title, 44)) _showPracticeTricks = !_showPracticeTricks;
            if (!_showPracticeTricks) return;

            DrawPracticeRound(_practiceRound, _practiceTrickHighWater, _practiceTricks, persian, finished,
                _practiceRoundClosed, ref _reviewCurrentTrick);
            if (_previousPracticeRound > 0)
                DrawPracticeRound(_previousPracticeRound, _previousPracticeTrickCount, _previousPracticeTricks, persian,
                    finished, _previousPracticeRoundClosed, ref _reviewPreviousTrick);
        }

        private void DrawPracticeRound(int round, int count, ObservedTrick[] tricks, bool persian, bool finished,
            bool roundClosed, ref int selected)
        {
            if (round <= 0) return;
            StatusLine(persian, "Round " + round + " · Completed tricks", _turn, 30,
                "round", Num(round), "completed-tricks");
            int capturedMask = 0;
            if (finished)
            {
                for (int i = 0; i < count; i++)
                    if (tricks[i] != null) capturedMask |= 1 << i;
                int captured = PracticeReviewRules.CapturedCount(capturedMask, count);
                ReviewCoverageLine(persian, "Captured " + captured + " of " + count + " reported tricks", "captured",
                    Num(captured), "of", Num(count), "reported");
                if (!roundClosed)
                    ReviewCoverageLine(persian, "Final trick count was not seen for this round.", "unknown-final");
            }
            if (count == 0)
            {
                StatusLine(persian, "No completed tricks in this round.", _plain, 30, "no-tricks");
                return;
            }

            int number = selected == 0 ? count : Mathf.Clamp(selected, 1, count);
            var entry = tricks[number - 1];
            if (entry == null)
                StatusLine(persian, "Trick " + number + " · Not observed", _plain, 28,
                    "trick", Num(number), "not-observed");
            else
            {
                StatusLine(persian, "Trick " + number + " · Seat " + (entry.Winner + 1) + " won", _plain, 28,
                    "trick", Num(number), "divider", "seat", Num(entry.Winner + 1), "won");
                GUILayout.BeginHorizontal();
                for (int i = 0; i < entry.Cards.Length; i++)
                {
                    var played = entry.Cards[persian ? entry.Cards.Length - 1 - i : i];
                    GUILayout.BeginVertical(GUILayout.ExpandWidth(true));
                    StatusLine(persian, "Seat " + (played.Seat + 1), _plain, 25, "seat", Num(played.Seat + 1));
                    var face = GUILayoutUtility.GetRect(0f, 47f, GUILayout.ExpandWidth(true));
                    if (Event.current.type == EventType.Repaint && face.width > 6f)
                    {
                        Fill(face, played.Seat == entry.Winner ? WinnerOutline : TableShadow);
                        var inset = new Rect(face.x + 3f, face.y + 3f, face.width - 6f, face.height - 6f);
                        Fill(inset, CardPaper);
                        _face.Draw(inset, played.Card, _paper, _redPaper);
                    }
                    GUILayout.EndVertical();
                }
                GUILayout.EndHorizontal();
                if (finished) ExplainObservedTrick(entry, persian);
            }

            GUILayout.BeginHorizontal();
            bool wasEnabled = GUI.enabled;
            int destination = number;
            for (int i = 0; i < 2; i++)
            {
                bool earlier = persian ? i == 1 : i == 0;
                int next = number + (earlier ? -1 : 1);
                var label = earlier ? "Previous trick" : "Next trick";
                GUI.enabled = wasEnabled && next >= 1 && next <= count;
                if (ActionButton(persian, label, label, 44)) destination = next;
            }
            GUI.enabled = wasEnabled;
            GUILayout.EndHorizontal();
            if (finished && PracticeReviewRules.CapturedCount(capturedMask, count) < count)
            {
                // Keep sequential navigation (including gaps), with a second pair
                // of shortcuts that skips only to actually captured tricks.
                GUILayout.BeginHorizontal();
                for (int i = 0; i < 2; i++)
                {
                    bool earlier = persian ? i == 1 : i == 0;
                    int next = PracticeReviewRules.FindCaptured(capturedMask, count, number, earlier ? -1 : 1);
                    GUI.enabled = wasEnabled && next > 0;
                    if (ReviewCoverageButton(persian, earlier ? "earlier" : "later",
                        earlier ? "Previous captured" : "Next captured")) destination = next;
                }
                GUI.enabled = wasEnabled;
                GUILayout.EndHorizontal();
            }
            if (destination != number)
                selected = destination == count ? 0 : destination;
        }

        private void ReviewCoverageLine(bool persian, string english, params string[] keys)
        {
            var area = GUILayoutUtility.GetRect(0f, 30f, GUILayout.ExpandWidth(true));
            if (Event.current.type == EventType.Repaint &&
                (!persian || !_practiceCoverageFa.TryDraw(area, _plain.normal.textColor, keys)))
                GUI.Label(area, english, _plain);
        }

        private bool ReviewCoverageButton(bool persian, string key, string english)
        {
            bool localized = persian && _practiceCoverageFa.HasLabel(key);
            bool pressed = GUILayout.Button(localized ? "" : english, GUILayout.Height(44), GUILayout.ExpandWidth(true));
            if (localized && Event.current.type == EventType.Repaint)
                _practiceCoverageFa.TryDraw(GUILayoutUtility.GetLastRect(),
                    GUI.enabled ? _plain.normal.textColor : (Color)new Color32(143, 154, 153, 255), key);
            return pressed;
        }

        // A post-match explanation of the recorded outcome, not a hint about
        // live play. It uses only the four displayed cards and that round's trump.
        private void ExplainObservedTrick(ObservedTrick entry, bool persian)
        {
            if (entry.Trump < 0 || entry.Trump >= SuitNames.Length) return;
            int led = HokmGame.SuitOf(entry.Cards[0].Card), winnerSuit = -1;
            foreach (var play in entry.Cards)
                if (play.Seat == entry.Winner) { winnerSuit = HokmGame.SuitOf(play.Card); break; }
            if (winnerSuit < 0 || (winnerSuit != entry.Trump && winnerSuit != led)) return;

            bool wonWithTrump = winnerSuit == entry.Trump;
            var area = GUILayoutUtility.GetRect(0f, 35f, GUILayout.ExpandWidth(true));
            if (Event.current.type != EventType.Repaint) return;
            if (persian && _practiceReviewFa.TryDraw(area, _plain.normal.textColor,
                wonWithTrump ? "trump-win" : "led-win")) return;
            GUI.Label(area, wonWithTrump ? "The highest trump card won." : "The highest card of the led suit won.", _plain);
        }

        private void DrawDealControls(bool persian)
        {
            int speed = _deal.Speed;
            bool expanded = _showMotionSettings;
            string settings = expanded ? "Hide motion settings" : "Motion settings";
            GUILayout.BeginHorizontal();
            for (int i = 0; i < 2; i++)
            {
                bool isSettings = persian ? i == 1 : i == 0;
                if (isSettings)
                {
                    if (ActionButton(persian, settings, settings, 38)) _showMotionSettings = !expanded;
                }
                else if (ActionButton(persian, "Skip", "Skip animation", 38)) _deal.SkipNow();
            }
            GUILayout.EndHorizontal();
            if (!expanded) return;

            DrawMotionChoices(persian, speed, MotionModes.Length);
        }

        // Let players reduce motion before the first shuffle, using the same
        // persisted preference as the controls at the table.
        public void DrawPreMatchMotion(bool persian)
        {
            InitStyles();
            if (persian && !_faRead) LoadPersianLabels();
            var heading = GUILayoutUtility.GetRect(0f, 29f, GUILayout.ExpandWidth(true));
            DrawDealLabel(heading, "Motion settings", persian);
            DrawMotionChoices(persian, _deal.Speed, 2);
        }

        private void DrawMotionChoices(bool persian, int speed, int columns)
        {
            int next = speed;
            for (int row = 0; row < MotionModes.Length; row += columns)
            {
                GUILayout.BeginHorizontal();
                int count = Math.Min(columns, MotionModes.Length - row);
                for (int col = 0; col < count; col++)
                {
                    int index = row + (persian ? count - 1 - col : col);
                    var title = MotionModes[index];
                    bool chosen = speed == index;
                    string caption = TryFa(persian, title, out var crop) ? "" : title;
                    if (GUILayout.Toggle(chosen, caption, GUI.skin.button, GUILayout.Height(39), GUILayout.ExpandWidth(true)) && !chosen)
                        next = index;
                    if (Event.current.type != EventType.Repaint) continue;
                    var rect = GUILayoutUtility.GetLastRect();
                    if (chosen && rect.width > 8f)
                        Fill(new Rect(rect.x + 4f, rect.yMax - 4f, rect.width - 8f, 2f), WinnerOutline);
                    if (caption.Length == 0) PaintFa(rect, crop, _plain.normal.textColor);
                }
                GUILayout.EndHorizontal();
            }
            if (next != speed) _deal.SetSpeed(next);
        }

        private void DrawDealLabel(Rect rect, string label, bool persian)
        {
            if (Event.current.type != EventType.Repaint) return;
            if (TryFa(persian, label, out var crop)) PaintFa(rect, crop, _turn.normal.textColor);
            else GUI.Label(rect, label, _turn);
        }

        private void DrawSeats(Rect table, GameSnapshot s, double visualNow, bool persian, CardBackPalette back,
            TableFeltTheme feltTheme, SponsoredSkinPresentation sponsor, bool localSponsorAllowed)
        {
            if (Event.current.type != EventType.Repaint || table.width < 10) return;
            // Cap the artwork at a readable width instead of stretching it in a landscape window.
            float width = Mathf.Min(table.width, 720f);
            table = new Rect(table.center.x - width * .5f, table.y, width, table.height);
            Fill(table, TableShadow);
            if (_felt == null || _feltTheme != feltTheme)
            {
                if (_felt != null) UnityEngine.Object.Destroy(_felt);
                _felt = BuildFelt(TableFeltOptions.Palette(feltTheme));
                _feltTheme = feltTheme;
            }
            float surfaceHeight = (table.height - 76f) * TableForeshortening;
            var surface = new Rect(table.x + 10, table.center.y - surfaceHeight * .5f,
                table.width - 20, surfaceHeight);
            var localArtwork = localSponsorAllowed ? sponsor?.ForSeat(s.yourSeat) : null;
            if (surface.width > 0)
            {
                GUI.DrawTexture(surface, _felt);
                localArtwork?.DrawFeltMark(surface);
            }

            _deal.Draw(table, s.hakem, s.yourSeat, visualNow, persian, DrawDealLabel,
                localArtwork?.WithMark(back) ?? back);
            bool showLast = s.trick.Length == 0 && s.lastTrick.Length > 0;
            var cards = showLast ? s.lastTrick : s.trick;
            // Draw all branding first. Even where card bounds meet, no
            // campaign pixels can ever be painted over a card or seat label.
            if (sponsor != null && table.width >= 340f)
            {
                foreach (var played in cards)
                    if ((!showLast || played.seat != s.lastTrickWinner) &&
                        (played.seat != s.yourSeat || localSponsorAllowed))
                        sponsor.ForSeat(played.seat)?.DrawOuterCardTrim(PlayedCardArea(table, played.seat, s.yourSeat));
            }
            if (showLast)
            {
                var label = new Rect(table.center.x - 78, table.center.y - 11, 156, 22);
                if (TryFa(persian, "Last trick", out var last)) PaintFa(label, last, _plain.normal.textColor);
                else GUI.Label(label, "Last trick", _plain);
            }

            for (int seat = 0; seat < 4; seat++)
            {
                int position = (seat - s.yourSeat + 4) % 4;
                var label = position == 0 ? "You" : position == 2 ? "Partner" : "Seat " + (seat + 1);
                if (seat == s.hakem) label += " · Hakem";
                if (seat != s.yourSeat) label += " · " + s.handCounts[seat];
                int activeSeat = s.phase == (int)GamePhase.ChoosingTrump ? s.hakem : s.turn;
                var at = position == 0 ? new Vector2(.5f, .9f) : position == 1 ? new Vector2(.18f, .24f) :
                    position == 2 ? new Vector2(.5f, .09f) : new Vector2(.82f, .24f);
                Rect seatLabel = At(table, at, Mathf.Min(150, table.width / 3), 29);
                if (seat == activeSeat) Fill(seatLabel, ActiveSeatBackground);
                var seatStyle = seat == activeSeat ? _turn : _plain;
                if (persian)
                {
                    var parts = new List<string>(6) { position == 0 ? "you" : position == 2 ? "partner" : "seat" };
                    if (position == 1 || position == 3) parts.Add(Num(seat + 1));
                    if (seat == s.hakem) parts.Add("hakem");
                    if (seat != s.yourSeat) { parts.Add(Num(s.handCounts[seat])); parts.Add("cards"); }
                    StatusAt(seatLabel, true, label, seatStyle, parts.ToArray());
                }
                else GUI.Label(seatLabel, label, seatStyle);
                foreach (var played in cards)
                {
                    if (played.seat != seat) continue;
                    Rect card = PlayedCardArea(table, seat, s.yourSeat);
                    if (showLast && played.seat == s.lastTrickWinner)
                        Fill(new Rect(card.x - 3, card.y - 3, card.width + 6, card.height + 6), WinnerOutline);
                    Fill(card, CardPaper);
                    _face.Draw(card, played.card, _paper, _redPaper);
                }
            }
        }

        private static Rect PlayedCardArea(Rect table, int seat, int viewer)
        {
            int position = (seat - viewer + 4) % 4;
            var place = position == 0 ? new Vector2(.50f, .72f) : position == 1 ? new Vector2(.29f, .50f) :
                position == 2 ? new Vector2(.50f, .32f) : new Vector2(.71f, .50f);
            return Centered(ProjectTablePoint(table, place), 66, 39);
        }

        // One small cached texture gives the restrained, perspective felt edge. There is
        // no scene camera, per-frame texture work, or connection to game state.
        private static Texture2D BuildFelt(TableFeltPalette palette)
        {
            const int width = 320, height = 128;
            var pixels = new Color32[width * height];
            for (int y = 0; y < height; y++)
            {
                float v = 1f - (float)y / (height - 1);
                float bevel = Mathf.Clamp01(Mathf.Min(v, 1f - v) * 7f);
                float halfWidth = .49f * TableWidthAt(v) - .04f * (1f - bevel);
                var felt = Color32.Lerp(palette.Far, palette.Near, v);
                for (int x = 0; x < width; x++)
                {
                    float u = (float)x / (width - 1) - .5f;
                    float edge = Mathf.Min((halfWidth - Mathf.Abs(u)) * width, Mathf.Min(y, height - 1 - y));
                    if (edge < 0f) continue;
                    bool accent = edge >= 9f && edge < 13f &&
                        (Mathf.Abs(u) > .27f) && ((x + y * 2) % 12 < 3);
                    pixels[y * width + x] = edge < 4f ? palette.Rim : edge < 6f || accent ? palette.Accent :
                        edge < 14f ? palette.Border : felt;
                }
            }
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, false)
            {
                name = "Hokmnameh projected felt",
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            return texture;
        }

        private void LoadPersianLabels()
        {
            _faRead = true;
            _faAtlas = Resources.Load<Texture2D>("Hokmnameh/MatchFa");
            var list = Resources.Load<TextAsset>("Hokmnameh/MatchFaRects");
            if (_faAtlas == null || list == null) return;
            _faLabels = new Dictionary<string, RectInt>(StringComparer.Ordinal);
            foreach (var line in list.text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var f = line.Split('|');
                if (f.Length != 5 ||
                    !int.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out int x) ||
                    !int.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out int y) ||
                    !int.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out int w) ||
                    !int.TryParse(f[4], NumberStyles.None, CultureInfo.InvariantCulture, out int h) ||
                    w <= 0 || h <= 0 || x > _faAtlas.width - w || y > _faAtlas.height - h)
                    continue;
                _faLabels[f[0]] = new RectInt(x, y, w, h);
            }
        }

        private bool TryFa(bool persian, string key, out RectInt crop)
        {
            crop = default;
            return persian && _faLabels != null && _faLabels.TryGetValue(key, out crop);
        }

        private bool TrumpButton(bool persian, int suit)
        {
            string name = SuitNames[suit];
            bool shaped = TryFa(persian, name, out var crop);
            bool clicked = GUILayout.Button(new GUIContent("", name), GUILayout.Height(54), GUILayout.ExpandWidth(true));
            if (Event.current.type != EventType.Repaint) return clicked;
            var button = GUILayoutUtility.GetLastRect();
            if (button.width < 12f) return clicked;

            // Both the name and the shape remain visible even with a fallback font.
            float size = Mathf.Min(20f, button.width * .42f);
            var symbol = new Rect(button.center.x - size * .5f, button.y + 5f, size, size);
            var caption = new Rect(button.x, button.y + 26f, button.width, button.height - 28f);
            Color tint = GUI.enabled ? _plain.normal.textColor : (Color)new Color32(143, 154, 153, 255);
            DrawSuitChip(symbol, suit, GUI.enabled);
            if (shaped) PaintFa(caption, crop, tint);
            else GUI.Label(caption, name, _plain);
            return clicked;
        }

        private void DrawTrumpAndTricks(GameSnapshot view, bool persian)
        {
            var area = GUILayoutUtility.GetRect(0f, 34f, GUILayout.ExpandWidth(true));
            if (Event.current.type != EventType.Repaint) return;
            bool chosen = view.trump >= 0 && view.trump < SuitNames.Length;
            string name = chosen ? SuitNames[view.trump] : "not chosen";
            float badgeWidth = area.width * .42f;
            var badge = new Rect(persian ? area.xMax - badgeWidth : area.x, area.y, badgeWidth, area.height);
            var tricks = new Rect(persian ? area.x : area.x + badgeWidth, area.y, area.width - badgeWidth, area.height);
            if (chosen && badge.width >= 75f)
            {
                Fill(badge, ActiveSeatBackground);
                var symbol = new Rect(persian ? badge.xMax - 31f : badge.x + 7f, badge.center.y - 12f, 24f, 24f);
                DrawSuitChip(symbol, view.trump, true);
                if (persian) badge.xMax -= 37f;
                else badge.xMin += 37f;
            }
            StatusAt(badge, persian, "Hokm: " + name, chosen ? _turn : _plain,
                "hokm", chosen ? name : "not-chosen");
            StatusAt(tricks, persian, "Tricks: " + view.tricksWon[0] + " : " + view.tricksWon[1],
                _plain, "tricks", "team", Num(1), "colon", Num(view.tricksWon[0]),
                "divider", "team", Num(2), "colon", Num(view.tricksWon[1]));
        }

        private void DrawSuitChip(Rect area, int suit, bool enabled)
        {
            Fill(area, enabled ? CardPaper : UnavailableCardPaper);
            float inset = area.width * .13f;
            var ink = suit == (int)Suit.Hearts || suit == (int)Suit.Diamonds ? _redPaper : _paper;
            _face.DrawSymbol(new Rect(area.x + inset, area.y + inset, area.width - inset * 2f,
                area.height - inset * 2f), suit, ink.normal.textColor);
        }

        private bool ActionButton(bool persian, string key, string english, int height, string card = null)
        {
            string glyph = TryFa(persian, key, out var crop) ? "" : english;
            bool clicked = GUILayout.Button(glyph, GUILayout.Height(height), GUILayout.ExpandWidth(true));
            if (glyph.Length != 0 || Event.current.type != EventType.Repaint) return clicked;
            Rect area = GUILayoutUtility.GetLastRect();
            if (card != null)
            {
                GUI.Label(new Rect(area.x + 12, area.y, 52, area.height), card, _plain);
                area.xMin += 64;
            }
            PaintFa(area, crop, GUI.enabled ? _plain.normal.textColor : (Color)new Color32(143, 154, 153, 255));
            return clicked;
        }

        private void PaintFa(Rect area, RectInt crop, Color tint)
        {
            if (Event.current.type != EventType.Repaint || area.width <= 8f || area.height <= 6f) return;
            float scale = Mathf.Min(.52f, Mathf.Min((area.width - 8f) / crop.width, (area.height - 6f) / crop.height));
            var size = new Vector2(crop.width * scale, crop.height * scale);
            var dest = new Rect(area.center - size / 2f, size);
            var uv = new Rect((float)crop.x / _faAtlas.width, (float)crop.y / _faAtlas.height,
                (float)crop.width / _faAtlas.width, (float)crop.height / _faAtlas.height);
            var previous = GUI.color;
            GUI.color = tint;
            GUI.DrawTextureWithTexCoords(dest, _faAtlas, uv);
            GUI.color = previous;
        }

        private static string Num(int value) => MatchStatusFa.Number(value);

        private void StatusLine(bool persian, string english, GUIStyle style, int height, params string[] parts)
        {
            var area = GUILayoutUtility.GetRect(0f, height, GUILayout.ExpandWidth(true));
            StatusAt(area, persian, english, style, parts);
        }

        private void StatusAt(Rect area, bool persian, string english, GUIStyle style, params string[] parts)
        {
            if (Event.current.type != EventType.Repaint) return;
            if (!persian || !_statusFa.TryDraw(area, style.normal.textColor, parts))
                GUI.Label(area, english, style);
        }

        private void InitStyles()
        {
            if (_plain != null) return;
            _plain = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 17 };
            _plain.normal.textColor = new Color32(236, 247, 241, 255);
            _turn = new GUIStyle(_plain) { fontStyle = FontStyle.Bold };
            _turn.normal.textColor = new Color32(255, 215, 136, 255);
            _paper = new GUIStyle(_plain) { fontStyle = FontStyle.Bold, fontSize = 22 };
            _paper.normal.textColor = new Color32(22, 35, 40, 255);
            _redPaper = new GUIStyle(_paper);
            _redPaper.normal.textColor = new Color32(139, 33, 54, 255);
            _cardButton = new GUIStyle(GUI.skin.button) { fontSize = 22, fontStyle = FontStyle.Bold };
        }

        private static float TableWidthAt(float depth) =>
            (1f - TableDepth) / (1f - TableDepth * (2f * depth - 1f));

        // Coordinates are normalized and seat-relative: the local player stays on the
        // near edge regardless of actual seat/RTL. Never use projected positions as input.
        internal static Vector2 ProjectTablePoint(Rect table, Vector2 anchor) => new Vector2(
            table.center.x + (anchor.x - .5f) * table.width * TableWidthAt(anchor.y),
            table.center.y + (anchor.y - .5f) * table.height * TableForeshortening);

        private static Rect At(Rect table, Vector2 anchor, float width, float height) =>
            Centered(new Vector2(table.x + table.width * anchor.x, table.y + table.height * anchor.y), width, height);

        private static Rect Centered(Vector2 point, float width, float height) =>
            new Rect(point.x - width * .5f, point.y - height * .5f, width, height);

        private static void Fill(Rect area, Color tint)
        {
            var previous = GUI.color;
            GUI.color = tint;
            GUI.DrawTexture(area, Texture2D.whiteTexture);
            GUI.color = previous;
        }

        private static string CardText(int card)
        {
            int rank = HokmGame.RankOf(card);
            string value = rank == 14 ? "A" : rank == 13 ? "K" : rank == 12 ? "Q" : rank == 11 ? "J" : rank.ToString();
            return value + " " + SuitMarks[HokmGame.SuitOf(card)];
        }
    }
}
