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
        var reordered=RankedSkillShadowReplay.Run(policy,seeds.Reverse().ToArray(),[second,first])!;
        assert(run.PolicySha256.Length==64&&run.SeedSetSha256.Length==64&&run.AppliedCohortSha256.Length==64&&
            reordered.PolicySha256==run.PolicySha256&&reordered.SeedSetSha256==run.SeedSetSha256&&
            reordered.AppliedCohortSha256==run.AppliedCohortSha256,"shadow reproducibility fingerprints ignore input order");
        var sameLabelChanged=RankedSkillShadowReplay.Run(policy with{LearningStep=21},seeds,[first,second])!;
        assert(sameLabelChanged.Policy==run.Policy&&sameLabelChanged.PolicySha256!=run.PolicySha256&&
            sameLabelChanged.SeedSetSha256==run.SeedSetSha256&&sameLabelChanged.AppliedCohortSha256==run.AppliedCohortSha256,
            "changed model parameter cannot reuse identical policy fingerprint");
        var seedChanged=seeds.ToArray();seedChanged[0]=seedChanged[0] with{Skill=new(1,10)};
        var alternateSeeds=RankedSkillShadowReplay.Run(policy,seedChanged,[first,second])!;
        assert(alternateSeeds.SeedSetSha256!=run.SeedSetSha256&&alternateSeeds.PolicySha256==run.PolicySha256&&
            alternateSeeds.AppliedCohortSha256==run.AppliedCohortSha256,"seed change identified separately from outcome cohort");
        var differentOutcome=second with{Receipt=second.Receipt with{Result=second.Receipt.Result with{WinningTeam=0}}};
        var outcomeRun=RankedSkillShadowReplay.Run(policy,seeds,[first,differentOutcome])!;
        assert(outcomeRun.Applied==2&&outcomeRun.AppliedCohortSha256!=run.AppliedCohortSha256&&
            outcomeRun.PolicySha256==run.PolicySha256,"changed adjudicated outcome cannot share identical cohort fingerprint");
        var reverseSeats=second with{Receipt=second.Receipt with{Result=second.Receipt.Result with{Seats=seats.Reverse().ToArray()}}};
        assert(RankedSkillShadowReplay.Run(policy,seeds,[first,reverseSeats])!.AppliedCohortSha256==run.AppliedCohortSha256,
            "seat listing order cannot change deterministic applied cohort identity");
        var paired=RankedSkillShadowReplay.Compare(policy,policy with{LearningStep=21},seeds,[second,first]);
        assert(paired.Status==RankedSkillShadowComparisonStatus.Comparable&&paired.ReferenceApplied==2&&paired.CandidateApplied==2&&
            paired.ReferenceCohortSha256==paired.CandidateCohortSha256&&paired.ReferenceBrier==run.BrierScore&&
            paired.CandidateBrier==sameLabelChanged.BrierScore&&paired.DeltaCandidateMinusReference==sameLabelChanged.BrierScore-run.BrierScore,
            "paired shadow Brier comparison uses same nonempty evidence denominator and exact deltas");
        var same=RankedSkillShadowReplay.Compare(policy,policy,seeds,[first,second]);
        assert(same.Status==RankedSkillShadowComparisonStatus.Comparable&&same.DeltaCandidateMinusReference==0,
            "identical candidate has zero descriptive score delta");
        var noSamples=RankedSkillShadowReplay.Compare(policy,policy with{LearningStep=21},seeds,[]);
        assert(noSamples.Status==RankedSkillShadowComparisonStatus.NoAppliedSamples&&noSamples.ReferenceApplied==0&&
            noSamples.ReferenceBrier==null&&noSamples.CandidateBrier==null&&noSamples.DeltaCandidateMinusReference==null,
            "zero samples never imply perfect calibration");
        var nearLimit=ids.Select(id=>new RankedSkillShadowSeed(id,new(999_990,10),t)).ToArray();
        var unequal=RankedSkillShadowReplay.Compare(policy with{LearningStep=10},policy with{LearningStep=100},nearLimit,[first]);
        assert(unequal.Status==RankedSkillShadowComparisonStatus.DifferentAppliedCohort&&unequal.ReferenceApplied==1&&
            unequal.CandidateApplied==0&&unequal.ReferenceCohortSha256!=unequal.CandidateCohortSha256&&
            unequal.ReferenceBrier==null&&unequal.CandidateBrier==null&&unequal.DeltaCandidateMinusReference==null,
            "policy-dependent numerical exclusion must not present an unpaired Brier comparison");
        assert(RankedSkillShadowReplay.Compare(policy,policy with{MinimumUncertainty=11},seeds,[first]).Status==
            RankedSkillShadowComparisonStatus.InvalidInput&&
            RankedSkillShadowReplay.Compare(policy,policy,seeds,[first,first]).Status==RankedSkillShadowComparisonStatus.InvalidInput,
            "invalid candidate seed floor or duplicate input refuses comparison");
        Console.WriteLine("PASS: S07-W01-T02 paired calibration comparison requires identical nonempty reviewed denominator; synthetic only");
        Console.WriteLine("PASS: S07-W01-T02 shadow policy, seed set and applied calibration cohort fingerprints; synthetic only");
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
        assert(RankedSkillShadowReplay.Run(policy,seeds,
            [first with{IndependentReviewReceipt=first.Receipt.ApprovalEvidenceId}])==null&&
            RankedSkillShadowReplay.Run(policy,seeds,[first,second with{IndependentReviewReceipt=first.Receipt.ApprovalEvidenceId}])==null,
            "outcome approval cannot serve as its own or another independent review receipt");
        foreach(var subject in new[]{first.Receipt.Result.MatchId,first.Receipt.Result.ResultId,
            second.Receipt.Result.MatchId,second.Receipt.Result.ResultId})
        {
            assert(RankedSkillShadowReplay.Run(policy,seeds,
                [first,second with{IndependentReviewReceipt=subject}])==null,
                "match or result identity cannot substitute for a distinct independent review receipt");
            assert(RankedSkillShadowReplay.Run(policy,seeds,
                [first,second with{Receipt=second.Receipt with{ApprovalEvidenceId=subject}}])==null,
                "match or result identity cannot substitute for distinct outcome approval");
        }
        var sameSubject=first with{Receipt=first.Receipt with{Result=first.Receipt.Result with{ResultId=first.Receipt.Result.MatchId}}};
        var crossSubject=second with{Receipt=second.Receipt with{Result=second.Receipt.Result with{ResultId=first.Receipt.Result.MatchId}}};
        assert(RankedSkillShadowReplay.Run(policy,seeds,[sameSubject])==null&&
            RankedSkillShadowReplay.Run(policy,seeds,[first,crossSubject])==null,
            "match and result identifiers are separate subjects within and across receipts");
        var heldWithReviewCollision=second with{IndependentReviewReceipt=first.Receipt.Result.ResultId,ReviewCleared=false};
        assert(RankedSkillShadowReplay.Run(policy,seeds,[heldWithReviewCollision,first])==null,
            "supplied held-review identity cannot collide with another subject under reordered input");
        var invalidWithSubject=second with{Receipt=second.Receipt with{Result=second.Receipt.Result with{WinningTeam=99}}};
        assert(RankedSkillShadowReplay.Run(policy,seeds,[first with{IndependentReviewReceipt=invalidWithSubject.Receipt.Result.MatchId},invalidWithSubject])==null,
            "structurally invalid subject cannot masquerade as an independent review");
        Console.WriteLine("PASS: S07-W01-T02 distinct match, result, approval and independent review identifier roles; synthetic only");
        foreach(bool botFirst in new[]{false,true})
        {
            var unavailable=Match(t.AddMinutes(20),0,approved:botFirst,bot:botFirst);
            var overlapsUnavailable=Match(t.AddMinutes(21),1);
            var chain=Match(t.AddMinutes(22),1);
            var clean=Match(t.AddMinutes(24),0);
            var sequence=RankedSkillShadowReplay.Run(policy,seeds,[clean,chain,unavailable,overlapsUnavailable])!;
            assert(sequence.Applied==1&&sequence.Matches[0].Disposition==(botFirst?
                RankedSkillShadowDisposition.ExcludedParticipation:RankedSkillShadowDisposition.HeldReview)&&
                sequence.Matches[1].Disposition==RankedSkillShadowDisposition.MissingOrOverlappingSeed&&
                sequence.Matches[2].Disposition==RankedSkillShadowDisposition.MissingOrOverlappingSeed&&
                sequence.Matches[3].Disposition==RankedSkillShadowDisposition.Applied&&
                sequence.BrierScore==.25&&sequence.Matches[3].PredictedTeam0==.5,
                "held/bot and overlapping terminal intervals fence reviewed results until the exact clear boundary");
        }
        // A GUID is only a deterministic output sort key, not evidence that
        // one of two same-start, shared-account terminal receipts is earlier.
        var tied=Match(first.Receipt.Result.StartedAt,1);
        foreach(var input in new[]{new[]{first,tied},new[]{tied,first}})
        {
            var tie=RankedSkillShadowReplay.Run(policy,seeds,input)!;
            assert(tie.Applied==0&&tie.Excluded==2&&tie.BrierScore==null&&
                tie.Matches.All(row=>row.Disposition==RankedSkillShadowDisposition.MissingOrOverlappingSeed)&&
                tie.Final.Values.All(skill=>skill.Mean==0&&skill.Uncertainty==10),
                "equal-start shared account excludes both matches regardless of match-ID or input order");
        }
        var tiedHeld=tied with{IndependentReviewReceipt=null,ReviewCleared=false};
        var heldTie=RankedSkillShadowReplay.Run(policy,seeds,[first,tiedHeld])!;
        assert(heldTie.Applied==0&&heldTie.Held==1&&heldTie.Excluded==1&&heldTie.BrierScore==null,
            "held same-start receipt cannot arbitrarily permit cleared conflicting sample");
        var otherIds=Enumerable.Range(0,4).Select(_=>Guid.NewGuid()).ToArray();
        var otherSeeds=otherIds.Select(id=>new RankedSkillShadowSeed(id,new(0,10),t)).ToArray();
        var independent=Match(t.AddMinutes(1),1);
        independent=independent with{Receipt=independent.Receipt with{
            Result=independent.Receipt.Result with{Seats=otherIds.Select((id,i)=>new RoyalResultSeat(id,i/2,true,true,false)).ToArray()}}};
        var simultaneous=RankedSkillShadowReplay.Run(policy,seeds.Concat(otherSeeds).ToArray(),[first,independent])!;
        assert(simultaneous.Applied==2&&simultaneous.Final.Count==8&&simultaneous.BrierScore==.25,
            "simultaneous completely disjoint original human cohorts do not block each other");
        var partial=tied with{Receipt=tied.Receipt with{Result=tied.Receipt.Result with{
            Seats=new[]{seats[0],new RoyalResultSeat(otherIds[0],0,true,true,false),
                new RoyalResultSeat(otherIds[1],1,true,true,false),new RoyalResultSeat(otherIds[2],1,true,true,false)}}}};
        var partialTie=RankedSkillShadowReplay.Run(policy,seeds.Concat(otherSeeds).ToArray(),[first,partial])!;
        assert(partialTie.Applied==0&&partialTie.Excluded==2,"even one shared account is enough to exclude both equal-start receipts");
        var malformed=tied with{Receipt=tied.Receipt with{Result=tied.Receipt.Result with{WinningTeam=99}}};
        var invalidTie=RankedSkillShadowReplay.Run(policy,seeds,[malformed,first])!;
        assert(invalidTie.Applied==1&&invalidTie.Excluded==1,
            "structurally invalid receipt does not create an authoritative interval");
        var mixedTie=RankedSkillShadowReplay.Run(policy,seeds.Concat(otherSeeds).ToArray(),[first,tied,independent])!;
        assert(mixedTie.Applied==1&&mixedTie.Excluded==2&&mixedTie.BrierScore==.25&&
            mixedTie.Matches.Single(row=>row.Match==independent.Receipt.Result.MatchId).Disposition==RankedSkillShadowDisposition.Applied,
            "disjoint same-start cohort retains its calibration observation");
        Console.WriteLine("PASS: S07-W01-T02 same-start shared-account ambiguity cannot select calibration by GUID");
        Console.WriteLine("PASS: S07-W01-T02 shadow chronology across held/excluded observations and independent review receipt separation");
        var extreme=ids.Select((id,i)=>new RankedSkillShadowSeed(id,new(i<2?-300:300,1),t)).ToArray();
        var surprise=RankedSkillShadowReplay.Run(policy,extreme,[first])!;
        assert(surprise.Matches[0].UnexpectedWinner==true&&surprise.Applied==1,"unlikely outcome is an observation, not automatic sanction");
        assert(RankedSkillShadowReplay.Run(policy with{LearningStep=double.NaN},seeds,[first])==null,"invalid model cannot run");
        Console.WriteLine("PASS: S07-W01-T02 independent shadow skill replay; review, bot, stale, duplicate, no economy and calibration denominator tested");
    }
}
