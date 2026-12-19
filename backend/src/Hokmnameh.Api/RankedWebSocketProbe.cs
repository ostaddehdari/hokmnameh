using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;

namespace Hokmnameh.Api;

internal sealed record RankedProbeSettings(string Region,string PolicyVersion,int Count,int TimeoutMs,int SpacingMs)
{
    internal bool Valid=>RankedNetworkPolicy.ValidRegion(Region)&&!string.IsNullOrWhiteSpace(PolicyVersion)&&PolicyVersion.Length<=64&&
        Count is >=2 and <=20&&TimeoutMs is >=100 and <=3000&&SpacingMs is >=20 and <=250;
}

internal sealed record RankedProbeObservation(int Sent,int Received,double? RttMs,double? JitterMs,double LossRatio)
{
    internal static RankedProbeObservation From(IReadOnlyList<double?> samples)
    {
        if(samples.Count is <2 or >20||samples.Any(x=>x.HasValue&&(!double.IsFinite(x.Value)||x.Value<0||x.Value>10000)))
            throw new ArgumentException("Invalid server probe samples.");
        var valid=samples.Where(x=>x.HasValue).Select(x=>x!.Value).ToArray();
        return new(samples.Count,valid.Length,valid.Length==0?null:valid.Average(),
            valid.Length<2?null:Enumerable.Range(1,valid.Length-1).Average(i=>Math.Abs(valid[i]-valid[i-1])),
            (double)(samples.Count-valid.Length)/samples.Count);
    }
    internal bool Valid=>Sent is >=2 and <=20&&Received>=0&&Received<=Sent&&
        (Received==0)==!RttMs.HasValue&&(Received<2)==!JitterMs.HasValue&&
        (RttMs==null||double.IsFinite(RttMs.Value)&&RttMs.Value is >=0 and <=10000)&&
        (JitterMs==null||double.IsFinite(JitterMs.Value)&&JitterMs.Value is >=0 and <=10000)&&
        LossRatio==(double)(Sent-Received)/Sent;
}

internal sealed record RankedStoredProbe(Guid ProbeId,string Region,string PolicyVersion,DateTimeOffset ObservedAt,RankedProbeObservation Observation)
{
    internal RankedNetworkSnapshot? Snapshot(Guid actor)=>Observation is {Received:>=2,RttMs:double rtt,JitterMs:double jitter}?
        new(actor,Region,ObservedAt,Observation.Received,rtt,jitter,Observation.LossRatio):null;
}

// Exact observed round-trip includes endpoint echo processing. Omitted or late
// echoes are loss; no client timestamps, RTT fields, region or confidence inputs.
internal static class RankedWebSocketProbe
{
    private sealed class Challenge(int index,long timestamp)
    {
        internal int Index { get; }=index;
        internal long Timestamp { get; }=timestamp;
    }
    internal static async Task<RankedProbeObservation?> MeasureAsync(WebSocket socket,RankedProbeSettings settings,CancellationToken ct)
    {
        if(!settings.Valid)throw new ArgumentException("Invalid probe policy.");
        var challenges=new ConcurrentDictionary<string,Challenge>();
        var samples=new double?[settings.Count];int received=0;
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task<bool> Receive()
        {
            var buffer=new byte[16];
            try
            {
                while(received<settings.Count)
                {
                    var frame=await socket.ReceiveAsync(buffer.AsMemory(),stop.Token);
                    if(frame.MessageType!=WebSocketMessageType.Binary||!frame.EndOfMessage||frame.Count!=buffer.Length)return false;
                    if(!challenges.TryGetValue(Convert.ToHexString(buffer),out var item))return false;
                    if(samples[item.Index].HasValue)continue;
                    var elapsed=Stopwatch.GetElapsedTime(item.Timestamp).TotalMilliseconds;
                    if(elapsed>settings.TimeoutMs)continue;
                    samples[item.Index]=elapsed;received++;
                }
                return true;
            }
            catch(OperationCanceledException) when(stop.IsCancellationRequested){return !ct.IsCancellationRequested;}
            catch(WebSocketException) when(stop.IsCancellationRequested){return !ct.IsCancellationRequested;}
            catch(WebSocketException){return false;}
        }
        var receive=Receive();
        try
        {
            for(int i=0;i<settings.Count;i++)
            {
                if(receive.IsCompleted&&!await receive)return null;
                var nonce=RandomNumberGenerator.GetBytes(16);
                if(!challenges.TryAdd(Convert.ToHexString(nonce),new(i,Stopwatch.GetTimestamp())))return null;
                await socket.SendAsync(nonce.AsMemory(),WebSocketMessageType.Binary,true,ct);
                if(i+1<settings.Count)await Task.Delay(settings.SpacingMs,ct);
            }
            // An omitted echo must not block future challenges or be imputed
            // as a valid RTT. Wait the full configured final observation window.
            var completed=await Task.WhenAny(receive,Task.Delay(settings.TimeoutMs,ct));
            if(completed==receive&&!await receive)return null;
            ct.ThrowIfCancellationRequested();
            stop.Cancel();
            if(!await receive||ct.IsCancellationRequested)return null;
            return RankedProbeObservation.From(samples);
        }
        catch(WebSocketException){return null;}
        finally
        {
            stop.Cancel();
            try{await receive;}catch(OperationCanceledException){}
        }
    }
}

