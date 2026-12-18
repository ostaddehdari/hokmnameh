using Hokmnameh.Api;

internal static class RankedSkillShadowSmoke
{
    internal static void Run(Action<bool,string> assert)
    {
        var t=new DateTimeOffset(2035,1,1,0,0,0,TimeSpan.Zero);
        var ids=Enumerable.Range(0,4).Select(_=>Guid.NewGuid()).ToArray();
        var policy=new RankedSkillShadowPolicy("synthetic-shadow-v1",100,1,20,.9,1,.15);
        var seeds=ids.Select(id=>new RankedSkillShadowSeed(id,new(0,10),t)).ToArray();
        var seats=ids.Select((id,i)=>new RoyalResultSeat(id,i/2,true,true,false)).ToArray();
        RankedSkillShadowObservation Match(DateTimeOffset start,int winner,bool approved=true,bool bot=false)
        {
            var result=new RoyalAdjudicatedMatch(Guid.NewGuid(),Guid.NewGuid(),RoyalMatchMode.Ranked,RoyalAdjudicationStatus.Final,
                start,start.AddMinutes(2),winner,seats);
            return new(new(result,"fixture-only",bot,Guid.NewGuid(),1,new string('a',64)),approved?Guid.NewGuid():null,approved);
        }
        var first=Match(t.AddMinutes(1),0);var second=Match(t.AddMinutes(5),1);
        var run=RankedSkillShadowReplay.Run(policy,seeds,[first,second])!;
        assert(run.Applied==2&&run.Observed==2&&run.BrierScore is >.25 and <1&&
            run.Matches[0].PredictedTeam0==.5&&run.Matches[0].Changes.All(x=>
                x.After.Mean==(seats.Single(s=>s.AccountId==x.Account).Team==0?10:-10)&&x.After.Uncertainty==9),
            "shadow skill derives direction/uncertainty from independent skill and adjudicated outcome only");
        assert(run.Final.Values.Sum(x=>x.Mean)<1e-8&&run.Final.Values.Sum(x=>x.Mean)>-1e-8&&
            RankedSkillShadowReplay.Run(policy,seeds.Reverse().ToArray(),[second,first])!.Final.All(x=>x.Value==run.Final[x.Key]),
            "shadow replay deterministic under input reorder; no cups or paid advantage");
        var bot=Match(t.AddMinutes(9),0,bot:true);var held=Match(t.AddMinutes(12),1,approved:false);
        var guarded=RankedSkillShadowReplay.Run(policy,seeds,[bot,held])!;
        assert(guarded.Applied==0&&guarded.Held==1&&guarded.Excluded==1&&guarded.BrierScore==null&&
            guarded.Final.Values.All(x=>x.Mean==0&&x.Uncertainty==10),"bot and unreviewed results never alter shadow skill or fabricate calibration");
        assert(RankedSkillShadowReplay.Run(policy,seeds,[first,first])==null&&
            RankedSkillShadowReplay.Run(policy,seeds,[first,second with{IndependentReviewReceipt=first.IndependentReviewReceipt}])==null,
            "duplicate match/result/independent review evidence rejected");
        var overlap=Match(t.AddMinutes(2),1);
        assert(RankedSkillShadowReplay.Run(policy,seeds,[first,overlap])!.Matches[1].Disposition==RankedSkillShadowDisposition.MissingOrOverlappingSeed&&
            RankedSkillShadowReplay.Run(policy,seeds.Take(3).ToArray(),[first])!.Applied==0,
            "missing or overlapping prior snapshots prevent partial rating changes");
        var extreme=ids.Select((id,i)=>new RankedSkillShadowSeed(id,new(i<2?-300:300,1),t)).ToArray();
        var surprise=RankedSkillShadowReplay.Run(policy,extreme,[first])!;
        assert(surprise.Matches[0].UnexpectedWinner==true&&surprise.Applied==1,"unlikely outcome is an observation, not automatic sanction");
        assert(RankedSkillShadowReplay.Run(policy with{LearningStep=double.NaN},seeds,[first])==null,"invalid model cannot run");
        Console.WriteLine("PASS: S07-W01-T02 independent shadow skill replay; review, bot, stale, duplicate, no economy and calibration denominator tested");
    }
}
