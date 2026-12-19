#if UNITY_EDITOR || (UNITY_INCLUDE_INSTRUMENTATION && UNITY_ANDROID)
using System;
using Hokmnameh.Core;
using Hokmnameh.Core.Arena;
using UnityEngine;

namespace Hokmnameh.Unity
{
    public sealed partial class Launcher
    {
        private readonly ArenaEditorPractice _arenaEditor = new ArenaEditorPractice();
    }

    // Explicit Editor or diagnostic-staging-Android offline training. Unity draws only seat zero's
    // projection; the local bots each receive their own scoped projection.
    internal sealed class ArenaEditorPractice
    {
        private const int PlayerSeat = 0;
        private const string EffectsPreference = "Hokmnameh.ArenaEffects";
        private const string SharedMotionPreference = "Hokmnameh.DealMotion";
        private static readonly string[] SuitKeys = { "Spades", "Hearts", "Diamonds", "Clubs" };
        private readonly ClassicCardFace _faces = new ClassicCardFace();
        internal readonly MatchStatusFa Labels = new MatchStatusFa("ArenaPracticeFa", 5f);
        private readonly MatchStatusFa _numbers = new MatchStatusFa("MatchStatusFa", 5f);
        private ArenaRound _round;
        private int _botRevision = -1, _pendingRevision = -1, _pendingValue;
        private long _botAfter;
        private readonly ArenaPowerCue _powerCue=new ArenaPowerCue();
        private ArenaActionKind? _pending;
        private readonly ArenaBreakDraft _breakDraft=new ArenaBreakDraft();
        private bool _showTutorial = true, _denied, _suspendedNotice;
        private float _controlHeight=58f;
#if !UNITY_EDITOR
        private bool? _localEligible;
#endif
        private GUIStyle _copy, _cardDark, _cardRed;

        internal bool IsOpen { get; private set; }
        internal bool CanOpen
        {
            get
            {
#if UNITY_EDITOR
                return ArenaPresentationPolicy.CanOpenLocalLesson(true,false,false,false);
#else
                if(!_localEligible.HasValue)_localEligible=ArenaPresentationPolicy.CanOpenLocalLesson(false,true,
                    Debug.isDebugBuild,AndroidCandidateResource.Read()?.channel=="staging");
                return _localEligible.Value;
#endif
            }
        }

        private static long NowMs => (long)(Time.realtimeSinceStartupAsDouble * 1000);
        private static bool EffectsEnabled => PlayerPrefs.GetInt(EffectsPreference, 1) == 1;
        private static bool ReducedMotion => DealAnimationTimeline.NormalizeSpeed(PlayerPrefs.GetInt(SharedMotionPreference, 2)) == 0;

        internal void Open()
        {
            if(!CanOpen)return;
            IsOpen = true;
            _showTutorial = true;_suspendedNotice=false;
            ReturnToSelection();
        }

        internal void Release() => _faces.Release();
        internal void Suspend()
        {
            if(!IsOpen)return;
            // Offline deterministic lesson only: no pending decision survives
            // an Android pause or unusable viewport. Never advance a retained lesson on resume.
            ReturnToSelection();_suspendedNotice=true;
        }

        internal void SuspendForUnavailableViewport(){if(_round!=null)Suspend();}

        private static bool InteractiveViewport()
        {
            var safe=Screen.safeArea;
            return SafeAreaLayout.TryCreateInteractive(Screen.width,Screen.height,safe.x,safe.y,
                safe.width,safe.height,Screen.dpi,out _);
        }

        private bool CanInteract()=>ArenaPresentationPolicy.CanInteractLocalLesson(
            CanOpen,Application.isFocused,InteractiveViewport());

        private void ReturnToSelection()
        {
            _round = null;
            _botRevision = -1;
            _powerCue.Reset();
            ClearPending();
            _denied = false;
        }

        private void ClearPending()
        {
            _pendingRevision = -1;
            _pending = null;
            _breakDraft.Reset();
        }

        private void Start(bool opponentHakem)
        {
            if(!CanInteract())return;
            // The two deterministic fixtures are teaching hands only. Deck and
            // other seats' cards never flow into the presentation.
            var deck = new int[52];
            for (int i = 0; i < deck.Length; i++) deck[i] = i;
            var random = new System.Random(opponentHakem ? 142 : 141);
            for (int i = deck.Length - 1; i > 0; i--)
            {
                int target = random.Next(i + 1);
                (deck[i], deck[target]) = (deck[target], deck[i]);
            }

            ReturnToSelection();_suspendedNotice=false;
            _denied = !ArenaRound.TryCreatePractice(ArenaRound.RulesetId, true, Guid.NewGuid(),
                opponentHakem ? 1 : PlayerSeat, deck, NowMs, out _round);
        }

