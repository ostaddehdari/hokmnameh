#if UNITY_EDITOR || HOKM_HEADLESS_UI_TESTS
using System;

namespace Hokmnameh.Unity
{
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
            bool canRequeue = current && _stage == Stage.Ready && !pending &&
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
            if (_link == Link.Current && _duo && _seat == 0 && _stage is Stage.Setup or Stage.InviteDeclined or Stage.InviteWithdrawn)
                _stage = Stage.InvitePending;
        }

        internal void AnswerInvite(bool accept)
        {
            if (_link == Link.Current && _stage == Stage.InvitePending && _seat == 2)
                _stage = accept ? Stage.InviteAccepted : Stage.InviteDeclined;
        }

        internal void WithdrawInvite()
        {
            if (_link == Link.Current && _seat == 0 && _stage == Stage.InvitePending) _stage = Stage.InviteWithdrawn;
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

}
#endif
