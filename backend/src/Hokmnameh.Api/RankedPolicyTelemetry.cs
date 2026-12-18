using System.Text.Json;

namespace Hokmnameh.Api;

// Nullable draft fields distinguish unconfigured from a deliberate disabled feature.
// A model scale is explicit; no arbitrary 400-unit Duo cutoff or paid synergy exists.
internal sealed record RankedPolicyDraft(string Version,string? SkillVersion,string? SkillScale,double? PerformanceScale,
    double? UncertaintyMultiplier,double? MaximumDuoMeanGap,string? NetworkVersion,int? NetworkAgeSeconds,
    int? MinimumSamples,double? MaximumRttMs,double? MaximumJitterMs,double? MaximumLossRatio,
    RankedWaitBand[]? WaitBands,double? HardMaximumFavoredSide,bool? MixedEnabled,int? MixedAfterSeconds)
{
    internal RankedMatchPolicy? Build()
    {
        if(string.IsNullOrWhiteSpace(Version)||Version.Length>64||string.IsNullOrWhiteSpace(SkillVersion)||SkillVersion.Length>64||
            string.IsNullOrWhiteSpace(SkillScale)||SkillScale.Length>64||
            PerformanceScale is not double performance||UncertaintyMultiplier is not double uncertainty||
            MaximumDuoMeanGap is not double gap||!double.IsFinite(gap)||gap<0||gap>2_000_000||
            string.IsNullOrWhiteSpace(NetworkVersion)||NetworkAgeSeconds is not int age||MinimumSamples is not int samples||
            MaximumRttMs is not double rtt||MaximumJitterMs is not double jitter||MaximumLossRatio is not double loss||
            WaitBands is null||HardMaximumFavoredSide is not double favorite||MixedEnabled is not bool mixed||
            (mixed?(MixedAfterSeconds is null or <=0):MixedAfterSeconds.HasValue))
            return null;
        try{return new RankedMatchPolicy(Version,new RankedSkillQuality(SkillVersion,performance,uncertainty),
            new RankedNetworkPolicy(NetworkVersion,TimeSpan.FromSeconds(age),samples,rtt,jitter,loss),
            WaitBands,favorite,mixed?TimeSpan.FromSeconds(MixedAfterSeconds!.Value):null);}
        catch(ArgumentException){return null;}
    }

    internal bool CanFormDuo(RankedSkill first,RankedSkill second,string measuredScale)=>
        Build() is not null&&string.Equals(SkillScale,measuredScale,StringComparison.Ordinal)&&
        RankedSkillQuality.Valid(first)&&RankedSkillQuality.Valid(second)&&
        Math.Abs(first.Mean-second.Mean)<=MaximumDuoMeanGap!.Value;

    internal string Freeze()=>JsonSerializer.Serialize(this);
    internal static RankedPolicyDraft Thaw(string body)=>JsonSerializer.Deserialize<RankedPolicyDraft>(body)
        ??throw new InvalidOperationException("Corrupt policy definition.");
}

internal sealed record RankedQueueMetric(Guid TicketId,string QueueType,string Region,string League,
    DateTimeOffset EnqueuedAt,DateTimeOffset ObservedUntil,RankedLineupKind? MatchedKind,bool? ReadyAccepted,double? FavoredSide);
internal sealed record RankedQueueKpi(string QueueType,string Region,string League,int Offered,int Matched,int Unmatched,
    double? MatchedWaitP50Seconds,double? MatchedWaitP95Seconds,double? MixedTicketShare,double? ReadyAcceptanceRate,
    double? FavoredSideP50,double? FavoredSideP95);

internal sealed record RankedCalibrationReceipt(Guid MatchId,RankedLineupKind Kind,string SkillBand,
    double PredictedTeam0Win,int WinningTeam,string? PolicyVersion=null,string? ModelVersion=null);
internal sealed record RankedCalibrationKpi(RankedLineupKind Kind,string SkillBand,int ProbabilityBin,int Samples,
    double MeanPrediction,double ActualTeam0WinRate,double BrierScore,string PolicyVersion,string ModelVersion);

