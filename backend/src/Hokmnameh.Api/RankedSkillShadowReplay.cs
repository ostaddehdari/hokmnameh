using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Hokmnameh.Api;

// Versioned candidate parameters, deliberately no defaults and no active policy
// pointer. This is an offline shadow model, not a production MMR writer.
internal sealed record RankedSkillShadowPolicy(string Version,double PerformanceScale,double UncertaintyMultiplier,
    double LearningStep,double UncertaintyRetention,double MinimumUncertainty,double UnexpectedWinnerMaximum)
{
    internal bool Valid()=>!string.IsNullOrWhiteSpace(Version)&&Version.Length<=64&&
        double.IsFinite(PerformanceScale)&&PerformanceScale>=.001&&PerformanceScale<=1_000_000&&
        double.IsFinite(UncertaintyMultiplier)&&UncertaintyMultiplier>0&&UncertaintyMultiplier<=10&&
        double.IsFinite(LearningStep)&&LearningStep>0&&LearningStep<=100_000&&
        double.IsFinite(UncertaintyRetention)&&UncertaintyRetention>0&&UncertaintyRetention<=1&&
        double.IsFinite(MinimumUncertainty)&&MinimumUncertainty>0&&MinimumUncertainty<=1_000_000&&
        double.IsFinite(UnexpectedWinnerMaximum)&&UnexpectedWinnerMaximum>0&&UnexpectedWinnerMaximum<.5;
}
internal sealed record RankedSkillShadowSeed(Guid Account,RankedSkill Skill,DateTimeOffset AsOf);
internal sealed record RankedSkillShadowObservation(RankedMatchAdjudicated Receipt,Guid? IndependentReviewReceipt,bool ReviewCleared);
internal enum RankedSkillShadowDisposition { Applied, ExcludedParticipation, HeldReview, InvalidInput, MissingOrOverlappingSeed }
internal sealed record RankedSkillShadowChange(Guid Account,RankedSkill Before,RankedSkill After);
internal sealed record RankedSkillShadowMatch(Guid Match,Guid Result,RankedSkillShadowDisposition Disposition,
    double? PredictedTeam0,bool? UnexpectedWinner,IReadOnlyList<RankedSkillShadowChange> Changes);
internal sealed record RankedSkillShadowReport(string Policy,string PolicySha256,string SeedSetSha256,
    string AppliedCohortSha256,IReadOnlyList<RankedSkillShadowMatch> Matches,
    int Observed,int Applied,int Held,int Excluded,double? BrierScore,
    IReadOnlyDictionary<Guid,RankedSkill> Final);

internal enum RankedSkillShadowComparisonStatus { Comparable, InvalidInput, NoAppliedSamples, DifferentAppliedCohort }
internal sealed record RankedSkillShadowComparison(RankedSkillShadowComparisonStatus Status,
    string? ReferencePolicySha256,string? CandidatePolicySha256,string? SeedSetSha256,
    string? ReferenceCohortSha256,string? CandidateCohortSha256,int? ReferenceApplied,int? CandidateApplied,
    double? ReferenceBrier,double? CandidateBrier,double? DeltaCandidateMinusReference);

