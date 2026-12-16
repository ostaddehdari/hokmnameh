#if UNITY_EDITOR
using System;
using UnityEngine;

namespace Hokmnameh.Unity
{
    public sealed partial class Launcher
    {
        private readonly RankedEditorRehearsal _rankedRehearsal = new RankedEditorRehearsal();

        private void OpenRankedRehearsal(bool duo)
        {
            if (_mode != Mode.Menu || _rankedRehearsal.IsOpen) return;
            _toolsScroll = Vector2.zero;
            _rankedRehearsal.Open(duo);
            SyncLobby();
        }

        private bool AdvanceRankedRehearsal()
        {
            if (!_rankedRehearsal.IsOpen) return false;
            if (_rankedRehearsal.Tick())
            {
                SyncLobby();
                _lobby?.RestoreRankedPreview();
            }
            return true;
        }
    }

    // This local controller owns only an Editor rehearsal. Its data never comes
    // from a game account, and a completed Ready check cannot allocate a room.
    internal sealed class RankedRehearsalSession
    {
        internal enum Stage { Setup, InvitePending, InviteAccepted, InviteDeclined, InviteWithdrawn, Queue, Ready, Cancelled }
        internal enum Link { Current, Disconnected, Error }
        internal readonly struct Sample
        {
            internal readonly Stage Stage;
            internal readonly Link Link;
            internal readonly bool Duo;
            internal readonly int Seat;
            internal readonly RankedLobbyPresentation.QueueView Queue;
            internal readonly RankedLobbyPresentation.ReadyView Ready;
            internal readonly bool SeatAnswered, CanRequeue;

            internal Sample(Stage stage, Link link, bool duo, int seat,
                RankedLobbyPresentation.QueueView queue, RankedLobbyPresentation.ReadyView ready,
                bool seatAnswered, bool canRequeue)
            {
                Stage = stage;
                Link = link;
                Duo = duo;
                Seat = seat;
                Queue = queue;
                Ready = ready;
                SeatAnswered = seatAnswered;
                CanRequeue = canRequeue;
            }
        }

        private static readonly TimeSpan WiderAfter = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan ReadyWindow = TimeSpan.FromSeconds(20);
        private readonly bool[] _ready = new bool[4];
        private readonly bool _duo;
        private Stage _stage;
        private Link _link;
        private int _seat, _readyCount;
        private DateTimeOffset _joinedAt, _deadline;
        private RankedLobbyPresentation.ReadyState _readyState;

        internal RankedRehearsalSession(bool duo) => _duo = duo;

        internal Sample Read(DateTimeOffset now)
        {
            Expire(now);
            bool current = _link == Link.Current;
            bool pending = _stage == Stage.Ready && _readyState == RankedLobbyPresentation.ReadyState.Pending;
            bool canRequeue = _stage == Stage.Ready && !pending &&
                _readyState != RankedLobbyPresentation.ReadyState.AllReady && _ready[0] && (!_duo || _ready[2]);
            return new Sample(_stage, _link, _duo, _seat,
                RankedLobbyPresentation.Queue(_stage == Stage.Queue ? _joinedAt : null, now, 0,
                    current, _stage == Stage.Queue && now - _joinedAt >= WiderAfter, _stage == Stage.Queue),
                RankedLobbyPresentation.Ready(_readyState, _readyCount, _deadline, now, 0, current,
                    _ready[_seat], pending),
                _ready[_seat], canRequeue);
        }

        internal void Invite()
        {
            if (_duo && _seat == 0 && _stage is Stage.Setup or Stage.InviteDeclined or Stage.InviteWithdrawn)
                _stage = Stage.InvitePending;
        }

        internal void AnswerInvite(bool accept)
        {
            if (_stage == Stage.InvitePending && _seat == 2)
                _stage = accept ? Stage.InviteAccepted : Stage.InviteDeclined;
        }

        internal void WithdrawInvite()
        {
            if (_seat == 0 && _stage == Stage.InvitePending) _stage = Stage.InviteWithdrawn;
        }

        internal void SelectSeat(int seat)
        {
            if (seat < 0 || seat >= 4 || _link != Link.Current) return;
            if (_stage == Stage.Ready || (_duo && (_stage == Stage.InvitePending || _stage == Stage.InviteAccepted) &&
                (seat == 0 || seat == 2))) _seat = seat;
        }

        internal void Join(DateTimeOffset now)
        {
            if (_seat != 0 || _link != Link.Current ||
                (_duo ? _stage != Stage.InviteAccepted : _stage != Stage.Setup)) return;
            _joinedAt = now;
            _stage = Stage.Queue;
        }

        internal void Cancel()
        {
            if (_stage == Stage.Queue && _link == Link.Current) _stage = Stage.Cancelled;
        }

