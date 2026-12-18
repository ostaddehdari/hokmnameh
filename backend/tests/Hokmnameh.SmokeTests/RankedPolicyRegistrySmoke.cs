using Hokmnameh.Api;
using Npgsql;

internal static class RankedPolicyRegistrySmoke
{
    private static RankedPolicyDraft Draft(string version)=>new(version,"fixture-model","fixture-scale",
        100,1,30,"fixture-net",30,4,80,20,.03,
        [new(TimeSpan.Zero,.55),new(TimeSpan.FromSeconds(20),.56),new(TimeSpan.FromSeconds(45),.58),new(TimeSpan.FromSeconds(90),.60)],
        .60,true,45);

    internal static void Run(Action<bool,string> assert)
    {
        var p=Draft("synthetic-v1");
        assert(p.Build() is not null&&(p with {MaximumLossRatio=null}).Build() is null&&
            (p with {MixedEnabled=null}).Build() is null&&(p with {MixedEnabled=false,MixedAfterSeconds=null}).Build() is not null&&
            (p with {MaximumDuoMeanGap=null}).Build() is null,"missing threshold or scale prevents policy build; explicit Mixed disable permitted");
        assert(p.CanFormDuo(new(100,.5),new(130,.5),"fixture-scale")&&
            !p.CanFormDuo(new(100,.5),new(131,.5),"fixture-scale")&&
            !p.CanFormDuo(new(100,.5),new(101,.5),"different-scale"),"Duo gap is bound to named skill scale and explicit threshold");
        var now=new DateTimeOffset(2030,1,1,0,0,0,TimeSpan.Zero);
        RankedQueueMetric[] samples=[
            new(Guid.NewGuid(),"Solo","fixture","bronze",now,now.AddSeconds(10),RankedLineupKind.Solo4,true,.52),
            new(Guid.NewGuid(),"Solo","fixture","bronze",now,now.AddSeconds(30),RankedLineupKind.DuoVs2Solo,false,.55),
            new(Guid.NewGuid(),"Solo","fixture","bronze",now,now.AddSeconds(90),null,null,null),
            new(Guid.NewGuid(),"Duo","fixture","silver",now,now.AddSeconds(90),null,null,null)
        ];
        var k=RankedPolicyTelemetry.Queue(samples);
        var solo=k.Single(x=>x.QueueType=="Solo");var duo=k.Single(x=>x.QueueType=="Duo");
        assert(solo is {Offered:3,Matched:2,Unmatched:1,MatchedWaitP50Seconds:10,MatchedWaitP95Seconds:30,MixedTicketShare:.5,ReadyAcceptanceRate:.5}&&
            duo is {Offered:1,Matched:0,Unmatched:1,MatchedWaitP50Seconds:null,MixedTicketShare:null},
            "aggregated KPIs by queue type region and league with explicit denominators");
        var c=RankedPolicyTelemetry.Calibrate([
            new(Guid.NewGuid(),RankedLineupKind.Solo4,"low",.55,0,"fixture-policy-a","fixture-model-a"),
            new(Guid.NewGuid(),RankedLineupKind.Solo4,"low",.59,1,"fixture-policy-a","fixture-model-a"),
            new(Guid.NewGuid(),RankedLineupKind.Duo2,"high",.8,0,"fixture-policy-a","fixture-model-a")]);
        assert(c.Count==2&&c[0].Samples==2&&Math.Abs(c[0].MeanPrediction-.57)<1e-8&&
            c[0].ActualTeam0WinRate==.5&&c[0].ProbabilityBin==5&&c[0].BrierScore>0,
            "calibration bins retain sample count expected vs observed and Brier score");
        var versioned=new RankedCalibrationReceipt(Guid.NewGuid(),RankedLineupKind.Solo4,"low",.56,0,"policy-a","model-a");
        var versionRows=RankedPolicyTelemetry.Calibrate([
            versioned,versioned with{MatchId=Guid.NewGuid(),WinningTeam=1},
            versioned with{MatchId=Guid.NewGuid(),ModelVersion="model-b"},
            versioned with{MatchId=Guid.NewGuid(),PolicyVersion="policy-b"},
            versioned with{MatchId=Guid.NewGuid(),PolicyVersion=null,ModelVersion=null}]);
        assert(versionRows.Count==3&&versionRows.Sum(x=>x.Samples)==4&&versionRows[0].Samples==2&&
            versionRows.Select(x=>(x.PolicyVersion,x.ModelVersion)).Distinct().Count()==3,
            "model and policy versions separate same-bin samples, legacy omitted from calibration");
        foreach(var invalidVersion in new[]{
            versioned with{PolicyVersion=null},versioned with{ModelVersion=""},versioned with{ModelVersion="<unsafe>"},
            versioned with{PolicyVersion=new string('x',65)}})
        {
            bool refused=false;try{_=RankedPolicyTelemetry.Calibrate([invalidVersion]);}catch(ArgumentException){refused=true;}
            assert(refused,"partial/unsafe calibration version fails closed");
        }
        bool duplicateVersion=false;try{_=RankedPolicyTelemetry.Calibrate([versioned,versioned with{ModelVersion="model-b"}]);}
        catch(ArgumentException){duplicateVersion=true;}
        assert(duplicateVersion,"same match cannot inflate sample via version change");
        Console.WriteLine("PASS: S07-W07-T04 exact model and policy calibration cohorts, legacy and duplicate fences");
        bool duplicate=false;try{_=RankedPolicyTelemetry.Queue([samples[0],samples[0]]);}catch(ArgumentException){duplicate=true;}
        assert(duplicate,"duplicate KPI receipt rejected rather than inflating sample");
    }

    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var parsed=new NpgsqlConnectionStringBuilder(cs);
        if(parsed.Database!="hokmnameh_ci"||(parsed.Host!="localhost"&&parsed.Host!="127.0.0.1"))
        {Console.WriteLine("NOT EXECUTED: registry fixture requires disposable loopback hokmnameh_ci.");return;}
        var store=new PostgresRankedPolicyRegistry(cs);
        var a=Draft($"fixture-a-{Guid.NewGuid():N}");var b=Draft($"fixture-b-{Guid.NewGuid():N}") with {MaximumDuoMeanGap=40};
        var partial=Draft($"fixture-bad-{Guid.NewGuid():N}") with {NetworkVersion=null};
        var author=Guid.NewGuid();var reviewer=Guid.NewGuid();var initial=(await store.ReadPointerAsync())?.Revision??0;
        assert(await store.RegisterAsync(partial,author)==RankedPolicyWrite.Appended&&
            await store.RecordDryRunAsync(partial.Version,Guid.NewGuid(),2)==RankedPolicyWrite.Conflict&&
            await store.MoveRehearsalPointerAsync(Guid.NewGuid(),reviewer,initial,partial.Version,false)==RankedPolicyWrite.Conflict,
            "incomplete draft cannot dry-run or publish");
        var regs=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>store.RegisterAsync(a,author)));
        assert(regs.Count(x=>x==RankedPolicyWrite.Appended)==1&&regs.Count(x=>x==RankedPolicyWrite.AlreadyRecorded)==3&&
            await store.RegisterAsync(a with {MaximumDuoMeanGap=40},author)==RankedPolicyWrite.Conflict,"immutable policy version exact retry");
        assert(await store.RegisterAsync(b,author)==RankedPolicyWrite.Appended,"second version drafted");
        var dry=Guid.NewGuid();
        assert(await store.RecordDryRunAsync(a.Version,dry,4)==RankedPolicyWrite.Appended&&
            await store.RecordDryRunAsync(a.Version,dry,4)==RankedPolicyWrite.AlreadyRecorded&&
            await store.RecordDryRunAsync(a.Version,dry,5)==RankedPolicyWrite.Conflict&&
            await store.RecordDryRunAsync(b.Version,Guid.NewGuid(),4)==RankedPolicyWrite.Appended,"dry-run receipts exact and version-scoped");
        assert(await store.MoveRehearsalPointerAsync(Guid.NewGuid(),author,initial,a.Version,false)==RankedPolicyWrite.Conflict,"author cannot self-review");
        var publish=Guid.NewGuid();
        assert(await store.MoveRehearsalPointerAsync(publish,reviewer,initial,a.Version,false)==RankedPolicyWrite.Appended&&
            await store.MoveRehearsalPointerAsync(Guid.NewGuid(),reviewer,initial,b.Version,false)==RankedPolicyWrite.Conflict,"CAS blocks stale publication");
        var frozen=await store.ReadPointerAsync()??throw new InvalidOperationException("missing frozen policy");
        assert(frozen.Version==a.Version&&frozen.Definition.MaximumDuoMeanGap==30,"frozen candidate snapshot");
        assert(await store.MoveRehearsalPointerAsync(Guid.NewGuid(),reviewer,initial+1,b.Version,false)==RankedPolicyWrite.Appended&&
            await store.MoveRehearsalPointerAsync(Guid.NewGuid(),reviewer,initial+2,a.Version,true)==RankedPolicyWrite.Appended&&
            await store.MoveRehearsalPointerAsync(publish,reviewer,initial,a.Version,false)==RankedPolicyWrite.AlreadyRecorded,
            "publish/rollback and old exact receipt idempotency");
        assert((await store.ReadPointerAsync())?.Version==a.Version&&frozen.Definition.MaximumDuoMeanGap==30,
            "rollback keeps previously captured immutable snapshot");
    }
}
