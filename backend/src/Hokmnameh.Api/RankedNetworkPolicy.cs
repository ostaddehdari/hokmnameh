namespace Hokmnameh.Api;

// Server-observed network evidence only. Never accept values from player JSON.
// Region and measurements are not used for identity, sanctions, or commercial decisions.
internal readonly record struct RankedNetworkSnapshot(Guid AccountId,string Region,DateTimeOffset ObservedAt,
    int SampleCount,double RttMs,double JitterMs,double LossRatio);

internal enum RankedNetworkResult { Eligible, MissingOrInvalid, Stale, RegionMismatch, RttRejected, JitterRejected, LossRejected }

internal sealed class RankedNetworkPolicy
{
    internal string Version { get; }
    internal TimeSpan MaximumAge { get; }
    internal int MinimumSamples { get; }
    internal double MaximumRttMs { get; }
    internal double MaximumJitterMs { get; }
    internal double MaximumLossRatio { get; }

    internal RankedNetworkPolicy(string version,TimeSpan maximumAge,int minimumSamples,
        double maximumRttMs,double maximumJitterMs,double maximumLossRatio)
    {
        if(string.IsNullOrWhiteSpace(version)||version.Length>64||maximumAge<=TimeSpan.Zero||
            maximumAge>TimeSpan.FromHours(1)||minimumSamples is <1 or >10000||
            !double.IsFinite(maximumRttMs)||maximumRttMs<=0||maximumRttMs>10000||
            !double.IsFinite(maximumJitterMs)||maximumJitterMs<0||maximumJitterMs>10000||
            !double.IsFinite(maximumLossRatio)||maximumLossRatio<0||maximumLossRatio>1)
            throw new ArgumentException("Invalid ranked network policy.");
        (Version,MaximumAge,MinimumSamples,MaximumRttMs,MaximumJitterMs,MaximumLossRatio)=
            (version,maximumAge,minimumSamples,maximumRttMs,maximumJitterMs,maximumLossRatio);
    }

    internal static bool ValidRegion(string? region)=>region is { Length:>0 and <=32 } &&
        region.All(c=>c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    internal RankedNetworkResult Check(Guid subject,RankedNetworkSnapshot? snapshot,string region,DateTimeOffset now)
    {
        if(subject==Guid.Empty||!ValidRegion(region)||now==default||now.Offset!=TimeSpan.Zero||
            snapshot is not { } s||s.AccountId!=subject||!ValidRegion(s.Region)||s.ObservedAt==default||
            s.ObservedAt.Offset!=TimeSpan.Zero||s.ObservedAt>now||s.SampleCount<MinimumSamples||s.SampleCount>10000||
            !double.IsFinite(s.RttMs)||!double.IsFinite(s.JitterMs)||!double.IsFinite(s.LossRatio)||
            s.RttMs<0||s.JitterMs<0||s.LossRatio<0||s.LossRatio>1)
            return RankedNetworkResult.MissingOrInvalid;
        if(now-s.ObservedAt>MaximumAge) return RankedNetworkResult.Stale;
        if(!string.Equals(s.Region,region,StringComparison.Ordinal)) return RankedNetworkResult.RegionMismatch;
        if(s.RttMs>MaximumRttMs) return RankedNetworkResult.RttRejected;
        if(s.JitterMs>MaximumJitterMs) return RankedNetworkResult.JitterRejected;
        if(s.LossRatio>MaximumLossRatio) return RankedNetworkResult.LossRejected;
        return RankedNetworkResult.Eligible;
    }

    internal Func<RankedLineup,bool> FreezeEvaluator(IReadOnlyDictionary<Guid,RankedNetworkSnapshot> snapshots,
        string region,DateTimeOffset now)
    {
        if(snapshots.Count>RankedCandidateSelection.BatchLimit*2) throw new ArgumentOutOfRangeException(nameof(snapshots));
        var frozen=new Dictionary<Guid,RankedNetworkSnapshot>(snapshots);
        return lineup=>
        {
            Guid[] accounts=[lineup.Team0First.AccountId,lineup.Team0Second.AccountId,lineup.Team1First.AccountId,lineup.Team1Second.AccountId];
            return accounts.Distinct().Count()==4&&accounts.All(a=>frozen.TryGetValue(a,out var s)&&Check(a,s,region,now)==RankedNetworkResult.Eligible);
        };
    }
}

// Non-production policy candidate. The caller supplies an approved version, a synthetic
// model and bounded wait bands. The hard fairness and network limits cannot widen with wait.
internal sealed record RankedWaitBand(TimeSpan StartsAt, double MaximumFavoredSide);
internal sealed class RankedMatchPolicy
{
    internal string Version { get; }
    internal double HardMaximumFavoredSide { get; }
    internal TimeSpan? MixedAfter { get; }
    private readonly RankedWaitBand[] _bands;
    private readonly RankedSkillQuality _skill;
    private readonly RankedNetworkPolicy _network;