// Only server-side audit-bound ranked adjudications and separately supplied
// reviewed scope may enter this replay. No player JSON, cups, wallet, VIP,
// cosmetic ownership, device fingerprint, paid features or automatic sanctions.
internal static class RankedSkillShadowReplay
{
    internal const int MaximumSamples=4096;
    private static string Bits(double value)=>BitConverter.DoubleToInt64Bits(value).ToString("x16",CultureInfo.InvariantCulture);
    private static string Fingerprint<T>(string schema,T values)=>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new{schema,values}))).ToLowerInvariant();
    private sealed record AppliedSeat(Guid Account,int Team);
    private sealed record AppliedEvidence(Guid Match,Guid Result,string ParticipationPolicy,Guid Approval,Guid Review,
        long AuditSequence,string AuditChecksum,long StartedUtcTicks,long AdjudicatedUtcTicks,int Winner,AppliedSeat[] Seats);
    // Compare candidates only on precisely identical, nonempty denominators.
    // The result is a descriptive paired replay, never a deployment decision.
    // Snapshot the shared inputs before the two runs; nested receipt/seat data
    // must be immutable during this internal offline operation.
    internal static RankedSkillShadowComparison Compare(RankedSkillShadowPolicy reference,RankedSkillShadowPolicy candidate,
        IReadOnlyList<RankedSkillShadowSeed> seeds,IReadOnlyList<RankedSkillShadowObservation> observations)
    {
        RankedSkillShadowComparison Invalid()=>new(RankedSkillShadowComparisonStatus.InvalidInput,
            null,null,null,null,null,null,null,null,null,null);
        if(reference?.Valid()!=true||candidate?.Valid()!=true||seeds==null||observations==null||
            seeds.Count>MaximumSamples*4||observations.Count>MaximumSamples)return Invalid();
        var seedSnapshot=seeds.ToArray();
        var observedSnapshot=new List<RankedSkillShadowObservation>(observations.Count);
        foreach(var o in observations)
        {
            if(o is null||o.Receipt is null||o.Receipt.Result is null)return Invalid();
            observedSnapshot.Add(o.Receipt.Result.Seats is { } seats?
                o with{Receipt=o.Receipt with{Result=o.Receipt.Result with{Seats=seats.ToArray()}}}:o);
        }
        var a=Run(reference,seedSnapshot,observedSnapshot);
        var b=Run(candidate,seedSnapshot,observedSnapshot);
        if(a==null||b==null||a.SeedSetSha256!=b.SeedSetSha256)return Invalid();
        RankedSkillShadowComparison Result(RankedSkillShadowComparisonStatus status,bool scores=false)=>
            new(status,a.PolicySha256,b.PolicySha256,a.SeedSetSha256,a.AppliedCohortSha256,b.AppliedCohortSha256,
                a.Applied,b.Applied,scores?a.BrierScore:null,scores?b.BrierScore:null,
                scores?b.BrierScore-a.BrierScore:null);
        if(a.Applied!=b.Applied||a.AppliedCohortSha256!=b.AppliedCohortSha256)
            return Result(RankedSkillShadowComparisonStatus.DifferentAppliedCohort);
        if(a.Applied==0||a.BrierScore==null||b.BrierScore==null)
            return Result(RankedSkillShadowComparisonStatus.NoAppliedSamples);
        return Result(RankedSkillShadowComparisonStatus.Comparable,true);
    }
    internal static RankedSkillShadowReport? Run(RankedSkillShadowPolicy policy,IReadOnlyList<RankedSkillShadowSeed> seeds,
        IReadOnlyList<RankedSkillShadowObservation> observations)
    {
        if(policy?.Valid()!=true||seeds==null||observations==null||seeds.Count>MaximumSamples*4||observations.Count>MaximumSamples)return null;
        var current=new Dictionary<Guid,(RankedSkill Skill,DateTimeOffset AsOf)>();
        foreach(var seed in seeds)
            if(seed==null||seed.Account==Guid.Empty||!RankedSkillQuality.Valid(seed.Skill)||
                seed.Skill.Uncertainty<policy.MinimumUncertainty||seed.AsOf==default||seed.AsOf.Offset!=TimeSpan.Zero||
                !current.TryAdd(seed.Account,(seed.Skill,seed.AsOf)))return null;
        // Fingerprints bind the exact finite parameters and initial seed set,
        // not just a human-supplied version label. The bit representation avoids
        // culture/rounding of floating-point inputs; an internal digest is not
        // an attestation, a public identifier or anonymization.
        var policyHash=Fingerprint("hokm-ranked-shadow-policy-v1",new{policy.Version,
            performance=Bits(policy.PerformanceScale),multiplier=Bits(policy.UncertaintyMultiplier),
            step=Bits(policy.LearningStep),retention=Bits(policy.UncertaintyRetention),
            floor=Bits(policy.MinimumUncertainty),unexpected=Bits(policy.UnexpectedWinnerMaximum)});
        var seedHash=Fingerprint("hokm-ranked-shadow-seeds-v1",current.OrderBy(x=>x.Key).Select(x=>new{
            account=x.Key,mean=Bits(x.Value.Skill.Mean),uncertainty=Bits(x.Value.Skill.Uncertainty),
            asOfUtcTicks=x.Value.AsOf.UtcTicks}).ToArray());
        var matches=new HashSet<Guid>();var results=new HashSet<Guid>();var approvals=new HashSet<Guid>();var reviews=new HashSet<Guid>();
        foreach(var obs in observations)
        {
            if(obs?.Receipt?.Result is not { } r||r.MatchId==Guid.Empty||r.ResultId==Guid.Empty||!matches.Add(r.MatchId)||
                !results.Add(r.ResultId)||obs.Receipt.ApprovalEvidenceId==Guid.Empty||!approvals.Add(obs.Receipt.ApprovalEvidenceId)||
                (obs.IndependentReviewReceipt is { } review&&(review==Guid.Empty||!reviews.Add(review)))||
                obs.ReviewCleared&&!obs.IndependentReviewReceipt.HasValue)return null;
        }
        // A match or result identifier identifies the subject, not a
        // distinct approval/review receipt. Enforce role separation across the
        // entire input, including a held or invalid subject and across matches.
        // This is an offline input-quality guard, not reviewer authentication.
        if(matches.Overlaps(results)||matches.Overlaps(approvals)||matches.Overlaps(reviews)||
            results.Overlaps(approvals)||results.Overlaps(reviews)||approvals.Overlaps(reviews))return null;
        // No authoritative order exists between equal-start receipts sharing
        // an account: GUID ordering must not choose one for calibration.
        var structurallyValid=new HashSet<Guid>();
        var starts=new Dictionary<(Guid Account,DateTimeOffset Start),int>();
        foreach(var obs in observations)
        {
            var r=obs.Receipt.Result;
            if(!ValidTerminal(obs.Receipt))continue;
            structurallyValid.Add(r.MatchId);
            foreach(var seat in r.Seats)
            {
                var key=(seat.AccountId,r.StartedAt);
                starts[key]=starts.GetValueOrDefault(key)+1;
            }
        }
        var model=new RankedSkillQuality(policy.Version,policy.PerformanceScale,policy.UncertaintyMultiplier);
        // Keep observed authority intervals separately from applied rating
        // timestamps. Held/excluded terminal receipts must not silently open
        // an overlapping window to later reviewed observations.
        var observedUntil=new Dictionary<Guid,DateTimeOffset>();
        var rows=new List<RankedSkillShadowMatch>();var cohort=new List<AppliedEvidence>();
        int held=0,excluded=0,applied=0;double squared=0;
        foreach(var obs in observations.OrderBy(x=>x.Receipt.Result.StartedAt).ThenBy(x=>x.Receipt.Result.MatchId))
        {
            var receipt=obs.Receipt;var r=receipt.Result;
            RankedSkillShadowMatch No(RankedSkillShadowDisposition state)=>new(r.MatchId,r.ResultId,state,null,null,[]);
            if(!structurallyValid.Contains(r.MatchId))
            {rows.Add(No(RankedSkillShadowDisposition.InvalidInput));excluded++;continue;}
            // The interval is conservatively start -> adjudication (not a
            // claim of physical match duration). Even a valid terminal receipt
            // that cannot change skill still occupies this evidence interval.
            bool overlaps=r.Seats.Any(s=>starts[(s.AccountId,r.StartedAt)]>1||
                observedUntil.TryGetValue(s.AccountId,out var end)&&end>r.StartedAt);
            foreach(var s in r.Seats)
                if(!observedUntil.TryGetValue(s.AccountId,out var end)||r.AdjudicatedAt>end)
                    observedUntil[s.AccountId]=r.AdjudicatedAt;
            if(receipt.BotEverControlledSeat||r.Seats.Any(s=>!s.OriginalHuman||!s.ParticipationApproved||s.DeliberateLeave))
            {rows.Add(No(RankedSkillShadowDisposition.ExcludedParticipation));excluded++;continue;}
            if(!obs.ReviewCleared){rows.Add(No(RankedSkillShadowDisposition.HeldReview));held++;continue;}
            var seats=r.Seats.OrderBy(s=>s.Team).ThenBy(s=>s.AccountId).ToArray();
            if(overlaps||seats.Any(s=>!current.TryGetValue(s.AccountId,out var before)||before.AsOf>r.StartedAt))
            {rows.Add(No(RankedSkillShadowDisposition.MissingOrOverlappingSeed));excluded++;continue;}
            var skills=seats.Select(s=>current[s.AccountId].Skill).ToArray();
            var estimate=model.Estimate(skills[0],skills[1],skills[2],skills[3]);
            if(estimate is not { } e){rows.Add(No(RankedSkillShadowDisposition.InvalidInput));excluded++;continue;}
            var outcome=r.WinningTeam==0?1d:0d;
            var delta=policy.LearningStep*(outcome-e.Team0Win);
            var changes=seats.Select((s,i)=>new RankedSkillShadowChange(s.AccountId,skills[i],new(
                skills[i].Mean+(s.Team==0?delta:-delta),Math.Max(policy.MinimumUncertainty,skills[i].Uncertainty*policy.UncertaintyRetention)))).ToArray();
            if(changes.Any(x=>!RankedSkillQuality.Valid(x.After)))
            {rows.Add(No(RankedSkillShadowDisposition.InvalidInput));excluded++;continue;}
            foreach(var ch in changes)current[ch.Account]=(ch.After,r.AdjudicatedAt);
            squared+=(outcome-e.Team0Win)*(outcome-e.Team0Win);applied++;
            cohort.Add(new(r.MatchId,r.ResultId,receipt.ParticipationPolicy,receipt.ApprovalEvidenceId,
                obs.IndependentReviewReceipt!.Value,receipt.AuditSequence,receipt.AuditChecksum,r.StartedAt.UtcTicks,
                r.AdjudicatedAt.UtcTicks,r.WinningTeam,seats.Select(s=>new AppliedSeat(s.AccountId,s.Team)).ToArray()));
            // A high confidence unexpected outcome is only a review observation;
            // it is NOT proof of smurfing/collusion and does not punish anyone.
            bool surprise=(r.WinningTeam==0?e.UpperBound:1-e.LowerBound)<=policy.UnexpectedWinnerMaximum;
            rows.Add(new(r.MatchId,r.ResultId,RankedSkillShadowDisposition.Applied,e.Team0Win,surprise,Array.AsReadOnly(changes)));
        }
        // This is the exact applied denominator's evidence set, independent
        // of predictions or update parameters; held/excluded are not samples.
        string cohortHash=Fingerprint("hokm-ranked-shadow-applied-cohort-v1",cohort.OrderBy(x=>x.Match).ToArray());
        return new(policy.Version,policyHash,seedHash,cohortHash,rows.AsReadOnly(),observations.Count,applied,held,excluded,
            applied==0?null:squared/applied,new System.Collections.ObjectModel.ReadOnlyDictionary<Guid,RankedSkill>(
                current.ToDictionary(x=>x.Key,x=>x.Value.Skill)));
    }
    private static bool ValidTerminal(RankedMatchAdjudicated receipt)
    {
        var r=receipt.Result;
        return !(r.Mode!=RoyalMatchMode.Ranked||r.Status!=RoyalAdjudicationStatus.Final||
                r.StartedAt==default||r.StartedAt.Offset!=TimeSpan.Zero||r.AdjudicatedAt.Offset!=TimeSpan.Zero||
                r.AdjudicatedAt<=r.StartedAt||r.WinningTeam is not (0 or 1)||r.Seats==null||r.Seats.Count!=4||
                receipt.AuditSequence<=0||receipt.AuditChecksum is not {Length:64} checksum||!checksum.All(Uri.IsHexDigit)||
                string.IsNullOrWhiteSpace(receipt.ParticipationPolicy)||receipt.ParticipationPolicy.Length>128||
                r.Seats.Any(s=>s==null||s.AccountId==Guid.Empty||s.Team is not (0 or 1))||
                r.Seats.Select(s=>s.AccountId).Distinct().Count()!=4||r.Seats.Count(s=>s.Team==0)!=2);
    }
}
