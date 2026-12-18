using Hokmnameh.Api;
using Hokmnameh.Core.Arena;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using System.Security.Cryptography;
using System.Text.Json;

internal static class ArenaPilotScenarios
{
    private sealed class FixtureClock : TimeProvider
    {
        private long now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp()=>now;
        internal void Advance(long ms)=>now+=ms;
    }
    private sealed class FixtureEnvironment(string environment):IHostEnvironment
    {
        public string EnvironmentName {get;set;}=environment;
        public string ApplicationName {get;set;}="ArenaFixture";
        public string ContentRootPath {get;set;}=".";
        public IFileProvider ContentRootFileProvider {get;set;}=new NullFileProvider();
    }
    internal static void Run(Action<bool,string> assert)
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["Hokm:Arena:Enabled"]="true",
            ["Hokm:Arena:KillSwitch"]="false",
            ["Hokm:Arena:ExperimentRevision"]="synthetic-pilot-v1",
            ["Hokm:Arena:TreatmentPercent"]="100",
            ["Hokm:Arena:AssignmentKeyBase64"]=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        }).Build();
        using var production=new ArenaRollout(config,new FixtureEnvironment("Production"));
        assert(production.GetAdmission(Guid.NewGuid()).Cohort==ArenaCohort.Unavailable,"Arena never enabled by configuration outside Development");
        var clock=new FixtureClock();var metrics=new ArenaBalanceMetrics();
        using var rollout=new ArenaRollout(config,new FixtureEnvironment("Development"));
        using var online=new ArenaOnline(clock,rollout,metrics);
        Guid probe=Guid.NewGuid();
        assert(rollout.GetAdmission(probe)==rollout.GetAdmission(probe),"same generation has stable assignment");
        config["Hokm:Arena:TreatmentPercent"]="0";
        assert(online.Join(probe,true).State=="control","zero treatment means control, no queue");
        config["Hokm:Arena:TreatmentPercent"]="100";
        assert(online.Join(probe,true).State=="waiting"&&online.Join(probe,true).State=="waiting","duplicate same-account join stays one waiting ticket");
        clock.Advance(120_000);
        assert(online.Status(probe).State=="idle","expired waiting ticket removed");
        for(int iteration=0;iteration<4;iteration++)
        {
            var accounts=Enumerable.Range(0,4).Select(_=>Guid.NewGuid()).ToArray();
            for(int i=0;i<4;i++)
            {
                var status=online.Join(accounts[i],iteration<3||i!=3);
                assert(status.State==(i==3?"playing":"waiting"),"four unique synthetic accounts required for allocation");
            }
            var round=online.Status(accounts[0]).RoundId!.Value;
            assert(accounts.All(a=>online.Status(a).RoundId==round),"one frozen roster receives one round");
            assert(online.Join(accounts[0],false).RoundId==round,"active seat retry rejoins existing round");
            var views=accounts.Select(a=>online.Snapshot(a,round)!).ToArray();
            assert(views.Select(v=>v.YourSeat).SequenceEqual(Enumerable.Range(0,4))&&
                views.SelectMany(v=>v.Hand).Distinct().Count()==20,"private five-card opening projections are disjoint");
            Guid outsider=Guid.NewGuid();
            assert(online.Snapshot(outsider,round)==null&&online.Submit(outsider,round,Guid.NewGuid(),1,ArenaActionKind.ChooseTrump,0)==null,"foreign account cannot read or submit to Arena round");
            var hakem=views[0].Hakem;
            var key=Guid.NewGuid();int revision=views[hakem].Revision;
            assert(online.Submit(accounts[hakem],round,key,revision,ArenaActionKind.DelegateTrump,-1)?.Status==ArenaActionStatus.Accepted,"delegation is committed by original actor");
            assert(online.Submit(accounts[hakem],round,key,revision,ArenaActionKind.DelegateTrump,-1)?.Status==ArenaActionStatus.Replayed,"lost acknowledgement returns exact receipt");
            assert(online.Submit(accounts[hakem],round,key,revision,ArenaActionKind.ChooseTrump,0)?.Status==ArenaActionStatus.Conflict,"same ID cannot modify committed action");
            assert(online.Complain(accounts[0],round,ArenaActionKind.DelegateTrump)==ArenaComplaintStatus.NotFinished,"feedback refused before terminal authority outcome");
            if(iteration==2)
            {
                assert(online.Join(outsider,true).State=="waiting","another waiting ticket before kill-switch");
                config["Hokm:Arena:KillSwitch"]="true";
                assert(online.Status(outsider).State=="unavailable"&&online.Join(Guid.NewGuid(),true).State=="unavailable","kill switch clears admission and waiting tickets");
                assert(online.Status(accounts[0]).RoundId==round,"kill switch does not interrupt an allocated round");
            }
            var terminal=online.Snapshot(accounts[0],round)!;
            for(int i=0;i<70&&terminal.Phase!=ArenaPhase.Finished;i++)
            {
                clock.Advance(20_000);
                terminal=online.Snapshot(accounts[0],round)!;
            }
            assert(terminal.Phase==ArenaPhase.Finished&&terminal.WinnerTeam is 0 or 1,"server timeouts reach authoritative terminal round");
            var expected=iteration<3?ArenaComplaintStatus.Recorded:ArenaComplaintStatus.NotEligible;
            assert(online.Complain(accounts[0],round,ArenaActionKind.DelegateTrump)==expected,"balance complaint requires four explicit opt-ins and exposed power");
            if(iteration<3)
                assert(online.Complain(accounts[0],round,ArenaActionKind.DelegateTrump)==ArenaComplaintStatus.Replayed,"repeated complaint does not inflate count");
            var report=metrics.Summary("synthetic-pilot-v1")!;
            var delegatePower=report.Powers.Single(p=>p.Power==ArenaActionKind.DelegateTrump);
            if(iteration<2)assert(delegatePower.ExposedSeatRounds==null&&delegatePower.ComplaintRate==null,"small cohorts are suppressed");
            else assert(delegatePower.ExposedSeatRounds==12&&delegatePower.ComplaintSeatRounds==3&&delegatePower.ComplaintRate==0.25&&delegatePower.SelectionRate==null,"aggregate counts only eligible completed consented rounds, suppresses small selection denominator");
            var json=JsonSerializer.Serialize(report);
            assert(!accounts.Any(a=>json.Contains(a.ToString(),StringComparison.OrdinalIgnoreCase))&&!json.Contains(round.ToString(),StringComparison.OrdinalIgnoreCase),"report omits account and round identifiers");
            clock.Advance(300_000);
            assert(online.Snapshot(accounts[0],round)==null,"terminal round is pruned after retention");
            if(iteration==2)config["Hokm:Arena:KillSwitch"]="false";
        }
        assert(metrics.Summary("new-revision")!.Powers.All(p=>p.ExposedSeatRounds==null),"fresh revision has no inferred statistics");
        ReviewAllPowers(assert);
        Console.WriteLine("PASS: Arena pilot queue, private seats, command replay, expiry, kill switch, consented balance and suppression");
    }
    private static void ReviewAllPowers(Action<bool,string> assert)
    {
        // Independent aggregate arithmetic fixture, not a real session cohort.
        // Each seat has a synthetic opportunity for every power and selects one.
        var power=new[]{ArenaActionKind.DelegateTrump,ArenaActionKind.VetoTrump,
            ArenaActionKind.TransferLead,ArenaActionKind.BreakSuit};
        var metrics=new ArenaBalanceMetrics();const string revision="synthetic-all-powers-v1";
        for(int i=0;i<20;i++)
        {
            int[] pick=i<10?[0,1,2,3]:i<15?[0,2,3,1]:[1,0,3,2];
            var seats=Enumerable.Range(0,4).Select(seat=>new ArenaBalanceSeat(
                power.ToHashSet(),new HashSet<ArenaActionKind>{power[pick[seat]]},seat%2==0)).ToArray();
            assert(metrics.RecordCompletion(revision,seats),"valid synthetic four-seat completed aggregate");
        }
        int[] complaints=[1,4,8,0];int[] wins=[15,5,10,10];
        for(int i=0;i<4;i++)
            for(int n=0;n<complaints[i];n++)assert(metrics.RecordComplaint(revision,power[i]),"synthetic exposed seat complaint accepted");
        var report=metrics.Summary(revision)!;
        assert(report.Powers.Length==4&&report.Interpretation=="consented-completed-seat-rounds-descriptive-not-causal"&&
            report.ComplaintDenominator=="all-seats-in-rounds-exposed-to-power","explicit descriptive scope and complaint denominator");
        for(int i=0;i<4;i++)
        {
            var p=report.Powers.Single(x=>x.Power==power[i]);
            assert(p.EligibleSeatRounds==80&&p.SelectedSeatRounds==20&&p.SelectionRate==0.25&&
                p.WinningSelections==wins[i]&&p.WinRateOnSelection==wins[i]/20.0&&p.ExposedSeatRounds==80&&
                p.ComplaintSeatRounds==complaints[i]&&p.ComplaintRate==complaints[i]/80.0&&
                p.ReviewState=="descriptive-review-ready","per-power exact synthetic choice, win and complaint denominators");
        }
        assert(metrics.Summary("unobserved-revision")!.Powers.All(x=>x.ReviewState=="insufficient-denominators"),
            "unobserved revision cannot be described as balanced");
        Console.WriteLine("PASS: S14-W03-T03 all four powers synthetic descriptive rates and per-power denominator review");
    }
}