        internal void Tick()
        {
            if (_round == null) return;
            if(!CanInteract()){Suspend();return;}
            long now = NowMs;
            _round.AdvanceTime(now);
            var player = _round.Snapshot(PlayerSeat, now);
            _breakDraft.Active(player,PlayerSeat);
            _powerCue.Observe(player.Revision,player.LastAction,now);
            if (player.Phase == ArenaPhase.Finished) return;
            if (_botRevision != player.Revision)
            {
                _botRevision = player.Revision;
                _botAfter = now + 320;
            }
            if (now < _botAfter) return;

            // Veto opponents can each pass separately. No bot makes a power
            // move in a lesson. A passing bot cannot close the human window.
            if (player.Phase == ArenaPhase.VetoWindow)
            {
                for (int seat = 1; seat <= 3; seat++)
                {
                    var bot = _round.Snapshot(seat, now);
                    if (!Has(bot, ArenaActionKind.Pass)) continue;
                    SubmitBot(bot, ArenaActionKind.Pass, -1, now);
                    return;
                }
                return;
            }
            int active = player.ActiveSeat;
            if (active < 1 || active > 3) return;
            var current = _round.Snapshot(active, now);
            if (Has(current, ArenaActionKind.ChooseTrump))
            {
                var counts = new int[4];
                foreach (int card in current.Hand) counts[HokmGame.SuitOf(card)]++;
                int best = -1;
                for (int suit = 0; suit < counts.Length; suit++)
                    if (suit != current.RejectedTrump && (best < 0 || counts[suit] > counts[best]))
                        best = suit;
                if (best >= 0) SubmitBot(current, ArenaActionKind.ChooseTrump, best, now);
            }
            else if (Has(current, ArenaActionKind.Pass))
                SubmitBot(current, ArenaActionKind.Pass, -1, now);
            else if (Has(current, ArenaActionKind.PlayCard) && current.LegalCards.Length > 0)
            {
                int card = current.LegalCards[0];
                foreach (int legal in current.LegalCards) card = Math.Min(card, legal);
                SubmitBot(current, ArenaActionKind.PlayCard, card, now);
            }
        }

        private void SubmitBot(ArenaSeatSnapshot bot, ArenaActionKind kind, int value, long now) =>
            _round.Submit(bot.YourSeat, Guid.NewGuid(), bot.Revision, kind, value, now);

        private static bool Has(ArenaSeatSnapshot view, ArenaActionKind kind) =>
            ArenaPresentationPolicy.Has(view,kind);

        private static bool IsPower(ArenaActionKind kind) =>
            ArenaPresentationPolicy.IsPower(kind);

        private void Choose(ArenaSeatSnapshot view, ArenaActionKind kind, int value)
        {
            if(!CanInteract()||
                !ArenaPresentationPolicy.CanConfirm(view,PlayerSeat,view.Revision,kind,value))return;
            if(kind!=ArenaActionKind.BreakSuit)_breakDraft.Reset();
            _pending = kind;
            _pendingRevision = view.Revision;
            _pendingValue = value;
            _denied = false;
        }

        private void SendPending()
        {
            if (_round == null || !_pending.HasValue) return;
            if(!CanInteract()){Suspend();return;}
            long now=NowMs;
            var fresh=_round.Snapshot(PlayerSeat,now);
            if(!ArenaPresentationPolicy.CanConfirm(fresh,PlayerSeat,_pendingRevision,_pending.Value,_pendingValue))
            {_denied=true;ClearPending();return;}
            var result = _round.Submit(PlayerSeat, Guid.NewGuid(), _pendingRevision,
                _pending.Value, _pendingValue, now);
            _denied = result.Status != ArenaActionStatus.Accepted;
            ClearPending();
        }