        internal void Offer(DateTimeOffset now)
        {
            if (_stage != Stage.Queue || _link != Link.Current) return;
            Array.Clear(_ready, 0, _ready.Length);
            _readyCount = 0;
            _readyState = RankedLobbyPresentation.ReadyState.Pending;
            _deadline = now + ReadyWindow;
            _stage = Stage.Ready;
        }

        internal void AnswerReady(bool accept, DateTimeOffset now)
        {
            Expire(now);
            if (_stage != Stage.Ready || _link != Link.Current || _ready[_seat] ||
                _readyState != RankedLobbyPresentation.ReadyState.Pending) return;
            if (!accept)
            {
                _readyState = RankedLobbyPresentation.ReadyState.Declined;
                return;
            }
            _ready[_seat] = true;
            if (++_readyCount == _ready.Length) _readyState = RankedLobbyPresentation.ReadyState.AllReady;
        }

        internal void ChangeLink(Link link) => _link = link;

        internal void Requeue(DateTimeOffset now)
        {
            if (!Read(now).CanRequeue || _link != Link.Current) return;
            _seat = 0;
            _stage = Stage.Queue;
        }

        private void Expire(DateTimeOffset now)
        {
            if (_stage == Stage.Ready && _readyState == RankedLobbyPresentation.ReadyState.Pending && now >= _deadline)
                _readyState = RankedLobbyPresentation.ReadyState.Expired;
        }
    }

    internal sealed class RankedEditorRehearsal
    {
        private readonly MatchStatusFa _labels = new MatchStatusFa("RankedRehearsalFa", 5f);
        private RankedRehearsalSession _session;
        private RankedRehearsalSession.Sample _sample;
        private Action _pending;
        private bool _close, _persian;

        internal bool IsOpen => _session != null;
        private static DateTimeOffset Now => DateTimeOffset.UnixEpoch.AddSeconds(Time.realtimeSinceStartupAsDouble);

        internal void Open(bool duo)
        {
            _session = new RankedRehearsalSession(duo);
            _sample = _session.Read(Now);
        }

        internal bool Tick()
        {
            if (_close)
            {
                _close = false;
                _pending = null;
                _session = null;
                return true;
            }
            var pending = _pending;
            _pending = null;
            pending?.Invoke();
            _sample = _session.Read(Now);
            return false;
        }

        internal void Draw(GUIStyle title, GUIStyle body, bool persian)
        {
            _persian = persian;
            if (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Escape)
            {
                Event.current.Use();
                _close = true;
            }
            Line(_sample.Duo ? "duo" : "solo", _sample.Duo ? "Duo rehearsal" : "Solo rehearsal", title, 52);
            Line("local", "Offline Editor rehearsal", body);

            if (_sample.Link != RankedRehearsalSession.Link.Current)
            {
                bool disconnected = _sample.Link == RankedRehearsalSession.Link.Disconnected;
                Line(disconnected ? "disconnected" : "error", disconnected
                    ? "Simulated connection interruption" : "Simulated update failure", body);
                Line("unknown", "Current match status unavailable", body);
                Button("retry", "Refresh local status", () => _session.ChangeLink(RankedRehearsalSession.Link.Current));
            }
            else
            {
                switch (_sample.Stage)
                {
                    case RankedRehearsalSession.Stage.Queue: DrawQueue(body); break;
                    case RankedRehearsalSession.Stage.Ready: DrawReady(body); break;
                    case RankedRehearsalSession.Stage.Cancelled:
                        Line("cancelled", "Queue cancelled without penalty", body);
                        Retry();
                        break;
                    default: DrawSetup(body); break;
                }
            }
            GUILayout.Space(10);
            Button("back", "Back to Ranked", () => _close = true);
        }

        private void DrawSetup(GUIStyle body)
        {
            var phase = _sample.Stage;
            if (!_sample.Duo || phase == RankedRehearsalSession.Stage.InviteAccepted && _sample.Seat == 0)
            {
                if (_sample.Duo) Line("invite-accepted", "Both partners agreed", body);
                Button("join", "Join rehearsal queue", () => _session.Join(Now));
                return;
            }
            if (phase == RankedRehearsalSession.Stage.InviteAccepted)
            {
                Line("leader-joins", "The inviter can queue the Duo", body);
                ChooseSeat(0);
                return;
            }
            if (phase == RankedRehearsalSession.Stage.InvitePending)
            {
                Line("invite-pending", "Invitation pending", body);
                if (_sample.Seat == 0)
                {
                    ChooseSeat(2);
                    Button("withdraw", "Withdraw invitation", _session.WithdrawInvite);
                }
                else
                {
                    Button("accept", "Accept invitation", () => _session.AnswerInvite(true));
                    Button("decline", "Decline invitation", () => _session.AnswerInvite(false));
                    ChooseSeat(0);
                }
                return;
            }
            if (phase == RankedRehearsalSession.Stage.InviteDeclined)
            {
                Line("invite-declined", "Partner declined the invitation", body);
                Retry();
                return;
            }
            if (phase == RankedRehearsalSession.Stage.InviteWithdrawn)
                Line("invite-withdrawn", "Invitation withdrawn", body);
            Line("duo-only", "A Duo has two seats. Use a private table for larger groups.", body, 46);
            Button("invite", "Invite practice partner", _session.Invite);
        }

