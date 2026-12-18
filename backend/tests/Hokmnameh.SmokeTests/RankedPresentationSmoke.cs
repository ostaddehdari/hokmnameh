using Hokmnameh.Unity;
using Stage = Hokmnameh.Unity.RankedRehearsalSession.Stage;
using Link = Hokmnameh.Unity.RankedRehearsalSession.Link;
using Ready = Hokmnameh.Unity.RankedLobbyPresentation.ReadyState;

internal static class RankedPresentationSmoke
{
    internal static void Run(Action<bool, string> assert)
    {
        RankedClientGlueSmoke.Run(assert);
        var now = DateTimeOffset.UnixEpoch.AddMinutes(100);
        var duo = new RankedRehearsalSession(true);
        duo.Join(now);
        assert(duo.Read(now).Stage == Stage.Setup, "Duo queue requires bilateral acceptance");
        duo.Invite();
        duo.AnswerInvite(true);
        assert(duo.Read(now).Stage == Stage.InvitePending, "inviter cannot accept on partner behalf");
        duo.SelectSeat(3);
        assert(duo.Read(now).Seat == 0, "third seat cannot join Duo");
        duo.SelectSeat(2);
        duo.ChangeLink(Link.Disconnected);
        duo.AnswerInvite(true);
        assert(duo.Read(now).Stage == Stage.InvitePending, "disconnected invite cannot answer");
        duo.ChangeLink(Link.Current);
        duo.AnswerInvite(false);
        assert(duo.Read(now).Stage == Stage.InviteDeclined, "partner refusal visible");
        var withdrawn = new RankedRehearsalSession(true);
        withdrawn.Invite(); withdrawn.WithdrawInvite();
        assert(withdrawn.Read(now).Stage == Stage.InviteWithdrawn, "withdrawal visible");

        duo = new RankedRehearsalSession(true);
        duo.Invite(); duo.SelectSeat(2); duo.AnswerInvite(true); duo.SelectSeat(0); duo.Join(now);
        var q = duo.Read(now.AddSeconds(11));
        assert(q.Stage == Stage.Queue && q.Queue.WaitedSeconds == 11 && q.Queue.ShowWiderSearch && q.Queue.CanCancel, "actual local queue elapsed/wider search/no-penalty cancel");
        duo.ChangeLink(Link.Error);
        assert(duo.Read(now.AddSeconds(12)).Queue.WaitedSeconds == null && !duo.Read(now).Queue.CanCancel, "error hides stale wait and disables cancel");
        duo.Cancel();
        duo.ChangeLink(Link.Current);
        assert(duo.Read(now).Stage == Stage.Queue, "disconnected cancel has no side effect");
        duo.Cancel();
        assert(duo.Read(now).Stage == Stage.Cancelled, "pre-ready cancel is explicit");

        var solo = new RankedRehearsalSession(false);
        solo.Join(now); solo.Offer(now);
        for (int seat = 0; seat < 4; seat++)
        {
            solo.SelectSeat(seat); solo.AnswerReady(true, now.AddSeconds(1));
            solo.AnswerReady(true, now.AddSeconds(1));
            assert(solo.Read(now.AddSeconds(1)).Ready.ReadyCount == seat + 1, "independent Ready seat and duplicate guarded");
        }
        assert(solo.Read(now.AddSeconds(25)).Ready.State == Ready.AllReady && !solo.Read(now).CanRequeue, "all ready is terminal, allocates no live room");
        var declined = new RankedRehearsalSession(false);
        declined.Join(now); declined.Offer(now); declined.AnswerReady(true, now);
        declined.SelectSeat(1); declined.AnswerReady(false, now.AddSeconds(2));
        assert(declined.Read(now.AddSeconds(2)).Ready.State == Ready.Declined && declined.Read(now).CanRequeue, "accepted member may retry after another decline");
        declined.ChangeLink(Link.Disconnected);
        assert(!declined.Read(now).CanRequeue && declined.Read(now).Ready.State == Ready.Unavailable, "disconnect masks ready and retry");
        declined.Requeue(now);
        declined.ChangeLink(Link.Current); declined.Requeue(now.AddSeconds(3));
        assert(declined.Read(now.AddSeconds(3)).Stage == Stage.Queue, "retry resumes queue safely");
        var timeout = new RankedRehearsalSession(false);
        timeout.Join(now); timeout.Offer(now);
        assert(timeout.Read(now.AddSeconds(19)).Ready.SecondsRemaining == 1, "Ready deadline uses sample elapsed");
        timeout.AnswerReady(true, now.AddSeconds(20));
        assert(timeout.Read(now.AddSeconds(20)).Ready.State == Ready.Expired && timeout.Read(now.AddSeconds(20)).Ready.ReadyCount == 0, "late ready cannot alter expired offer");

        var unknown = RankedLobbyPresentation.Queue(null, now, 0, true, false, true);
        assert(unknown.WaitedSeconds == null && unknown.CanCancel, "unknown wait remains unknown without fake ETA");
        var stale = RankedLobbyPresentation.Ready(Ready.Pending, 2, now.AddSeconds(20), now, 5, false, false, true);
        assert(stale.State == Ready.Unavailable && stale.ReadyCount == null && !stale.CanAnswer, "stale ready projection masks details");
    }
}