        internal void Draw(GUIStyle heading, GUIStyle body, bool persian,SafeAreaFrame frame)
        {
            if(!CanOpen){IsOpen=false;ReturnToSelection();return;}
            if(!CanInteract()||!HandGridPolicy.CanFitSingleTarget(frame,Screen.dpi))
            {SuspendForUnavailableViewport();return;}
            var touch=HandGridPolicy.Create(frame,13,Screen.dpi);_controlHeight=touch.CardHeight;
            int columns=Math.Min(4,touch.Columns);
            if (_copy == null)
            {
                _copy = new GUIStyle(body) { wordWrap = true, padding = new RectOffset(5, 5, 0, 0) };
                _cardDark = new GUIStyle(body);
                _cardDark.normal.textColor = new Color32(238, 241, 250, 255);
                _cardRed = new GUIStyle(_cardDark);
                _cardRed.normal.textColor = new Color32(255, 135, 144, 255);
            }

            Line("title", "Arena practice", heading, persian, 52);
#if UNITY_EDITOR
            Line("sandbox", "Experimental · Editor only · no online rewards", _copy, persian);
#else
            Line("qa-sandbox", "OFFLINE QA · no online rewards", _copy, persian);
#endif
            if (Button("exit", "Back to local options", persian))
            {
                IsOpen = false;
                ReturnToSelection();
                return;
            }

            if (_round == null)
            {
                if (Button(_showTutorial ? "hide-guide" : "show-guide", _showTutorial ? "Hide guide" : "Show guide", persian))
                    _showTutorial = !_showTutorial;
                if (_showTutorial) DrawTutorial(persian);
                if(_suspendedNotice)Line("qa-resume","Lesson cleared after suspension. Select a lesson again.",_copy,persian,48);
                DrawEffectsToggle(persian);
                if (Button("start-hakem", "Train as Hakem", persian)) Start(false);
                if (Button("start-veto", "Train against the Hakem", persian)) Start(true);
                if (_denied) Line("unavailable", "The training round could not be created.", _copy, persian);
                return;
            }

            var view = _round.Snapshot(PlayerSeat, NowMs);
            if (_pending.HasValue&&!ArenaPresentationPolicy.CanConfirm(view,PlayerSeat,_pendingRevision,_pending.Value,_pendingValue))
            {_denied=true;ClearPending();}
            DrawPublicState(view, persian);
            if (view.Phase == ArenaPhase.Finished)
            {
                Line(view.WinnerTeam == 0 ? "won" : "lost", view.WinnerTeam == 0 ? "Your team won." : "The other team won.", _copy, persian);
                if (Button("again", "Choose another lesson", persian)) ReturnToSelection();
                return;
            }

            DrawHand(view, persian,columns);
            DrawActions(view, persian);
            if (_denied) Line("rejected", "Action unavailable. Select again on the current turn.", _copy, persian);
            DrawEffectsToggle(persian);
        }

        private void DrawTutorial(bool persian)
        {
            Line("practice-note", "Four seats: you and three local practice bots.", _copy, persian);
            Line("guide-veto", "Veto · 1 charge · opponents reject the proposed trump.", _copy, persian, 48);
            Line("guide-delegate", "Delegate · 1 charge · let your partner choose trump.", _copy, persian, 48);
            Line("guide-lead", "Transfer lead · 1 charge · let your partner lead.", _copy, persian, 48);
            Line("guide-break", "Break suit · 2 charges · play an off-suit card.", _copy, persian, 48);
            Line("guide-confirm", "Check the timer and confirm your selection.", _copy, persian, 42);
        }

        private void DrawEffectsToggle(bool persian)
        {
            bool on = EffectsEnabled;
            if (Button(on ? "effects-on" : "effects-off", on ? "Power effects: on" : "Power effects: off", persian))
                PlayerPrefs.SetInt(EffectsPreference, on ? 0 : 1);
            if (ReducedMotion)
                Line("reduced", "Reduced motion is active.", _copy, persian);
        }

