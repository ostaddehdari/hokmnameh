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
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync();
        DateTimeOffset live;
        using(var q=new NpgsqlCommand("SELECT date_trunc('second',clock_timestamp())",c))
            live=(DateTimeOffset)(await q.ExecuteScalarAsync() is DateTime dt?new DateTimeOffset(dt):throw new InvalidOperationException("database clock"));
        var hour=new DateTimeOffset(live.Year,live.Month,live.Day,live.Hour,0,0,TimeSpan.Zero);
        var ticket=new E04PreallocationTicket(Guid.NewGuid(),Guid.NewGuid(),"r","s",hour,live);
        var sig=Sign(a,E04IndependentAuditStore.Canonical(ticket));
        var concurrent=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>store.RecordPreallocationAsync(ticket,sig)));
        assert(concurrent.Count(x=>x==E04IndependentAuditWrite.Appended)==1&&concurrent.Count(x=>x==E04IndependentAuditWrite.Replay)==3,
            "S12-W04-T03 durable fresh preallocation one append and three exact retries");
        assert(await fresh.RecordPreallocationAsync(ticket,sig)==E04IndependentAuditWrite.Replay&&
            await fresh.RecordPreallocationAsync(ticket with{Attempt=Guid.NewGuid()},sig)==E04IndependentAuditWrite.Conflict&&
            await fresh.RecordPreallocationAsync(ticket,Sign(b,E04IndependentAuditStore.Canonical(ticket)))==E04IndependentAuditWrite.Conflict,
            "S12-W04-T03 preallocation restart replay, wrong scope and wrong pinned key");
        var conflict=ticket with{Attempt=Guid.NewGuid()};
        assert(await store.RecordPreallocationAsync(conflict,Sign(a,E04IndependentAuditStore.Canonical(conflict)))==E04IndependentAuditWrite.Conflict,
            "S12-W04-T03 receipt cannot authorize a second allocation identity");
        var currentIntake=new E04IntakeWindow(Guid.NewGuid(),hour,hour.AddHours(1),true,[new(ticket.Attempt,"r","s",hour)]);
        var currentAnchors=new E04AnchorWindow(Guid.NewGuid(),hour,hour.AddHours(1),[new(ticket.Attempt,1,digest)]);
        assert(await store.RecordAsync(currentIntake,Sign(a,E04IndependentAuditStore.Canonical(currentIntake)))==E04IndependentAuditWrite.Appended&&
            await store.RecordAsync(currentAnchors,Sign(b,E04IndependentAuditStore.Canonical(currentAnchors)))==E04IndependentAuditWrite.Appended&&
            await store.ReconcilePreallocatedAsync(hour,hour.AddHours(1),[new(ticket.Attempt,E04AttemptObservationKind.Closed,1,digest,true)])
                is {DenominatorComplete:false,VerifiedClosureRate:null},
            "S12-W04-T03 open scope cannot certify preallocation denominator");
        // Historical closed-window receipt is a deliberately synthetic DB fixture:
        // a live RecordPreallocationAsync call must refuse this stale issuance.
        var oldHour=hour.AddHours(-2);
        var old=new E04PreallocationTicket(Guid.NewGuid(),Guid.NewGuid(),"r","s",oldHour,oldHour.AddMinutes(1));
        var oldBody=E04IndependentAuditStore.Canonical(old);var oldSig=Sign(a,oldBody);
        assert(await store.RecordPreallocationAsync(old,oldSig)==E04IndependentAuditWrite.Conflict,"S12-W04-T03 expired preallocation not accepted");
        async Task SeedTicket(E04PreallocationTicket t)
        {
            var body=E04IndependentAuditStore.Canonical(t);
            await using var q=new NpgsqlCommand("""
                INSERT INTO e04_preallocation_receipts_v1(attempt_id,receipt_id,utc_hour,issued_at,received_at,key_fingerprint,body,signature,body_hash)
                VALUES(@attempt,@receipt,@hour,@issued,@received,@key,@body,@sig,@hash)
                """,c);
            q.Parameters.AddWithValue("attempt",t.Attempt);q.Parameters.AddWithValue("receipt",t.Receipt);
            q.Parameters.AddWithValue("hour",t.UtcHour);q.Parameters.AddWithValue("issued",t.IssuedAt);
            q.Parameters.AddWithValue("received",t.IssuedAt.AddSeconds(1));q.Parameters.AddWithValue("key",SHA256.HashData(a.ExportSubjectPublicKeyInfo()));
            q.Parameters.AddWithValue("body",body);q.Parameters.AddWithValue("sig",Sign(a,body));q.Parameters.AddWithValue("hash",SHA256.HashData(body));
            await q.ExecuteNonQueryAsync();
        }
        await SeedTicket(old);
        var oldIntake=new E04IntakeWindow(Guid.NewGuid(),oldHour,oldHour.AddHours(1),true,[new(old.Attempt,"r","s",oldHour)]);
        var oldAnchors=new E04AnchorWindow(Guid.NewGuid(),oldHour,oldHour.AddHours(1),[new(old.Attempt,1,digest)]);
        assert(await store.RecordAsync(oldIntake,Sign(a,E04IndependentAuditStore.Canonical(oldIntake)))==E04IndependentAuditWrite.Appended&&
            await store.RecordAsync(oldAnchors,Sign(b,E04IndependentAuditStore.Canonical(oldAnchors)))==E04IndependentAuditWrite.Appended,
            "historical synthetic closed signed windows");
        E04AttemptObservation[] completed=[new(old.Attempt,E04AttemptObservationKind.Closed,1,digest,true)];
        assert(await fresh.ReconcilePreallocatedAsync(oldHour,oldHour.AddHours(1),completed) is {DenominatorComplete:true,VerifiedClosureRate:1},
            "S12-W04-T03 closed synthetic exact durable preallocation set verifies");
        // Mutate only disposable historical fixture metadata to simulate a
        // premature receipt and a migrated legacy row. Production never rewrites receipts.
        async Task FixtureReceiptClock(string stream,string sql)
        {
            await using var q=new NpgsqlCommand(
                "UPDATE e04_independent_audit_windows_v1 SET received_at="+sql+
                " WHERE scope_from=@hour AND scope_until=@until AND stream=@stream",c);
            q.Parameters.AddWithValue("hour",oldHour);q.Parameters.AddWithValue("until",oldHour.AddHours(1));
            q.Parameters.AddWithValue("stream",stream);
            assert(await q.ExecuteNonQueryAsync()==1,"one disposable fixture clock updated");
        }
        await FixtureReceiptClock("intake","scope_until-INTERVAL '1 second'");
        assert(await fresh.ReconcilePreallocatedAsync(oldHour,oldHour.AddHours(1),completed)
            is {DenominatorComplete:false,VerifiedClosureRate:null,OperatorReviewRequired:true}&&
            await fresh.ReconcileAsync(oldHour,oldHour.AddHours(1),completed)
            is {DenominatorComplete:true,VerifiedClosureRate:1},
            "S12-W04-T03 premature complete intake never becomes strict closed-window evidence");
        await FixtureReceiptClock("intake","statement_timestamp()");
        await FixtureReceiptClock("anchors","NULL");
        assert(await fresh.ReconcilePreallocatedAsync(oldHour,oldHour.AddHours(1),completed)
            is {DenominatorComplete:false,VerifiedClosureRate:null,OperatorReviewRequired:true},
            "S12-W04-T03 unclocked legacy anchor cannot prove strict coverage");
        await FixtureReceiptClock("anchors","scope_until-INTERVAL '1 second'");
        assert(await fresh.ReconcilePreallocatedAsync(oldHour,oldHour.AddHours(1),completed)
            is {DenominatorComplete:false,VerifiedClosureRate:null,OperatorReviewRequired:true},
            "S12-W04-T03 premature anchor never becomes strict closed-window evidence");
        await FixtureReceiptClock("anchors","statement_timestamp()+INTERVAL '1 hour'");
        assert(await fresh.ReconcilePreallocatedAsync(oldHour,oldHour.AddHours(1),completed)
            is {DenominatorComplete:false,VerifiedClosureRate:null,OperatorReviewRequired:true},
            "S12-W04-T03 future receipt clock cannot prove strict coverage");
        await FixtureReceiptClock("anchors","statement_timestamp()");
        assert(await fresh.ReconcilePreallocatedAsync(oldHour,oldHour.AddHours(1),completed)
            is {DenominatorComplete:true,VerifiedClosureRate:1},"fixture clocks restored before omitted issue test");
        Console.WriteLine("PASS: S12-W04-T03 strict closed-window receipt clock; premature, legacy and future receipt rejection");
        await SeedTicket(old with{Attempt=Guid.NewGuid(),Receipt=Guid.NewGuid()});
        assert(await fresh.ReconcilePreallocatedAsync(oldHour,oldHour.AddHours(1),completed) is {DenominatorComplete:false,VerifiedClosureRate:null,OperatorReviewRequired:true},
            "S12-W04-T03 even independently signed completeness fails with omitted preallocation receipt");
        Console.WriteLine("PASS: S12-W04-T03 isolated preallocation journal and strict closed-scope coverage; no live allocation custody");
        Console.WriteLine("PASS: S12-W04-T03 isolated PostgreSQL independent signed intake and anchor windows; replay, restart, missing coverage and key custody boundary");
    }
}
