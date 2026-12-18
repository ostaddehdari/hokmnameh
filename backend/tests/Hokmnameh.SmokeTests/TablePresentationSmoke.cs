using Hokmnameh.Core;
using Hokmnameh.Unity;

internal static class TablePresentationSmoke
{
    internal static void Run(Action<bool,string> assert)
    {
        foreach(bool fresh in new[]{false,true})
        foreach(bool seat in new[]{false,true})
        foreach(bool enabled in new[]{false,true})
        {
            bool expected=fresh&&seat&&enabled;
            assert(CutDraftPolicy.CanEdit("round:version",fresh,seat,enabled)==expected&&
                CutDraftPolicy.MaySend("round:version",fresh,seat,enabled,26)==expected,
                "cut drag and send require authoritative scope, local seat, enabled UI");
        }
        assert(!CutDraftPolicy.MaySend("",true,true,true,26)&&!CutDraftPolicy.MaySend("x",true,true,true,0)&&
            !CutDraftPolicy.MaySend("x",true,true,true,52)&&CutDraftPolicy.FromGrip(10,110,-1,26)==1&&
            CutDraftPolicy.FromGrip(10,110,60,1)==26&&CutDraftPolicy.FromGrip(10,110,999,26)==51&&
            CutDraftPolicy.FromGrip(10,10,10,26)==26&&CutDraftPolicy.FromGrip(10,110,double.NaN,26)==26,
            "cut draft bounded, malformed geometry inert, unknown scope and invalid commands denied");
        assert(TableProjectionPolicy.ElevationDegrees==75&&TableProjectionPolicy.Foreshortening>.96f&&
            TableProjectionPolicy.WidthAt(0)<TableProjectionPolicy.WidthAt(.5f)&&TableProjectionPolicy.WidthAt(.5f)<TableProjectionPolicy.WidthAt(1),
            "75-degree perspective has bounded near/far depth");
        foreach(float width in new[]{280f,360f,520f,720f})
        {
            var center=TableProjectionPolicy.Project(width/2,122.5f,width,245,.5f,.5f);
            var left=TableProjectionPolicy.Project(width/2,122.5f,width,245,.18f,.5f);
            var right=TableProjectionPolicy.Project(width/2,122.5f,width,245,.82f,.5f);
            var far=TableProjectionPolicy.Project(width/2,122.5f,width,245,.5f,.24f);
            var near=TableProjectionPolicy.Project(width/2,122.5f,width,245,.5f,.78f);
            assert(center.X==width/2&&center.Y==122.5f&&left.X>0&&right.X<width&&
                Math.Abs(left.X+right.X-width)<.01f&&far.Y>0&&far.Y<center.Y&&near.Y>center.Y&&near.Y<245,
                "seat-relative geometry stays symmetric and within synthetic table bounds");
        }
        var reactions=new ReactionAuthorityFence();
        long old=reactions.Generation;
        assert(reactions.Accept(old,true)&&!reactions.Accept(old,false),"reaction read requires current room authority");
        reactions.Invalidate();long current=reactions.Generation;
        assert(!reactions.Accept(old,true)&&reactions.Accept(current,true),"late result reaction read/write acknowledgement cannot replace recovery generation");
        reactions.Invalidate();
        assert(!reactions.Accept(old,true)&&!reactions.Accept(current,true),"reopen and authority loss reject stale tickets without replay");
        Console.WriteLine("PASS: S09-W03-T03 result reaction authority loss and late response fence");

        var timeline=new DealAnimationTimeline();
        timeline.NotePendingCut();timeline.Observe(2,0,E04DealPlan.Cursor(0),26,GamePhase.ChoosingTrump,false,false,100,1,2);
        assert(timeline.At(100.01).Cue==DealMotionCue.Shuffle,"verified cut transition may show decorative shuffle");
        timeline.Observe(2,0,E04DealPlan.Cursor(1),26,GamePhase.DealingFinal,false,false,102,2,2);
        timeline.Observe(2,0,E04DealPlan.Cursor(0),26,GamePhase.ChoosingTrump,false,false,102.1,3,2);
        assert(timeline.At(102.2).Cue==DealMotionCue.None,"older cursor cannot replay or retain packet animation");
        timeline.Observe(1,0,E04DealPlan.Cursor(0),26,GamePhase.ChoosingTrump,false,false,103,4,2);
        assert(timeline.At(103.1).Cue==DealMotionCue.None,"older round cannot rewind same seat timeline");
        timeline.Observe(2,0,E04DealPlan.Cursor(2),26,GamePhase.Playing,false,false,double.NaN,5,2);
        timeline.Observe(2,0,E04DealPlan.Cursor(2),26,GamePhase.Playing,false,false,104,6,2);
        assert(timeline.At(104.1).Cue==DealMotionCue.None,"invalid clock requires clean baseline");
        Console.WriteLine("PASS: table geometry, cut authority and stale presentation timeline (headless)");
    }
}
