using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

namespace Hokmnameh.Api;

// Before allocation, a separately authorized issuer signs only opaque attempt
// identity, exact rules/algorithm and UTC scope. No game outcome is an input.
// This is a durable pilot adapter, not registration with the game allocator.
internal sealed record E04PreallocationTicket(Guid Receipt,Guid Attempt,string RulesVersion,
    string AlgorithmVersion,DateTimeOffset UtcHour,DateTimeOffset IssuedAt);
internal sealed partial class E04IndependentAuditStore
{
    internal static byte[] Canonical(E04PreallocationTicket t)=>JsonSerializer.SerializeToUtf8Bytes(new
    {domain="hokm-e04-preallocation-v1",t.Receipt,t.Attempt,t.RulesVersion,t.AlgorithmVersion,t.UtcHour,t.IssuedAt});
    private static bool Valid(E04PreallocationTicket t)=>t!=null&&t.Receipt!=Guid.Empty&&t.Attempt!=Guid.Empty&&
        t.UtcHour!=default&&t.UtcHour<=DateTimeOffset.MaxValue.AddHours(-1)&&
        t.IssuedAt.Offset==TimeSpan.Zero&&t.IssuedAt.Ticks%TimeSpan.TicksPerSecond==0&&
        t.IssuedAt>=t.UtcHour&&t.IssuedAt<t.UtcHour.AddHours(1)&&
        E04AttemptAudit.Reconcile(t.UtcHour,t.UtcHour.AddHours(1),[Attempt(t)],[],[],false)!=null;
    private static E04IntakeAttempt Attempt(E04PreallocationTicket t)=>
        new(t.Attempt,t.RulesVersion,t.AlgorithmVersion,t.UtcHour);

    internal async Task<E04IndependentAuditWrite> RecordPreallocationAsync(E04PreallocationTicket ticket,byte[] signature,
        CancellationToken ct=default)
    {
        if(!Valid(ticket))return E04IndependentAuditWrite.Conflict;
        var body=Canonical(ticket);
        if(body.Length>4096||!Signature(_intakeKey,body,signature))return E04IndependentAuditWrite.Conflict;
        var hash=SHA256.HashData(body);var finger=SHA256.HashData(_intakeKey);
        await using var c=new NpgsqlConnection(_cs);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await using(var cmd=new NpgsqlCommand("""
            INSERT INTO e04_preallocation_receipts_v1(attempt_id,receipt_id,utc_hour,issued_at,received_at,key_fingerprint,body,signature,body_hash)
            SELECT @attempt,@receipt,@hour,@issued,statement_timestamp(),@key,@body,@sig,@hash
            WHERE @issued<=statement_timestamp() AND statement_timestamp()-@issued<=INTERVAL '2 minutes'
              AND statement_timestamp()<@hour+INTERVAL '1 hour'
            ON CONFLICT DO NOTHING
            """,c,tx))
        {
            cmd.Parameters.AddWithValue("attempt",ticket.Attempt);cmd.Parameters.AddWithValue("receipt",ticket.Receipt);
            cmd.Parameters.AddWithValue("hour",ticket.UtcHour);cmd.Parameters.AddWithValue("issued",ticket.IssuedAt);
            cmd.Parameters.AddWithValue("key",finger);cmd.Parameters.AddWithValue("body",body);cmd.Parameters.AddWithValue("sig",signature);
            cmd.Parameters.AddWithValue("hash",hash);
            if(await cmd.ExecuteNonQueryAsync(ct)==1){await tx.CommitAsync(ct);return E04IndependentAuditWrite.Appended;}
        }
        // Exact retry is allowed even after the short issue window. It is not
        // permission to allocate again: the allocator still must deduplicate.
        await using var read=new NpgsqlCommand("""
            SELECT attempt_id,receipt_id,utc_hour,issued_at,received_at,key_fingerprint,body,signature,body_hash
            FROM e04_preallocation_receipts_v1 WHERE attempt_id=@attempt
            """,c,tx);read.Parameters.AddWithValue("attempt",ticket.Attempt);
        await using var row=await read.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct)&&ReadTicket(row) is { } saved&&Canonical(saved).SequenceEqual(body)
            ?E04IndependentAuditWrite.Replay:E04IndependentAuditWrite.Conflict;
    }

    private E04PreallocationTicket? ReadTicket(NpgsqlDataReader row)
    {
        byte[] bytes=row.GetFieldValue<byte[]>(6);
        if(bytes.Length>4096||!SHA256.HashData(_intakeKey).SequenceEqual(row.GetFieldValue<byte[]>(5))||
            !SHA256.HashData(bytes).SequenceEqual(row.GetFieldValue<byte[]>(8))||!Signature(_intakeKey,bytes,row.GetFieldValue<byte[]>(7)))
            return null;
        E04PreallocationTicket? ticket;
        try{ticket=JsonSerializer.Deserialize<E04PreallocationTicket>(bytes);}catch(JsonException){return null;}
        if(ticket==null||!Valid(ticket)||!Canonical(ticket).SequenceEqual(bytes)||ticket.Attempt!=row.GetGuid(0)||
            ticket.Receipt!=row.GetGuid(1)||ticket.UtcHour!=row.GetFieldValue<DateTimeOffset>(2)||
            ticket.IssuedAt!=row.GetFieldValue<DateTimeOffset>(3))return null;
        var received=row.GetFieldValue<DateTimeOffset>(4);
        return received>=ticket.IssuedAt&&received-ticket.IssuedAt<=TimeSpan.FromMinutes(2)&&
            received<ticket.UtcHour.AddHours(1)?ticket:null;
    }

    // Never treat the intake's completeness declaration alone as strict
    // preallocation coverage. Scope must have ended, and independently signed
    // durable issue rows must exactly match every signed intake row.
    private async Task<bool> HasExactPreallocationCoverage(NpgsqlConnection c,NpgsqlTransaction tx,
        E04IntakeWindow intake,CancellationToken ct)
    {
        await using(var time=new NpgsqlCommand("SELECT statement_timestamp()>=@until",c,tx))
        {
            time.Parameters.AddWithValue("until",intake.Until);
            if(await time.ExecuteScalarAsync(ct) is not true)return false;
        }
        var pending=intake.Rows.ToDictionary(x=>x.Attempt);
        await using var cmd=new NpgsqlCommand("""
            SELECT attempt_id,receipt_id,utc_hour,issued_at,received_at,key_fingerprint,body,signature,body_hash
            FROM e04_preallocation_receipts_v1 WHERE utc_hour>=@from AND utc_hour<@until
            ORDER BY attempt_id LIMIT 100001
            """,c,tx);
        cmd.Parameters.AddWithValue("from",intake.From);cmd.Parameters.AddWithValue("until",intake.Until);
        await using var rows=await cmd.ExecuteReaderAsync(ct);
        while(await rows.ReadAsync(ct))
        {
            var ticket=ReadTicket(rows);
            if(ticket==null||!pending.Remove(ticket.Attempt,out var expected)||expected!=Attempt(ticket))return false;
        }
        return pending.Count==0;
    }
}
