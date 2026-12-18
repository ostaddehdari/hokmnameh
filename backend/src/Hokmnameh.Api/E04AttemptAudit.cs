namespace Hokmnameh.Api;

// Protected operator-side reconciliation only. Opaque intake identifiers are
// assigned by the allocation authority, not derived from a match/account.
// No card, seed, nonce, decrypted proof, full exception or personal identity
// enters the input or aggregate. Independent anchor custody is a caller gate.
internal enum E04AttemptObservationKind { Closed, Interrupted, IntakeFault, ReconciliationPending }
internal sealed record E04IntakeAttempt(Guid Attempt,string RulesVersion,string AlgorithmVersion,DateTimeOffset UtcHour);
internal sealed record E04IndependentAnchor(Guid Attempt,long StateVersion,string MetadataDigest);
internal sealed record E04AttemptObservation(Guid Attempt,E04AttemptObservationKind Kind,long StateVersion,
    string? MetadataDigest,bool LegalReplayVerified);
internal sealed record E04AttemptAuditReport(int Allocated,int VerifiedClosed,int VerifiedInterrupted,int IntakeFault,
    int ReconciliationPending,int MissingObservation,int UnknownAnchor,int ContradictoryAnchor,int OrphanObservations,
    int OrphanAnchors,int ExactDuplicateIntake,int ExactDuplicateObservations,int ExactDuplicateAnchors,
    bool DenominatorComplete,double? VerifiedClosureRate,bool OperatorReviewRequired);

internal static class E04AttemptAudit
{
    // Source completeness is an independent receipt, not inferred from rows
    // seen in the event DB. Exact duplicates are replay; contradictory
    // duplicates fail all aggregate claims. Never classify intent from gaps.
    internal static E04AttemptAuditReport? Reconcile(DateTimeOffset from,DateTimeOffset until,
        IReadOnlyList<E04IntakeAttempt>? intake,IReadOnlyList<E04AttemptObservation>? observations,
        IReadOnlyList<E04IndependentAnchor>? anchors,bool independentIntakeComplete)
    {
        if(!Hour(from)||!Hour(until)||from>=until||until-from>TimeSpan.FromDays(31)||
            intake==null||observations==null||anchors==null||
            intake.Count>100000||observations.Count>100000||anchors.Count>100000)return null;
        var allocations=new Dictionary<Guid,E04IntakeAttempt>();
        var observed=new Dictionary<Guid,E04AttemptObservation>();
        var trusted=new Dictionary<Guid,E04IndependentAnchor>();
        int intakeDup=0,obsDup=0,anchorDup=0;
        foreach(var a in intake)
        {
            if(a==null||a.Attempt==Guid.Empty||!Hour(a.UtcHour)||a.UtcHour<from||a.UtcHour>=until||
                !Version(a.RulesVersion)||!Version(a.AlgorithmVersion)||!Add(allocations,a.Attempt,a,ref intakeDup))return null;
        }
        foreach(var o in observations)
        {
            if(o==null||o.Attempt==Guid.Empty||!Enum.IsDefined(o.Kind)||o.StateVersion<0||
                (o.MetadataDigest!=null&&!Digest(o.MetadataDigest))||
                (o.LegalReplayVerified&&o.Kind!=E04AttemptObservationKind.Closed)||
                !Add(observed,o.Attempt,o,ref obsDup))return null;
        }
        foreach(var a in anchors)
        {
            if(a==null||a.Attempt==Guid.Empty||a.StateVersion<0||!Digest(a.MetadataDigest)||
                !Add(trusted,a.Attempt,a,ref anchorDup))return null;
        }
        int closed=0,interrupted=0,fault=0,pending=0,missing=0,unknown=0,mismatch=0;
        foreach(var id in allocations.Keys)
        {
            if(!observed.TryGetValue(id,out var o)){missing++;continue;}
            // Faults and pending remain explicit. They never become verified
            // interruption, closure or evidence of selective abort.
            if(o.Kind==E04AttemptObservationKind.IntakeFault){fault++;continue;}
            if(o.Kind==E04AttemptObservationKind.ReconciliationPending){pending++;continue;}
            if(!trusted.TryGetValue(id,out var a)||o.MetadataDigest==null){unknown++;continue;}
            if(o.StateVersion!=a.StateVersion||o.MetadataDigest!=a.MetadataDigest){mismatch++;continue;}
            if(o.Kind==E04AttemptObservationKind.Interrupted){interrupted++;continue;}
            if(o.Kind==E04AttemptObservationKind.Closed&&o.LegalReplayVerified){closed++;continue;}
            pending++;
        }
        int orphanObs=observed.Keys.Count(x=>!allocations.ContainsKey(x));
        int orphanAnchor=trusted.Keys.Count(x=>!allocations.ContainsKey(x));
        bool complete=independentIntakeComplete&&orphanObs==0&&orphanAnchor==0;
        bool review=!complete||interrupted+fault+pending+missing+unknown+mismatch>0;
        // Verified closure / independently complete allocations, even when
        // an observed attempt is interrupted, missing or unresolved. Unknown
        // intake completeness never masquerades as a 100% closure rate.
        double? rate=complete&&allocations.Count>0?(double)closed/allocations.Count:null;
        return new(allocations.Count,closed,interrupted,fault,pending,missing,unknown,mismatch,
            orphanObs,orphanAnchor,intakeDup,obsDup,anchorDup,complete,rate,review);
    }
    private static bool Add<T>(Dictionary<Guid,T> rows,Guid id,T value,ref int duplicates)
    {
        if(rows.TryAdd(id,value))return true;
        if(!EqualityComparer<T>.Default.Equals(rows[id],value))return false;
        duplicates++;return true;
    }
    private static bool Hour(DateTimeOffset d)=>d!=default&&d.Offset==TimeSpan.Zero&&d.Ticks%TimeSpan.TicksPerHour==0;
    private static bool Version(string? s)=>s is {Length:>0 and <=64}&&s.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
    private static bool Digest(string? s)=>s is {Length:64}&&s.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
