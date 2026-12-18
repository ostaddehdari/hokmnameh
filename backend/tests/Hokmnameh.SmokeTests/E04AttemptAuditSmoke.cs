using Hokmnameh.Api;

internal static class E04AttemptAuditSmoke
{
    internal static void Run()
    {
        static void Need(bool value,string name){if(!value)throw new InvalidOperationException("E04 attempt audit: "+name);}
        var from=new DateTimeOffset(2026,1,1,0,0,0,TimeSpan.Zero);var until=from.AddHours(1);
        var ids=Enumerable.Range(0,8).Select(_=>Guid.NewGuid()).ToArray();
        var intake=ids.Select(id=>new E04IntakeAttempt(id,"rules-v1","shuffle-v1",from)).ToArray();
        var hash=new string('a',64);var mismatch=new string('b',64);
        E04AttemptObservation O(int i,E04AttemptObservationKind kind,string? digest= null,bool replay=false)=>new(ids[i],kind,1,digest,replay);
        var observed=new[]{
            O(0,E04AttemptObservationKind.Closed,hash,true), O(1,E04AttemptObservationKind.Interrupted,hash),
            O(2,E04AttemptObservationKind.IntakeFault),O(3,E04AttemptObservationKind.ReconciliationPending),
            O(5,E04AttemptObservationKind.Closed,hash,true),O(6,E04AttemptObservationKind.Closed,mismatch,true),
            O(7,E04AttemptObservationKind.Closed,hash,false)
        };
        var anchors=new[]{new E04IndependentAnchor(ids[0],1,hash),new E04IndependentAnchor(ids[1],1,hash),
            new E04IndependentAnchor(ids[6],1,hash),new E04IndependentAnchor(ids[7],1,hash)};
        var report=E04AttemptAudit.Reconcile(from,until,[..intake,intake[0]],[..observed,observed[0]],[..anchors,anchors[0]],true);
        Need(report is {Allocated:8,VerifiedClosed:1,VerifiedInterrupted:1,IntakeFault:1,ReconciliationPending:2,
            MissingObservation:1,UnknownAnchor:1,ContradictoryAnchor:1,ExactDuplicateIntake:1,ExactDuplicateObservations:1,
            ExactDuplicateAnchors:1,VerifiedClosureRate:.125,OperatorReviewRequired:true},"all allocation paths remain in denominator, dedupe replay");
        Need(E04AttemptAudit.Reconcile(from,until,intake,observed,anchors,false)?.VerifiedClosureRate==null,"unknown authoritative intake cannot claim rate");
        Need(E04AttemptAudit.Reconcile(from,until,intake,[..observed,observed[0] with {StateVersion=2}],anchors,true)==null,
            "conflicting duplicate observation rejects aggregate");
        Need(E04AttemptAudit.Reconcile(from,until,intake,observed,[..anchors,anchors[0] with {MetadataDigest=mismatch}],true)==null,
            "contradictory independent anchor replay rejects aggregate");
        Need(E04AttemptAudit.Reconcile(from,until,intake,[..observed,observed[0] with {Attempt=Guid.NewGuid()}],anchors,true)
            is {OrphanObservations:1,DenominatorComplete:false,VerifiedClosureRate:null},"orphan invalidates coverage");
        Need(E04AttemptAudit.Reconcile(from,until,[],[],[],true) is {Allocated:0,VerifiedClosureRate:null},"zero denominator unknown");
        Need(E04AttemptAudit.Reconcile(from,until,[intake[0] with {UtcHour=until}],[],[],true)==null,"out-of-window intake rejected");
        Console.WriteLine("PASS: S12-W04-T03 E04 independent-intake reconciliation: missing/interruptions retained; contradictory anchors, duplicates and unknown denominator fail closed");
    }
}