internal sealed class PostgresRankedProbeStore(string cs)
{
    internal async Task<bool> RecordAsync(Guid actor,RankedStoredProbe probe,CancellationToken ct=default)
    {
        var o=probe.Observation;
        if(actor==Guid.Empty||probe.ProbeId==Guid.Empty||!RankedNetworkPolicy.ValidRegion(probe.Region)||
            string.IsNullOrWhiteSpace(probe.PolicyVersion)||probe.PolicyVersion.Length>64||
            probe.ObservedAt==default||probe.ObservedAt.Offset!=TimeSpan.Zero||probe.ObservedAt.Ticks%10!=0||!o.Valid)
            throw new ArgumentException("Invalid server-owned probe receipt.");
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand("""
            INSERT INTO ranked_network_probe_v1(probe_id,account_id,region,policy_version,observed_at,sent_count,sample_count,rtt_ms,jitter_ms,loss_ratio)
            VALUES(@id,@actor,@region,@policy,@at,@sent,@received,@rtt,@jitter,@loss) ON CONFLICT DO NOTHING
            """,c);
        cmd.Parameters.AddWithValue("id",probe.ProbeId);cmd.Parameters.AddWithValue("actor",actor);
        cmd.Parameters.AddWithValue("region",probe.Region);cmd.Parameters.AddWithValue("policy",probe.PolicyVersion);
        cmd.Parameters.AddWithValue("at",probe.ObservedAt);cmd.Parameters.AddWithValue("sent",o.Sent);
        cmd.Parameters.AddWithValue("received",o.Received);cmd.Parameters.Add("rtt",NpgsqlDbType.Double).Value=(object?)o.RttMs??DBNull.Value;
        cmd.Parameters.Add("jitter",NpgsqlDbType.Double).Value=(object?)o.JitterMs??DBNull.Value;cmd.Parameters.AddWithValue("loss",o.LossRatio);
        if(await cmd.ExecuteNonQueryAsync(ct)==1)return true;
        await using var same=new NpgsqlCommand("""
            SELECT account_id=@actor AND region=@region AND policy_version=@policy AND observed_at=@at AND sent_count=@sent
              AND sample_count=@received AND rtt_ms IS NOT DISTINCT FROM @rtt AND jitter_ms IS NOT DISTINCT FROM @jitter AND loss_ratio=@loss
            FROM ranked_network_probe_v1 WHERE probe_id=@id
            """,c);
        foreach(NpgsqlParameter p in cmd.Parameters)same.Parameters.Add(new NpgsqlParameter(p.ParameterName,p.NpgsqlDbType){Value=p.Value});
        return await same.ExecuteScalarAsync(ct) is true;
    }
    internal async Task<RankedStoredProbe?> ReadLatestAsync(Guid actor,string region,string policy,CancellationToken ct=default)
    {
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand("""
            SELECT probe_id,region,policy_version,observed_at,sent_count,sample_count,rtt_ms,jitter_ms,loss_ratio
            FROM ranked_network_probe_v1 WHERE account_id=@actor AND region=@region AND policy_version=@policy
            ORDER BY observed_at DESC,probe_id DESC LIMIT 1
            """,c);
        cmd.Parameters.AddWithValue("actor",actor);cmd.Parameters.AddWithValue("region",region);cmd.Parameters.AddWithValue("policy",policy);
        await using var r=await cmd.ExecuteReaderAsync(ct);if(!await r.ReadAsync(ct))return null;
        return new(r.GetGuid(0),r.GetString(1),r.GetString(2),r.GetFieldValue<DateTimeOffset>(3),new(r.GetInt32(4),r.GetInt32(5),
            r.IsDBNull(6)?null:r.GetDouble(6),r.IsDBNull(7)?null:r.GetDouble(7),r.GetDouble(8)));
    }
}
