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