        private void DrawPublicState(ArenaSeatSnapshot view, bool persian)
        {
            string phase = view.Phase.ToString();
            Line(phase, phase switch
            {
                "ChooseTrump" => "Choose trump",
                "VetoWindow" => "Trump veto window",
                "ChooseAfterVeto" => "Choose a different trump after veto",
                "OpeningWindow" => "Opening lead window",
                "Playing" => "Play a card",
                _ => "Round finished"
            }, _copy, persian);
            NumberLine("charges", "Charges", view.YourCharges, persian);
            if (view.Phase != ArenaPhase.Finished)
            {
                int seconds = ArenaPresentationPolicy.SecondsRemaining(view);
                NumberLine("seconds", "Seconds", seconds, persian);
            }
            if (view.ActiveSeat >= 0)
                NumberLine("current-seat", "Current seat", view.ActiveSeat + 1, persian);
            NumberLine("your-tricks", "Your team's tricks", view.Team0Tricks, persian);
            NumberLine("their-tricks", "Other team's tricks", view.Team1Tricks, persian);
            int trump = view.Trump >= 0 ? view.Trump : view.ProposedTrump;
            if ((uint)trump < 4)
            {
                Line(view.Trump >= 0 ? "trump" : "trump-proposed",
                    view.Trump >= 0 ? "Trump" : "Proposed trump", _copy, persian, 27);
                Line(SuitKeys[trump], SuitKeys[trump], _copy, persian, 27);
            }
            if (view.Trick.Length > 0) DrawTrick(view.Trick, "current-trick", "Current trick", persian);
            else if (view.LastTrick.Length > 0) DrawTrick(view.LastTrick, "last-trick", "Previous trick", persian);
            if (view.LastAction is ArenaActionReceipt action && IsPower(action.Kind))
            {
                Color old = GUI.contentColor;
                try
                {
                    if (_powerCue.Highlight(view.Revision,view.LastAction,NowMs,EffectsEnabled,ReducedMotion))
                        GUI.contentColor = new Color32(134, 228, 220, 255);
                    NumberLine("seat", "Seat", action.Seat + 1, persian);
                    Line(action.Kind.ToString(), ActionText(action.Kind), _copy, persian);
                }
                finally { GUI.contentColor = old; }
            }
        }

        private void DrawTrick(ArenaCardPlay[] trick, string key, string label, bool persian)
        {
            Line(key, label, _copy, persian, 27);
            GUILayout.BeginHorizontal();
            for (int i = 0; i < trick.Length; i++)
            {
                var play = trick[persian ? trick.Length - 1 - i : i];
                GUILayout.BeginVertical();
                NumberLine("seat", "Seat", play.Seat + 1, persian, 25);
                Rect card = GUILayoutUtility.GetRect(0, 50, GUILayout.ExpandWidth(true));
                DrawFace(card, play.Card, false, true);
                GUILayout.EndVertical();
            }
            GUILayout.EndHorizontal();
        }

        private void DrawHand(ArenaSeatSnapshot view, bool persian,int columns)
        {
            if (view.Hand.Length == 0) return;
            Line("your-hand", "Your hand", _copy, persian, 32);
            bool canBreak = Has(view, ArenaActionKind.BreakSuit);
            bool usingBreak=_breakDraft.Active(view,PlayerSeat);
            if (canBreak && Button(usingBreak ? "break-cancel" : "guide-break",
                    usingBreak ? "Cancel break suit" : "Break suit · 2 charges", persian))
            {
                bool arm=!usingBreak;
                ClearPending();
                usingBreak=arm&&_breakDraft.TryArm(view,PlayerSeat);
            }
            for (int first = 0; first < view.Hand.Length; first += columns)
            {
                int count = Math.Min(columns, view.Hand.Length - first);
                GUILayout.BeginHorizontal();
                for (int i = 0; i < count; i++)
                {
                    int card = view.Hand[first + (persian ? count - 1 - i : i)];
                    bool legal = ArenaPresentationPolicy.CanConfirm(view,PlayerSeat,view.Revision,
                        usingBreak?ArenaActionKind.BreakSuit:ArenaActionKind.PlayCard,card);
                    bool selected = _pendingRevision == view.Revision && _pendingValue == card &&
                        (_pending == ArenaActionKind.PlayCard || _pending == ArenaActionKind.BreakSuit);
                    Rect area = GUILayoutUtility.GetRect(0, _controlHeight, GUILayout.ExpandWidth(true));
                    bool original = GUI.enabled;
                    GUI.enabled = original && legal;
                    if (GUI.Button(area, GUIContent.none))
                        Choose(view, usingBreak ? ArenaActionKind.BreakSuit : ArenaActionKind.PlayCard, card);
                    GUI.enabled = original;
                    DrawFace(area, card, selected, legal);
                }
                GUILayout.EndHorizontal();
            }
        }