    internal RankedMatchPolicy(string version, RankedSkillQuality skill,RankedNetworkPolicy network,
        IReadOnlyList<RankedWaitBand> bands,double hardMaximumFavoredSide,TimeSpan? mixedAfter)
    {
        if(string.IsNullOrWhiteSpace(version)||version.Length>64||skill is null||network is null||
            !double.IsFinite(hardMaximumFavoredSide)||hardMaximumFavoredSide<0.5||hardMaximumFavoredSide>0.60||
            bands is not { Count:4 }||mixedAfter is { } delay&&delay<=TimeSpan.Zero)
            throw new ArgumentException("Incomplete ranked policy.");
        _bands=bands.ToArray();
        TimeSpan[] boundaries=[TimeSpan.Zero,TimeSpan.FromSeconds(20),TimeSpan.FromSeconds(45),TimeSpan.FromSeconds(90)];
        for(int i=0;i<_bands.Length;i++)
            if(_bands[i] is null||_bands[i].StartsAt!=boundaries[i]||!double.IsFinite(_bands[i].MaximumFavoredSide)||
                _bands[i].MaximumFavoredSide<0.5||_bands[i].MaximumFavoredSide>hardMaximumFavoredSide||
                (i==0&&_bands[i].MaximumFavoredSide>0.55)||(i>0&&_bands[i].MaximumFavoredSide<_bands[i-1].MaximumFavoredSide))
                throw new ArgumentException("Invalid ranked wait band.");
        (Version,_skill,_network,HardMaximumFavoredSide,MixedAfter)=(version,skill,network,hardMaximumFavoredSide,mixedAfter);
    }

    internal double MaximumForWait(TimeSpan youngestWait)
    {
        if(youngestWait<TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(youngestWait));
        return _bands.Last(x=>x.StartsAt<=youngestWait).MaximumFavoredSide;
    }

    // Youngest ticket governs relaxation; all tickets must still individually meet consent/wait
    // for Mixed. Network and uncertainty-aware fairness are independently enforced.
    internal RankedCandidateProposal? Select(IReadOnlyList<RankedQueueTicket> tickets,
        IReadOnlyDictionary<Guid,RankedSkill> skills,IReadOnlyDictionary<Guid,RankedNetworkSnapshot> network,
        string region,DateTimeOffset now)
    {
        if(tickets.Count>RankedCandidateSelection.BatchLimit||skills.Count>RankedCandidateSelection.BatchLimit*2)
            throw new ArgumentOutOfRangeException(nameof(tickets));
        var byTicket=tickets.ToDictionary(t=>t.TicketId);
        var frozenSkills=new Dictionary<Guid,RankedSkill>(skills);
        var connectionEligible=_network.FreezeEvaluator(network,region,now);
        decimal? Cost(RankedLineup lineup)
        {
            RankedQueueSeat[] seats=[lineup.Team0First,lineup.Team0Second,lineup.Team1First,lineup.Team1Second];
            var values=new RankedSkill[4];
            for(int i=0;i<4;i++) if(!frozenSkills.TryGetValue(seats[i].AccountId,out values[i])) return null;
            var estimate=_skill.Estimate(values[0],values[1],values[2],values[3]);
            if(estimate is not { } e||!connectionEligible(lineup)) return null;
            var youngest=seats.Select(s=>now-byTicket[s.TicketId].EnqueuedAt).Min();
            if(e.WorstSide>HardMaximumFavoredSide||e.WorstSide>MaximumForWait(youngest)) return null;
            return (decimal)(e.WorstSide-0.5);
        }
        return RankedCandidateSelection.Propose(tickets,now,MixedAfter,Cost);
    }
}
