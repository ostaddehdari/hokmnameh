using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

namespace Hokmnameh.Api;

internal sealed record E04IntakeWindow(Guid Receipt,DateTimeOffset From,DateTimeOffset Until,bool Complete,E04IntakeAttempt[] Rows);
internal sealed record E04AnchorWindow(Guid Receipt,DateTimeOffset From,DateTimeOffset Until,E04IndependentAnchor[] Rows);
internal enum E04IndependentAuditWrite { Appended,Replay,Conflict }

// The operator supplies independently maintained public keys (exact P-256 SPKI).
// No key generation, secrets, HTTP command, or default authority in production.
internal sealed partial class E04IndependentAuditStore
{
    private readonly string _cs;private readonly byte[] _intakeKey,_anchorKey;
    internal E04IndependentAuditStore(string cs,byte[] intakePublic,byte[] anchorPublic)
    {
        _cs=cs;_intakeKey=ValidateKey(intakePublic);_anchorKey=ValidateKey(anchorPublic);
        if(_intakeKey.SequenceEqual(_anchorKey))throw new ArgumentException("Independent keys required");
    }
    private static byte[] ValidateKey(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);using var e=ECDsa.Create();e.ImportSubjectPublicKeyInfo(key,out var read);
        if(read!=key.Length||e.KeySize!=256||e.ExportParameters(false).Curve.Oid.Value!="1.2.840.10045.3.1.7")throw new ArgumentException("P-256 public key required");
        return e.ExportSubjectPublicKeyInfo();
    }
    // Explicit domain separation. Sign exact sorted metadata, UTC scope, coverage
    // and receipt; never sign or store shuffled cards, seeds or proof contents.
    internal static byte[] Canonical(E04IntakeWindow w)=>JsonSerializer.SerializeToUtf8Bytes(new
    {domain="hokm-e04-intake-v1",w.Receipt,w.From,w.Until,w.Complete,Rows=w.Rows.OrderBy(x=>x.Attempt).ToArray()});
    internal static byte[] Canonical(E04AnchorWindow w)=>JsonSerializer.SerializeToUtf8Bytes(new
    {domain="hokm-e04-anchors-v1",w.Receipt,w.From,w.Until,Rows=w.Rows.OrderBy(x=>x.Attempt).ToArray()});
    private static bool Signature(byte[] key,byte[] body,byte[] signature)
    {
        if(signature is not {Length:64}||body.Length is <1 or >24000000)return false;
        using var e=ECDsa.Create();e.ImportSubjectPublicKeyInfo(key,out _);
        return e.VerifyData(body,signature,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
    private static bool Valid(E04IntakeWindow w)=>w!=null&&w.Receipt!=Guid.Empty&&w.Rows!=null&&w.Rows.All(x=>x!=null)&&
        E04AttemptAudit.Reconcile(w.From,w.Until,w.Rows,[],[],w.Complete) is {ExactDuplicateIntake:0};
    private static bool Valid(E04AnchorWindow w)=>w!=null&&w.Receipt!=Guid.Empty&&w.Rows!=null&&w.Rows.All(x=>x!=null)&&
        E04AttemptAudit.Reconcile(w.From,w.Until,[],[],w.Rows,false) is {ExactDuplicateAnchors:0};
    internal Task<E04IndependentAuditWrite> RecordAsync(E04IntakeWindow w,byte[] signature,CancellationToken ct=default)=>
        Valid(w)?Record(w.From,w.Until,"intake",w.Receipt,Canonical(w),signature,_intakeKey,ct):Task.FromResult(E04IndependentAuditWrite.Conflict);
    internal Task<E04IndependentAuditWrite> RecordAsync(E04AnchorWindow w,byte[] signature,CancellationToken ct=default)=>
        Valid(w)?Record(w.From,w.Until,"anchors",w.Receipt,Canonical(w),signature,_anchorKey,ct):Task.FromResult(E04IndependentAuditWrite.Conflict);
    private async Task<E04IndependentAuditWrite> Record(DateTimeOffset from,DateTimeOffset until,string stream,Guid receipt,byte[] body,
        byte[] signature,byte[] key,CancellationToken ct)
    {
        if(!Signature(key,body,signature))return E04IndependentAuditWrite.Conflict;
        var hash=SHA256.HashData(body);var finger=SHA256.HashData(key);
        await using var c=new NpgsqlConnection(_cs);await c.OpenAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        void Bind(NpgsqlCommand q){q.Parameters.AddWithValue("from",from);q.Parameters.AddWithValue("until",until);q.Parameters.AddWithValue("stream",stream);}
        await using(var q=new NpgsqlCommand("""
            INSERT INTO e04_independent_audit_windows_v1(scope_from,scope_until,stream,receipt_id,key_fingerprint,body,signature,body_hash)
            VALUES(@from,@until,@stream,@id,@key,@body,@sig,@hash) ON CONFLICT DO NOTHING
            """,c,tx))
        {
            Bind(q);q.Parameters.AddWithValue("id",receipt);q.Parameters.AddWithValue("key",finger);q.Parameters.AddWithValue("body",body);
            q.Parameters.AddWithValue("sig",signature);q.Parameters.AddWithValue("hash",hash);
            if(await q.ExecuteNonQueryAsync(ct)==1){await tx.CommitAsync(ct);return E04IndependentAuditWrite.Appended;}
        }
        await using var prior=new NpgsqlCommand("""
            SELECT receipt_id,key_fingerprint,body,signature,body_hash FROM e04_independent_audit_windows_v1
            WHERE scope_from=@from AND scope_until=@until AND stream=@stream
            """,c,tx);Bind(prior);await using var r=await prior.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)&&r.GetGuid(0)==receipt&&finger.SequenceEqual(r.GetFieldValue<byte[]>(1))&&
            body.SequenceEqual(r.GetFieldValue<byte[]>(2))&&Signature(key,body,r.GetFieldValue<byte[]>(3))&&
            hash.SequenceEqual(r.GetFieldValue<byte[]>(4))?E04IndependentAuditWrite.Replay:E04IndependentAuditWrite.Conflict;
    }

    // Both independent windows are mandatory, even for zero rows. Recheck
    // signatures/hash/scope on every read. Return aggregate only.
    internal Task<E04AttemptAuditReport?> ReconcileAsync(DateTimeOffset from,DateTimeOffset until,
        IReadOnlyList<E04AttemptObservation> observations,CancellationToken ct=default)=>
        ReconcileCoreAsync(from,until,observations,false,ct);
    internal Task<E04AttemptAuditReport?> ReconcilePreallocatedAsync(DateTimeOffset from,DateTimeOffset until,
        IReadOnlyList<E04AttemptObservation> observations,CancellationToken ct=default)=>
        ReconcileCoreAsync(from,until,observations,true,ct);
    private async Task<E04AttemptAuditReport?> ReconcileCoreAsync(DateTimeOffset from,DateTimeOffset until,
        IReadOnlyList<E04AttemptObservation> observations,bool requirePreallocated,CancellationToken ct)
    {
        if(E04AttemptAudit.Reconcile(from,until,[],[],[],false)==null)return null;
        await using var c=new NpgsqlConnection(_cs);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
        await using var q=new NpgsqlCommand("""
            SELECT stream,receipt_id,key_fingerprint,body,signature,body_hash,
                COALESCE(received_at>=scope_until AND received_at<=statement_timestamp(),false)
            FROM e04_independent_audit_windows_v1
            WHERE scope_from=@from AND scope_until=@until ORDER BY stream
            """,c,tx);q.Parameters.AddWithValue("from",from);q.Parameters.AddWithValue("until",until);
        E04IntakeWindow? intake=null;E04AnchorWindow? anchors=null;
        bool intakeReceivedAfterClose=false,anchorsReceivedAfterClose=false;
        await using var r=await q.ExecuteReaderAsync(ct);
        while(await r.ReadAsync(ct))
        {
            var stream=r.GetString(0);byte[] key=stream=="intake"?_intakeKey:_anchorKey;
            byte[] body=r.GetFieldValue<byte[]>(3);
            if(!SHA256.HashData(key).SequenceEqual(r.GetFieldValue<byte[]>(2))||
                !SHA256.HashData(body).SequenceEqual(r.GetFieldValue<byte[]>(5))||!Signature(key,body,r.GetFieldValue<byte[]>(4)))return null;
            try
            {
                if(stream=="intake")
                {
                    intake=JsonSerializer.Deserialize<E04IntakeWindow>(body);
                    intakeReceivedAfterClose=r.GetBoolean(6);
                    if(intake==null||intake.Receipt!=r.GetGuid(1)||intake.From!=from||intake.Until!=until||
                        !Valid(intake)||!Canonical(intake).SequenceEqual(body))return null;
                }
                else if(stream=="anchors")
                {
                    anchors=JsonSerializer.Deserialize<E04AnchorWindow>(body);
                    anchorsReceivedAfterClose=r.GetBoolean(6);
                    if(anchors==null||anchors.Receipt!=r.GetGuid(1)||anchors.From!=from||anchors.Until!=until||
                        !Valid(anchors)||!Canonical(anchors).SequenceEqual(body))return null;
                }
                else return null;
            }
            catch(JsonException){return null;}
        }
        await r.DisposeAsync();
        if(intake==null||anchors==null)return null;
        bool complete=intake.Complete;
        // A signed declaration stored while a window was still open is not a
        // closed-window receipt. Legacy receipts without a recorded clock are
        // intentionally insufficient, even if their signatures remain valid.
        if(requirePreallocated&&complete) complete=intakeReceivedAfterClose&&anchorsReceivedAfterClose&&
            await HasExactPreallocationCoverage(c,tx,intake,ct);
        return E04AttemptAudit.Reconcile(from,until,intake.Rows,observations,anchors.Rows,complete);
    }
}