        private void DrawActions(ArenaSeatSnapshot view, bool persian)
        {
            if (view.AvailableActions.Length == 0)
                Line("wait", "Waiting for another seat.", _copy, persian);
            if (Has(view, ArenaActionKind.ChooseTrump))
            {
                for (int suit = 0; suit < SuitKeys.Length; suit++)
                {
                    if (suit == view.RejectedTrump) continue;
                    if (Button(SuitKeys[suit], SuitKeys[suit], persian)) Choose(view, ArenaActionKind.ChooseTrump, suit);
                }
            }
            foreach (ArenaActionKind action in view.AvailableActions)
            {
                if (action == ArenaActionKind.ChooseTrump || action == ArenaActionKind.PlayCard || action == ArenaActionKind.BreakSuit)
                    continue;
                if (Button(action.ToString(), ActionText(action), persian))
                    Choose(view, action, -1);
            }
            if (!_pending.HasValue||!ArenaPresentationPolicy.CanConfirm(view,PlayerSeat,_pendingRevision,_pending.Value,_pendingValue)) return;
            var kind = _pending.Value;
            Line(kind.ToString(), ActionText(kind), _copy, persian);
            if (kind == ArenaActionKind.ChooseTrump)
                Line(SuitKeys[_pendingValue], SuitKeys[_pendingValue], _copy, persian);
            else if (ArenaPresentationPolicy.TryConfirmationCard(view,PlayerSeat,_pendingRevision,kind,_pendingValue,out int card))
            {
                // Selection is not communicated solely by a color change in
                // the possibly scrolled hand; retain the exact card here.
                Rect preview=GUILayoutUtility.GetRect(0,_controlHeight,GUILayout.ExpandWidth(true));
                DrawFace(preview,card,true,true);
                string suit=SuitKeys[HokmGame.SuitOf(card)];
                Line(suit,suit,_copy,persian,27);
            }
            if (Button("confirm", "Confirm selection", persian)) SendPending();
            if (Button("clear", "Clear selection", persian)) ClearPending();
        }

        private static string ActionText(ArenaActionKind kind) => kind switch
        {
            ArenaActionKind.ChooseTrump => "Choose trump",
            ArenaActionKind.DelegateTrump => "Delegate trump · 1 charge",
            ArenaActionKind.VetoTrump => "Veto proposed trump · 1 charge",
            ArenaActionKind.TransferLead => "Transfer lead · 1 charge",
            ArenaActionKind.BreakSuit => "Break suit · 2 charges",
            ArenaActionKind.PlayCard => "Play selected card",
            _ => "Pass"
        };

        private void DrawFace(Rect area, int card, bool selected, bool active)
        {
            if (Event.current.type != EventType.Repaint) return;
            var old = GUI.color;
            try
            {
                if (selected) GUI.color = new Color32(65, 133, 121, 255);
                else if (!active) GUI.color = new Color32(180, 182, 196, 255);
                GUI.Box(area, GUIContent.none);
                GUI.color = active ? old : old * new Color(1f, 1f, 1f, .78f);
                _faces.Draw(area, card, _cardDark, _cardRed);
            }
            finally { GUI.color = old; }
        }

        private bool Button(string key, string english, bool persian)
        {
            bool translated = persian && Labels.HasLabel(key);
            bool pressed = GUILayout.Button(translated ? "" : english, GUILayout.Height(_controlHeight));
            if (translated && Event.current.type == EventType.Repaint)
                Labels.TryDraw(GUILayoutUtility.GetLastRect(), _copy.normal.textColor, key);
            return pressed;
        }

        private void Line(string key, string english, GUIStyle style, bool persian, int height = 36)
        {
            Rect area = GUILayoutUtility.GetRect(0, height, GUILayout.ExpandWidth(true));
            if (Event.current.type == EventType.Repaint &&
                !(persian && Labels.TryDraw(area, style.normal.textColor * GUI.contentColor, key)))
                GUI.Label(area, english, style);
        }

        private void NumberLine(string key, string english, int value, bool persian, int height = 26)
        {
            Rect area = GUILayoutUtility.GetRect(0, height, GUILayout.ExpandWidth(true));
            if (Event.current.type != EventType.Repaint) return;
            if (persian && Labels.HasLabel(key) && _numbers.HasLabel("n" + value))
            {
                Labels.TryDraw(new Rect(area.x + area.width * .34f, area.y, area.width * .66f, area.height),
                    _copy.normal.textColor, key);
                _numbers.TryDraw(new Rect(area.x, area.y, area.width * .33f, area.height),
                    _copy.normal.textColor, "n" + value);
                return;
            }
            GUI.Label(area, english + " " + value, _copy);
        }
    }
}
#endif
