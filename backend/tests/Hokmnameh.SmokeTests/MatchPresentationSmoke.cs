using Hokmnameh.Core;
using Hokmnameh.Unity;

internal static class MatchPresentationSmoke
{
    public static void Run(Action<bool, string> assert)
    {
        assert(MatchInputPolicy.CanAct(GamePhase.Playing, GamePhase.Playing, 2, 2, true, true, true), "current seat can play");
        assert(!MatchInputPolicy.CanAct(GamePhase.Playing, GamePhase.Playing, 2, 2, false, true, true), "stale snapshot cannot play");
        assert(!MatchInputPolicy.CanAct(GamePhase.Playing, GamePhase.Playing, 1, 2, true, true, true), "other seat cannot act");
        assert(!MatchInputPolicy.CanAct(GamePhase.ChoosingTrump, GamePhase.Playing, 2, 2, true, true, true), "wrong phase cannot play");
        assert(!MatchInputPolicy.CanAct(GamePhase.ChoosingTrump, GamePhase.ChoosingTrump, 2, 2, true, true, false), "disabled UI cannot choose trump");
        assert(!MatchInputPolicy.CanAct(GamePhase.ChoosingTrump, GamePhase.ChoosingTrump, 2, 2, false, true, true), "stale snapshot cannot choose trump");
        assert(MatchInputPolicy.CanConfirm(true, 17, new[] { 17, 18 }) &&
            !MatchInputPolicy.CanConfirm(true, 19, new[] { 17, 18 }) &&
            !MatchInputPolicy.CanConfirm(false, 17, new[] { 17 }) &&
            !MatchInputPolicy.CanConfirm(true, -1, new[] { -1 }), "confirmation requires an authorized legal card");

        double absent = double.NegativeInfinity;
        assert(!OnlineAuthorityFreshness.IsFresh(100, absent, absent, true, true),
            "open socket alone is not a fresh table");
        assert(OnlineAuthorityFreshness.IsFresh(120, absent, 100, true, true) &&
            !OnlineAuthorityFreshness.IsFresh(120.01, absent, 100, true, true),
            "live authority lease expires even while heartbeat succeeds");
        assert(!OnlineAuthorityFreshness.IsFresh(105, 100, 104, false, true),
            "new transport generation invalidates both authority timestamps");
        assert(OnlineAuthorityFreshness.IsFresh(106, 100, 105, true, false) &&
            !OnlineAuthorityFreshness.IsFresh(106.01, 100, 106, true, false),
            "HTTP fallback requires its own bounded verified read");
        assert(!OnlineAuthorityFreshness.IsFresh(99, 100, 101, true, true),
            "invalid future monotonic sample is not fresh");
        assert(!OnlineAuthorityFreshness.ShouldVerify(108, absent, 100, true, false, 104) &&
            OnlineAuthorityFreshness.ShouldVerify(108.01, absent, 100, true, false, 104) &&
            !OnlineAuthorityFreshness.ShouldVerify(109, absent, 100, true, false, 108) &&
            OnlineAuthorityFreshness.ShouldVerify(111, absent, 100, true, true, 108),
            "quiet socket is verified by bounded HTTP retry");
        assert(OnlineAuthorityFreshness.IsFresh(125, 124, 100, true, true),
            "authorized fresh read renews lease without requiring game progression");
        Console.WriteLine("PASS: S04-W02-T03 shared connection authority lease, stale live socket and HTTP fallback fences");

        var sponsorFence=new RoomProjectionFence();
        long oldSponsor=sponsorFence.Generation;
        assert(sponsorFence.Accept(oldSponsor,true)&&!sponsorFence.Accept(oldSponsor,false),
            "sponsor view does not survive absent room authority");
        sponsorFence.Invalidate();
        assert(!sponsorFence.Accept(oldSponsor,true)&&sponsorFence.Accept(sponsorFence.Generation,true),
            "new sponsor read cannot be overwritten by old transport generation");
        assert(!RoomProjectionFence.Matches(9,10,true)&&!RoomProjectionFence.Matches(10,10,false)&&
            RoomProjectionFence.Matches(10,10,true),
            "same terminal room/version and identity do not bypass authority generation");
        Console.WriteLine("PASS: S10-W02-T02/S11-W03-T02 room projection fence for sponsor and terminal coach recovery");

        int checkedCases = 0;
        for (int speed = 0; speed < DealAnimationTimeline.SpeedCount; speed++)
        foreach (int fps in new[] { 15, 30, 60, 120 })
        foreach (bool skip in new[] { false, true })
        {
            var timeline = new DealAnimationTimeline();
            timeline.NotePendingCut();
            timeline.Observe(1, 0, 0, 0, GamePhase.Waiting, false, false, 4, 0, speed);
            timeline.Observe(1, 0, E04DealPlan.Cursor(0), 17, GamePhase.ChoosingTrump, false, false, 5, 1, speed);
            if ((timeline.At(5).Cue == DealMotionCue.Shuffle) != (speed > 0))
                throw new Exception("Unexpected motion for speed " + speed);
            timeline.Observe(1, 0, E04DealPlan.Cursor(2), 17, GamePhase.Playing, false, false, 6, fps, speed);
            int last = -1;
            for (int i = 0; i <= fps * 5; i++)
            {
                // Deliberately simulate a dropped frame window, not a real device FPS result.
                if (i > fps && i < fps * 2) continue;
                double time = 6 + (double)i / fps;
                if (skip && i == fps * 2) timeline.SkipNow(i + fps);
                var cue = timeline.At(time);
                if (cue.Cue == DealMotionCue.Packet)
                {
                    if (speed == 0 || cue.Stage < last || cue.Progress < 0 || cue.Progress > 1)
                        throw new Exception("Invalid presentation cue");
                    last = cue.Stage;
                }
                if (skip && i >= fps * 2 && cue.Cue != DealMotionCue.None)
                    throw new Exception("Skip left visible motion");
            }
            if (timeline.At(20).Cue != DealMotionCue.None) throw new Exception("Motion did not settle");
            checkedCases++;
        }
        assert(checkedCases == 32, "32 synthetic speed/FPS/skip cases including frame drops");
        // Verify a shared setting across each renderer, including the real
        // Cinematic mode (3) and corrupted preferences fail closed.
        for(int speed=-2;speed<=6;speed++)
        {
            int expected=speed is >=0 and <=3?speed:0;
            assert(DealAnimationTimeline.NormalizeSpeed(speed)==expected&&
                LobbyPresentationPolicy.MotionPreviewFraction(speed,0d,.9d)==(expected==0?1f:0f),
                "same motion preference across table, Crown and Arena");
        }
        foreach(int fps in new[]{15,30,60,120})
        foreach(int silent in new[]{0,-1,99})
        {
            var suppressed=new DealAnimationTimeline();
            double start=10d, frameTime=1d/fps;
            suppressed.Observe(1,0,E04DealPlan.Cursor(0),17,GamePhase.ChoosingTrump,false,true,start,1,3);
            assert(suppressed.At(start).Cue!=DealMotionCue.None,"cinematic mode is real motion");
            suppressed.Observe(1,0,E04DealPlan.Cursor(0),17,GamePhase.ChoosingTrump,false,true,start+frameTime,2,silent);
            assert(suppressed.At(start+frameTime).Cue==DealMotionCue.None,"reduced or corrupt preference consumes active motion");
            suppressed.Observe(1,0,E04DealPlan.Cursor(0),17,GamePhase.ChoosingTrump,false,true,start+2*frameTime,3,3);
            assert(suppressed.At(start+2*frameTime).Cue==DealMotionCue.None,"re-enabled preference never replays old packet");
        }
        Console.WriteLine("PASS: S12-W04-T04 four synthetic FPS shared preference suppression and no stale cue on re-enable");
        var invalid = new DealAnimationTimeline();
        invalid.NotePendingCut();
        invalid.Observe(1, 0, E04DealPlan.Cursor(0), 17, GamePhase.ChoosingTrump, false, false, 5, 1, 2);
        assert(invalid.At(5).Cue == DealMotionCue.Shuffle, "confirmed cut begins motion");
        invalid.Observe(1, 0, 99, 17, GamePhase.Playing, false, false, 5.01, 2, 2);
        assert(invalid.At(5.01).Cue == DealMotionCue.None, "bad cursor suppresses stale visual");
        invalid.Observe(1, 0, E04DealPlan.Cursor(2), 17, GamePhase.Playing, false, false, 5.02, 3, 2);
        assert(invalid.At(5.02).Cue == DealMotionCue.None, "recovered projection establishes fresh baseline without replay");
    }
}
