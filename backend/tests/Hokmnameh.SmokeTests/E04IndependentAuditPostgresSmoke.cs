using System.Security.Cryptography;
using Hokmnameh.Api;
using Npgsql;

internal static class E04IndependentAuditPostgresSmoke
{
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var db=new NpgsqlConnectionStringBuilder(cs);
        if(db.Database!="hokmnameh_ci"||db.Host is not ("localhost" or "127.0.0.1"))return;
        using var a=ECDsa.Create(ECCurve.NamedCurves.nistP256);using var b=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var store=new E04IndependentAuditStore(cs,a.ExportSubjectPublicKeyInfo(),b.ExportSubjectPublicKeyInfo());
        byte[] Sign(ECDsa key,byte[] body)=>key.SignData(body,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var from=new DateTimeOffset(2097,7,1,0,0,0,TimeSpan.Zero);var until=from.AddHours(1);
        var id=Guid.NewGuid();var missing=Guid.NewGuid();string digest=new('a',64);
        var intake=new E04IntakeWindow(Guid.NewGuid(),from,until,true,[new(id,"r","s",from),new(missing,"r","s",from)]);
        var anchors=new E04AnchorWindow(Guid.NewGuid(),from,until,[new(id,1,digest)]);
        var isg=Sign(a,E04IndependentAuditStore.Canonical(intake));var asg=Sign(b,E04IndependentAuditStore.Canonical(anchors));
        assert(await store.RecordAsync(intake,Sign(b,E04IndependentAuditStore.Canonical(intake)))==E04IndependentAuditWrite.Conflict&&
            await store.RecordAsync(intake with{Complete=false},isg)==E04IndependentAuditWrite.Conflict,"wrong independent signature and changed coverage rejected");
        var writes=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>store.RecordAsync(intake,isg)));
        assert(writes.Count(x=>x==E04IndependentAuditWrite.Appended)==1&&writes.Count(x=>x==E04IndependentAuditWrite.Replay)==3,"durable unique intake concurrent exact replay");
        E04AttemptObservation[] obs=[new(id,E04AttemptObservationKind.Closed,1,digest,true)];
        assert(await store.ReconcileAsync(from,until,obs)==null,"missing independent anchor window cannot report completeness");
        assert(await store.RecordAsync(anchors,asg)==E04IndependentAuditWrite.Appended&&
            await store.RecordAsync(anchors with{Receipt=Guid.NewGuid()},asg)==E04IndependentAuditWrite.Conflict,"exact independent anchor receipt");
        var fresh=new E04IndependentAuditStore(cs,a.ExportSubjectPublicKeyInfo(),b.ExportSubjectPublicKeyInfo());
        assert(await fresh.ReconcileAsync(from,until,obs) is {Allocated:2,VerifiedClosed:1,MissingObservation:1,VerifiedClosureRate:.5,OperatorReviewRequired:true},"restarted reader verifies both signatures and retains missing allocation");
        assert(await fresh.ReconcileAsync(from,until,[new(id,E04AttemptObservationKind.Closed,2,digest,true)]) is {ContradictoryAnchor:1,VerifiedClosed:0},"wrong anchored version remains contradiction");
        using var other=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        assert(await new E04IndependentAuditStore(cs,other.ExportSubjectPublicKeyInfo(),b.ExportSubjectPublicKeyInfo()).ReconcileAsync(from,until,obs)==null,"wrong pinned key cannot read coverage");
        Console.WriteLine("PASS: S12-W04-T03 isolated PostgreSQL independent signed intake and anchor windows; replay, restart, missing coverage and key custody boundary");
    }
}