// Bounded, trusted offline aggregates. No player IDs or private hand values leave
// the input collection. Null denotes absent denominator; unmatched waits remain separate.
internal static class RankedPolicyTelemetry
{
    private const int Limit=10000;
    internal static IReadOnlyList<RankedQueueKpi> Queue(IReadOnlyList<RankedQueueMetric> rows)
    {
        if(rows.Count>Limit||rows.Select(x=>x.TicketId).Distinct().Count()!=rows.Count||
            rows.Any(x=>x.TicketId==Guid.Empty||x.QueueType is not("Solo" or "Duo")||
                !RankedNetworkPolicy.ValidRegion(x.Region)||!RankedNetworkPolicy.ValidRegion(x.League)||
                x.EnqueuedAt==default||x.EnqueuedAt.Offset!=TimeSpan.Zero||x.ObservedUntil.Offset!=TimeSpan.Zero||
                x.ObservedUntil<x.EnqueuedAt||
                (x.MatchedKind is { } k&&(!Enum.IsDefined(k)||(k==RankedLineupKind.Solo4&&x.QueueType!="Solo")||
                    (k==RankedLineupKind.Duo2&&x.QueueType!="Duo")))||
                (x.MatchedKind is null&&(x.ReadyAccepted.HasValue||x.FavoredSide.HasValue))||
                (x.FavoredSide is double p&&(!double.IsFinite(p)||p<.5||p>1))))
            throw new ArgumentException("Invalid/duplicate queue metric receipt.");
        return rows.GroupBy(x=>(x.QueueType,x.Region,x.League)).OrderBy(g=>g.Key.QueueType).ThenBy(g=>g.Key.Region).ThenBy(g=>g.Key.League)
            .Select(g=>
            {
                var matched=g.Where(x=>x.MatchedKind.HasValue).ToArray();
                var waits=matched.Select(x=>(x.ObservedUntil-x.EnqueuedAt).TotalSeconds).ToArray();
                var choices=matched.Where(x=>x.ReadyAccepted.HasValue).ToArray();
                var probabilities=matched.Where(x=>x.FavoredSide.HasValue).Select(x=>x.FavoredSide!.Value).ToArray();
                return new RankedQueueKpi(g.Key.QueueType,g.Key.Region,g.Key.League,g.Count(),matched.Length,g.Count()-matched.Length,
                    Percentile(waits,.5),Percentile(waits,.95),matched.Length==0?null:(double)matched.Count(x=>x.MatchedKind==RankedLineupKind.DuoVs2Solo)/matched.Length,
                    choices.Length==0?null:(double)choices.Count(x=>x.ReadyAccepted==true)/choices.Length,
                    Percentile(probabilities,.5),Percentile(probabilities,.95));
            }).ToArray();
    }

    private static bool CalibrationVersion(string? value)=>value is {Length:>0 and <=64}&&
        value.All(c=>c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.');
    internal static bool HasCalibrationVersions(RankedCalibrationReceipt? row)=>row is not null&&
        CalibrationVersion(row.PolicyVersion)&&CalibrationVersion(row.ModelVersion);

    internal static IReadOnlyList<RankedCalibrationKpi> Calibrate(IReadOnlyList<RankedCalibrationReceipt> rows)
    {
        if(rows is null||rows.Count>Limit||rows.Any(x=>x is null||x.MatchId==Guid.Empty||!Enum.IsDefined(x.Kind)||
                !RankedNetworkPolicy.ValidRegion(x.SkillBand)||!double.IsFinite(x.PredictedTeam0Win)||
                x.PredictedTeam0Win<0||x.PredictedTeam0Win>1||x.WinningTeam is not(0 or 1)||
                ((x.PolicyVersion is not null||x.ModelVersion is not null)&&!HasCalibrationVersions(x)))||
            rows.Select(x=>x.MatchId).Distinct().Count()!=rows.Count)
            throw new ArgumentException("Invalid/duplicate calibration receipt.");
        // Legacy evidence has neither version. Retain its row/count but do not
        // combine unknown models or silently attribute them to a current policy.
        return rows.Where(HasCalibrationVersions)
            .GroupBy(x=>(x.PolicyVersion,x.ModelVersion,x.Kind,x.SkillBand,Bin:Math.Min(9,(int)(x.PredictedTeam0Win*10))))
            .OrderBy(g=>g.Key.PolicyVersion,StringComparer.Ordinal).ThenBy(g=>g.Key.ModelVersion,StringComparer.Ordinal)
            .ThenBy(g=>g.Key.Kind).ThenBy(g=>g.Key.SkillBand,StringComparer.Ordinal).ThenBy(g=>g.Key.Bin)
            .Select(g=>new RankedCalibrationKpi(g.Key.Kind,g.Key.SkillBand,g.Key.Bin,g.Count(),
                g.Average(x=>x.PredictedTeam0Win),g.Average(x=>x.WinningTeam==0?1d:0d),
                g.Average(x=>Math.Pow(x.PredictedTeam0Win-(x.WinningTeam==0?1d:0d),2)),
                g.Key.PolicyVersion!,g.Key.ModelVersion!)).ToArray();
    }

    private static double? Percentile(double[] values,double p)
    {
        if(values.Length==0) return null;
        Array.Sort(values);return values[Math.Max(0,(int)Math.Ceiling(p*values.Length)-1)];
    }
}
