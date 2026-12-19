using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Hokmnameh.Unity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

// Real ClientWebSocket, actual TCP loopback Kestrel and the production mailbox.
// Only the authority frames/credentials are synthetic; no physical radio or Unity.
internal static class RealtimeTransportSmoke
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("Realtime transport: " + label);
    }

    private static async Task Text(WebSocket socket, string value, CancellationToken ct, bool fragment = false)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (fragment)
        {
            // Split a multibyte Persian glyph in the middle of the message.
            int split = Array.FindIndex(bytes, x => x >= 128) + 1;
            Check(split > 1 && split < bytes.Length, "fragment fixture");
            await socket.SendAsync(new ArraySegment<byte>(bytes, 0, split), WebSocketMessageType.Text, false, ct);
            await socket.SendAsync(new ArraySegment<byte>(bytes, split, bytes.Length - split), WebSocketMessageType.Text, true, ct);
        }
        else await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
    }

    private static async Task<long> ReadAck(WebSocket socket, CancellationToken ct)
    {
        var bytes = new byte[2048];
        while (true)
        {
            var data = await socket.ReceiveAsync(new ArraySegment<byte>(bytes), ct);
            Check(data.MessageType == WebSocketMessageType.Text && data.EndOfMessage, "bounded client command");
            using var json = JsonDocument.Parse(bytes.AsMemory(0, data.Count));
            var kind = json.RootElement.GetProperty("type").GetString();
            if (kind == "ack") return json.RootElement.GetProperty("stateVersion").GetInt64();
            Check(kind == "ping", "only heartbeat or ACK");
        }
    }

    private static async Task<(string Body, long Epoch)> Read(OnlineRealtime realtime, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (realtime.TryRead(out string body, out long epoch)) return (body, epoch);
            await Task.Delay(10, ct);
        }
    }

    internal static async Task RunAsync()
    {
        foreach (string invalid in new[]
        {
            "{\"type\":\"pong\",\"data\":{\"type\":\"state\",\"stateVersion\":99}}",
            "{\"type\":\"state\",\"stateVersion\":1,\"type\":\"pong\"}",
            "{\"type\":\"state\",\"stateVersion\":1,\"stateVersion\":2}",
            "{\"type\":\"state\",\"stateVersion\":-1}",
            "{\"type\":\"state\",\"stateVersion\":1.0}",
            "{\"type\":\"state\",\"stateVersion\":01}",
            "{\"type\":\"state\",\"stateVersion\":9223372036854775808}",
            "{\"type\":\"state\",\"payload\":{\"stateVersion\":12}}",
            "{\"type\":\"state\",\"stateVersion\":12}{}",
            "{\"\\u0074ype\":\"state\",\"stateVersion\":12}",
            "{\"type\":\"state\",\"stateVersion\":12,\"payload\":[}}",
            "{\"type\":\"state\",\"stateVersion\":999,\"payload\":{\"note\":}}",
            "{\"type\":\"state\",\"stateVersion\":999,\"payload\":{\"note\":true,}}",
            "{\"type\":\"state\",\"stateVersion\":999,\"payload\":[1,]}",
            "{\"type\":\"state\",\"stateVersion\":999,\"payload\":[1 2]}",
            "{\"type\":\"state\",\"stateVersion\":999,\"payload\":{\"x\":01}}",
            "{\"type\":\"state\",\"stateVersion\":999,\"payload\":{\"x\":1e}}",
            "{\"type\":\"state\",\"stateVersion\":999,\"payload\":{\"x\":truex}}",
            "{\"type\":\"state\",\"stateVersion\":999,\"payload\":{\"x\":\"\\q\"}}",
            "{\"type\":\"state\",\"stateVersion\":999,\"payload\":{\"x\":1,\"x\":2}}",
            "{\"type\":\"state\",\"stateVersion\":999,\"payload\":{\"x\":1,\"\\u0078\":2}}",
            "{\"type\":\"state\",\"stateVersion\":999,\"roomId\":\"first\",\"roomId\":\"other\"}",
            "{\"type\":\"state\",\"stateVersion\":999,\"payload\":" + new string('[', 65) + "0" + new string(']', 65) + "}"
        }) Check(!RealtimeEnvelope.TryStateVersion(invalid, out _), "non-state or ambiguous top-level frame");
        const string newest = "{ \"stateVersion\" : 12, \"payload\":{\"note\":\"سلام\",\"type\":\"other\"}, \"type\" : \"state\" }";
        Check(RealtimeEnvelope.TryStateVersion(newest, out var version) && version == 12, "top-level field order and fragmented Unicode");
        Check(RealtimeEnvelope.TryStateVersion("{\"type\":\"state\",\"stateVersion\":13,\"payload\":{\"nested\":[null,true,false,{},[], -0.5e+2, 0, \"\\u0633\\n\"]}}", out var nestedVersion)
            && nestedVersion == 13, "canonical nested values and escaped text");
        var mailbox = new RealtimeMailbox();
        long mb = mailbox.Begin();
        mailbox.Publish(mb, newest, 12);
        mailbox.Publish(mb, "older", 11);
        Check(mailbox.TryRead(out string message, out _) && message == newest, "older state cannot replace pending newer version");
        mailbox.Publish(mb, "older after consume", 11);
        Check(!mailbox.TryRead(out _, out _), "high-watermark survives mailbox drain");

        // These are shape fixtures; the actual authority projections are tested
        // separately in EndToEndQaScenarios. A real socket sees the full envelope.
        string Frame(long v,bool push=true) => JsonSerializer.Serialize(new Dictionary<string,object?>
        {
            [push?"state":"game"]=null,["stateVersion"]=v,["room"]=new {id="fixture",code="QA",mode="free",
                rulesetVersion="iranian-hokm-classic-v1",playerCount=1,phase=0,started=false,
                cutPhase=(string?)null,cutDeadline=(string?)null},
            ["snapshotProof"]=null,["isYourTurn"]=false,["isYourCut"]=false,["yourControl"]="human",
            ["controlEpoch"]=0,["turnDeadline"]=null,["payload"]=new {note="سلام"},
            // HTTP must not have a WS type; unknown extension fields remain allowed.
            [push?"type":"fixture"]=push?"state":"http",["roomId"]="fixture"
        },new JsonSerializerOptions { Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        string firstFrame=Frame(12),http=Frame(12,false);
        Check(RealtimeEnvelope.TryRoomStateVersion(http,false,out var httpVersion)&&httpVersion==12,
            "canonical HTTP room state");
        foreach(var bad in new[]{
            http.Replace("\"stateVersion\":12","\"stateVersion\":12,\"StateVersion\":13"),
            http.Replace("\"stateVersion\":12,",""),
            http.Replace("\"isYourTurn\":false,",""),
            http.Replace("\"controlEpoch\":0","\"controlEpoch\":0.0"),
            http.Replace("\"playerCount\":1","\"playerCount\":1,\"playerCount\":2"),
            http.Replace("\"started\":false,",""),
            http.Replace("\"snapshotProof\":null","\"snapshotProof\":{}"),
            http.Replace("\"game\":null","\"game\":{}"),
            firstFrame
        }) Check(!RealtimeEnvelope.TryRoomStateVersion(bad,false,out _),"ambiguous/incomplete HTTP room envelope");
        Check(RealtimeEnvelope.TryRoomStateVersion(firstFrame,true,out var pushVersion)&&pushVersion==12&&
              !RealtimeEnvelope.TryRoomStateVersion(newest,true,out _),"full push shape required before mailbox");
        Console.WriteLine("PASS: S04-W02-T03 canonical complete HTTP and WebSocket room envelopes reject duplicates, defaulted fields and wrong types");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var board = Guid.NewGuid().ToString("D");
        var fixtureBearer = "fixture-" + Guid.NewGuid().ToString("N");
        var firstSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstAck = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAck = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        int connections = 0;

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.UseWebSockets();
        app.MapGet("/ws/rooms/{roomId}", async (HttpContext context, string roomId) =>
        {
            if (!context.WebSockets.IsWebSocketRequest || roomId != board ||
                context.Request.Headers.Authorization.ToString() != "Bearer " + fixtureBearer ||
                context.Request.Headers[ClientReleaseProtocol.Header].ToString() != ClientReleaseProtocol.Version ||
                context.Request.Headers[ClientReleaseProtocol.RulesHeader].ToString() != ClientReleaseProtocol.Rules)
            { context.Response.StatusCode = 403; return; }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var ct = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, deadline.Token);
            int attempt = Interlocked.Increment(ref connections);
            try
            {
                if (attempt == 1)
                {
                    await Text(socket, firstFrame, ct.Token, fragment: true);
                    await Text(socket, Frame(11), ct.Token);
                    await Text(socket, "{\"type\":\"pong\"}", ct.Token);
                    firstSent.TrySetResult();
                    firstAck.TrySetResult(await ReadAck(socket, ct.Token));
                    // Reject a malformed high cursor and end its connection.
                    // It must not merely preserve the old authority lease.
                    await Text(socket, "{\"type\":\"state\",\"stateVersion\":9999,\"payload\":{\"state\":}}", ct.Token);
                }
                else if (attempt == 2)
                {
                    // Even valid JSON that omits the actual room projection
                    // cannot poison the replacement connection.
                    await Text(socket, "{\"type\":\"state\",\"stateVersion\":9998}", ct.Token);
                }
                else if (attempt == 3)
                {
                    await Text(socket, Frame(14), ct.Token);
                    secondAck.TrySetResult(await ReadAck(socket, ct.Token));
                    await Text(socket, new string('x',65537),ct.Token);
                }
                else if (attempt == 4)
                {
                    await Text(socket,Frame(15),ct.Token);
                    await Task.Delay(Timeout.Infinite,ct.Token);
                }
                else await Task.Delay(Timeout.Infinite, ct.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (WebSocketException) when (attempt>=1) { }
            catch (Exception ex)
            {
                firstSent.TrySetException(ex); firstAck.TrySetException(ex); secondAck.TrySetException(ex);
            }
        });

        await app.StartAsync(deadline.Token);
        try
        {
            using var realtime = new OnlineRealtime(app.Urls.Single(), board, fixtureBearer);
            await firstSent.Task.WaitAsync(deadline.Token);
            var initial = await Read(realtime, deadline.Token);
            Check(initial.Epoch > 0 && initial.Body == firstFrame, "actual client retained highest valid UTF-8 envelope");
            realtime.Acknowledge(initial.Epoch, 12);
            Check(await firstAck.Task.WaitAsync(deadline.Token) == 12, "actual socket ACK for current snapshot");
            var recovered = await Read(realtime, deadline.Token);
            Check(recovered.Epoch > initial.Epoch &&
                RealtimeEnvelope.TryStateVersion(recovered.Body, out var n) && n == 14,
                "malformed and incomplete envelopes ended their connections; valid replacement restored");
            realtime.Acknowledge(initial.Epoch, long.MaxValue);
            realtime.Acknowledge(recovered.Epoch, 14);
            Check(await secondAck.Task.WaitAsync(deadline.Token) == 14, "old transport ACK not sent on new socket");
            var afterOversize=await Read(realtime,deadline.Token);
            Check(afterOversize.Epoch>recovered.Epoch && RealtimeEnvelope.TryRoomStateVersion(afterOversize.Body,true,out var finalVersion)&&finalVersion==15,
                "oversize frame ended replacement and later valid state restores");
            Check(Volatile.Read(ref connections) == 4, "exactly four isolated connections");
            Console.WriteLine("PASS: S04-W02-T03 actual ClientWebSocket loopback, fragmented Persian UTF-8, stale/ambiguous frame rejection, oversized reconnect and ACK isolation");
            Console.WriteLine("PASS: S04-W02-T03 malformed nested JSON and incomplete projection end authority transport without poisoning the next mailbox");
        }
        finally
        {
            deadline.Cancel();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(stop.Token);
        }
    }
}
