using System.Data;
using System.Text.Json;
using Npgsql;

namespace Hokmnameh.Api;

internal sealed record RankedDashboardReport(DateTimeOffset From,DateTimeOffset Until,
    int QueueReceipts,int CalibrationReceipts,IReadOnlyList<RankedQueueKpi> Queue,
    IReadOnlyList<RankedCalibrationKpi> Calibration,int UnversionedCalibrationReceipts);
internal sealed class RankedDashboardWindowTooLargeException:InvalidOperationException
{}
internal sealed class RankedDashboardReceiptInvalidException:InvalidOperationException
{}

// Only trusted in-process receipt producers can append. No user or admin HTTP
// writer, no synthetic default data. Receipts are terminal observations, not
// mutable active queue rows. Duplicate IDs with changed evidence are conflicts.
internal sealed class PostgresRankedKpiStore(string connectionString)
{
    private const int Limit=10000;
    internal async Task<bool> RecordQueueAsync(RankedQueueMetric receipt,CancellationToken ct=default)
    {
        _=RankedPolicyTelemetry.Queue([receipt]);
        return await RecordAsync(true,receipt.TicketId,receipt.ObservedUntil,JsonSerializer.Serialize(receipt),ct);
    }
    internal async Task<bool> RecordCalibrationAsync(RankedCalibrationReceipt receipt,DateTimeOffset observedAt,
        CancellationToken ct=default)
    {
        if(!RankedPolicyTelemetry.HasCalibrationVersions(receipt))
            throw new ArgumentException("Calibration receipt requires exact policy and model versions.");
        _=RankedPolicyTelemetry.Calibrate([receipt]);
        return await RecordAsync(false,receipt.MatchId,observedAt,JsonSerializer.Serialize(receipt),ct);
    }
    private async Task<bool> RecordAsync(bool queue,Guid id,DateTimeOffset at,string body,CancellationToken ct)
    {
        if(at==default||at.Offset!=TimeSpan.Zero||at.Ticks%10!=0)throw new ArgumentException("Invalid receipt timestamp.");
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        var table=queue?"ranked_queue_kpi_receipts_v1":"ranked_calibration_kpi_receipts_v1";
        var key=queue?"ticket_id":"match_id";
        await using var insert=new NpgsqlCommand($"INSERT INTO {table}({key},observed_at,body) VALUES(@id,@at,@body::jsonb) ON CONFLICT DO NOTHING",c);
        insert.Parameters.AddWithValue("id",id);insert.Parameters.AddWithValue("at",at);insert.Parameters.AddWithValue("body",body);
        if(await insert.ExecuteNonQueryAsync(ct)==1)return true;
        await using var compare=new NpgsqlCommand($"SELECT observed_at=@at AND body=@body::jsonb FROM {table} WHERE {key}=@id",c);
        compare.Parameters.AddWithValue("id",id);compare.Parameters.AddWithValue("at",at);compare.Parameters.AddWithValue("body",body);
        return await compare.ExecuteScalarAsync(ct) is true;
    }
    internal async Task<RankedDashboardReport> ReadAsync(DateTimeOffset from,DateTimeOffset until,CancellationToken ct=default)
    {
        if(from==default||from.Offset!=TimeSpan.Zero||until.Offset!=TimeSpan.Zero||until<=from||until-from>TimeSpan.FromDays(7))
            throw new ArgumentException("Invalid report window.");
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
        var queue=await ReadAsync<RankedQueueMetric>(c,tx,"ranked_queue_kpi_receipts_v1","ticket_id",from,until,ct);
        var calibration=await ReadAsync<RankedCalibrationReceipt>(c,tx,"ranked_calibration_kpi_receipts_v1","match_id",from,until,ct);
        await tx.CommitAsync(ct);
        try
        {
            return new(from,until,queue.Count,calibration.Count,RankedPolicyTelemetry.Queue(queue),
                RankedPolicyTelemetry.Calibrate(calibration),calibration.Count(x=>!RankedPolicyTelemetry.HasCalibrationVersions(x)));
        }
        catch(ArgumentException){throw new RankedDashboardReceiptInvalidException();}
    }
    private static async Task<List<T>> ReadAsync<T>(NpgsqlConnection c,NpgsqlTransaction tx,string table,string key,
        DateTimeOffset from,DateTimeOffset until,CancellationToken ct) where T:class
    {
        await using var cmd=new NpgsqlCommand($"SELECT {key},observed_at,body::text FROM {table} WHERE observed_at>=@from AND observed_at<@until ORDER BY observed_at,{key} LIMIT @limit",c,tx);
        cmd.Parameters.AddWithValue("from",from);cmd.Parameters.AddWithValue("until",until);cmd.Parameters.AddWithValue("limit",Limit+1);
        var rows=new List<T>();await using var reader=await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            if(rows.Count==Limit)throw new RankedDashboardWindowTooLargeException();
            try
            {
                using var document=JsonDocument.Parse(reader.GetString(2));
                var body=document.RootElement;
                if(body.ValueKind!=JsonValueKind.Object)throw new RankedDashboardReceiptInvalidException();
                // Do not turn missing required fields into default evidence. Legacy
                // calibration receipts deliberately may omit both version fields.
                string[] required=typeof(T)==typeof(RankedQueueMetric)?
                    ["TicketId","QueueType","Region","League","EnqueuedAt","ObservedUntil"]:
                    ["MatchId","Kind","SkillBand","PredictedTeam0Win","WinningTeam"];
                if(required.Any(name=>!body.TryGetProperty(name,out var value)||value.ValueKind==JsonValueKind.Null))
                    throw new RankedDashboardReceiptInvalidException();
                var row=body.Deserialize<T>()??throw new RankedDashboardReceiptInvalidException();
                var id=reader.GetGuid(0);
                if(row is RankedQueueMetric q)
                {
                    if(q.TicketId!=id||q.ObservedUntil!=reader.GetFieldValue<DateTimeOffset>(1))
                        throw new RankedDashboardReceiptInvalidException();
                }
                else if(row is not RankedCalibrationReceipt cal||cal.MatchId!=id)
                    throw new RankedDashboardReceiptInvalidException();
                rows.Add(row);
            }
            catch(JsonException){throw new RankedDashboardReceiptInvalidException();}
        }
        return rows;
    }
}