        private void DrawQueue(GUIStyle body)
        {
            if (_sample.Queue.WaitedSeconds is int seconds)
                NumberLine("wait", "Waiting", seconds, body);
            else Line("unknown", "Current match status unavailable", body);
            if (_sample.Queue.ShowWiderSearch)
                Line("wider", "Wider search within this format", body);
            Button("offer", "Simulate finding a match", () => _session.Offer(Now));
            if (_sample.Queue.CanCancel) Button("cancel", "Cancel queue", _session.Cancel);
            LinkControls();
        }

        private void DrawReady(GUIStyle body)
        {
            if (_sample.Ready.ReadyCount is int ready)
                Line($"ready-{ready}", $"Ready {ready}/4", body);
            switch (_sample.Ready.State)
            {
                case RankedLobbyPresentation.ReadyState.AllReady:
                    Line("complete", "All four confirmed. Rehearsal complete.", body);
                    Retry();
                    return;
                case RankedLobbyPresentation.ReadyState.Declined:
                    Line("ready-declined", "A seat declined", body);
                    RetryAfterReady();
                    return;
                case RankedLobbyPresentation.ReadyState.Expired:
                    Line("expired", "Ready window expired", body);
                    RetryAfterReady();
                    return;
            }
            if (_sample.Ready.SecondsRemaining is int seconds)
                NumberLine("remaining", "Seconds remaining", seconds, body);
            Line($"seat-{_sample.Seat}", $"Acting as seat {_sample.Seat + 1}", body);
            if (_sample.Ready.CanAnswer)
            {
                Button("ready", "I'm ready", () => _session.AnswerReady(true, Now));
                Button("decline-ready", "Decline match", () => _session.AnswerReady(false, Now));
            }
            else if (_sample.SeatAnswered) Line("answered", "This seat confirmed", body);
            GUILayout.BeginHorizontal();
            for (int seat = 0; seat < 4; seat++)
                if (seat != _sample.Seat) ChooseSeat(seat);
            GUILayout.EndHorizontal();
            LinkControls();
        }

        private void ChooseSeat(int seat) => Button($"use-{seat}", $"Act as seat {seat + 1}", () => _session.SelectSeat(seat));
        private void Retry() => Button("restart", "Start a new rehearsal", () => Open(_sample.Duo));

        private void RetryAfterReady()
        {
            if (_sample.CanRequeue) Button("requeue", "Return eligible ticket to queue", () => _session.Requeue(Now));
            Retry();
        }

        private void LinkControls()
        {
            Button("disconnect", "Simulate disconnect", () => _session.ChangeLink(RankedRehearsalSession.Link.Disconnected));
            Button("fail", "Simulate update failure", () => _session.ChangeLink(RankedRehearsalSession.Link.Error));
        }

        private void Button(string key, string english, Action press)
        {
            bool translated = _persian && _labels.HasLabel(key);
            if (GUILayout.Button(translated ? "" : english, GUILayout.Height(44))) _pending = press;
            if (translated && Event.current.type == EventType.Repaint)
                _labels.TryDraw(GUILayoutUtility.GetLastRect(), GUI.skin.button.normal.textColor, key);
        }

        private void Line(string key, string english, GUIStyle style, int height = 37)
        {
            var area = GUILayoutUtility.GetRect(0f, height, GUILayout.ExpandWidth(true));
            if (Event.current.type == EventType.Repaint &&
                !(_persian && _labels.TryDraw(area, style.normal.textColor, key))) GUI.Label(area, english, style);
        }

        private void NumberLine(string key, string english, int seconds, GUIStyle style)
        {
            var area = GUILayoutUtility.GetRect(0f, 37f, GUILayout.ExpandWidth(true));
            if (Event.current.type != EventType.Repaint) return;
            string value = seconds > 99 ? "n99plus" : MatchStatusFa.Number(seconds);
            if (!(_persian && _labels.TryDraw(area, style.normal.textColor, key, value)))
                GUI.Label(area, english + " " + (seconds > 99 ? "99+" : seconds.ToString()), style);
        }
    }
}
#endif
