using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Hokmnameh.Core;
using Hokmnameh.Unity;
using UnityEngine;

// Runs the linked production LAN host, secure channel and shared rules over real
// loopback TCP. Only Unity's field JSON adapter is substituted in this .NET test.
internal static class LanAuthoritySmoke
{
    private static void Require(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("LAN authority: " + label);
    }

    // Records only a synthetic post-handshake frame for replay on the same socket.
    // No plaintext, codes, or frame bytes are written to test logs.
    private sealed class CaptureStream(Stream inner) : Stream
    {
        private MemoryStream? capture;
        internal void BeginCapture() => capture = new MemoryStream();
        internal byte[] FinishCapture()
        {
            var current = capture ?? throw new InvalidOperationException("No capture");
            capture = null;
            using (current) return current.ToArray();
        }
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count)
        {
            capture?.Write(buffer, offset, count);
            inner.Write(buffer, offset, count);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class Guest : IDisposable
    {
        private readonly TcpClient socket = new(AddressFamily.InterNetwork);
        private readonly LanSecureChannel channel;
        private readonly CaptureStream transport;
        internal Guest(int port, string code)
        {
            socket.ReceiveTimeout = 6000;
            socket.SendTimeout = 4000;
            socket.Connect(IPAddress.Loopback, port);
            Require(LanSecureChannel.TryParseCode(code, out var secret), "fixture pairing code");
            transport = new CaptureStream(socket.GetStream());
            try { channel = LanSecureChannel.Connect(transport, secret); }
            finally { Array.Clear(secret, 0, secret.Length); }
        }
        internal void Send(LanPacket packet) => channel.Write(JsonUtility.ToJson(packet));
        internal void SendMalformed(string payload) => channel.Write(payload);
        internal byte[] SendRecorded(LanPacket packet)
        {
            transport.BeginCapture();
            Send(packet);
            return transport.FinishCapture();
        }
        internal void ReplayRaw(byte[] bytes)
        {
            socket.GetStream().Write(bytes, 0, bytes.Length);
        }
        internal Task<bool> ClosedByHost() => Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 32; i++) channel.Read();
                return false;
            }
            catch (IOException) { return true; }
            catch (SocketException) { return true; }
        });
        internal Task<LanPacket> ReadUntil(Func<LanPacket, bool> predicate) => Task.Run(() =>
        {
            for (int i = 0; i < 32; i++)
            {
                var packet = JsonUtility.FromJson<LanPacket>(channel.Read());
                if (predicate(packet)) return packet;
            }
            throw new InvalidOperationException("LAN authority: packet bound");
        });
        public void Dispose() => socket.Dispose();
    }

    private static async Task<T> PumpUntil<T>(LanHost host, Task<T> result)
    {
        var limit = Stopwatch.StartNew();
        while (!result.IsCompleted && limit.Elapsed < TimeSpan.FromSeconds(5))
        {
            host.Pump();
            await Task.Delay(5);
        }
        Require(result.IsCompleted, "packet timeout");
        return await result;
    }

    internal static async Task RunAsync()
    {
        using var host = new LanHost();
        int port = host.Start(IPAddress.Loopback, 0);
        using var g1 = new Guest(port, host.GetJoinCode(1));
        using var g2 = new Guest(port, host.GetJoinCode(2));
        using var g3 = new Guest(port, host.GetJoinCode(3));
        Guest[] guests = { g1, g2, g3 };
        for (int i = 0; i < guests.Length; i++)
        {
            var welcome = await PumpUntil(host, guests[i].ReadUntil(p => p.type == "welcome"));
            Require(welcome.seat == i + 1, "channel-bound seat");
        }
        var cut = await PumpUntil(host, Task.WhenAll(guests.Select(g => g.ReadUntil(p => p.type == "cut-state"))));
        Require(cut.All(p => p.cutSeat == 3 && p.round == 1 && p.version == cut[0].version &&
            p.commitment == cut[0].commitment && LanWire.IsCommitment(p.commitment) && string.IsNullOrEmpty(p.state)),
            "cut exposes only public commitment");
        long version = cut[0].version;
        g1.Send(new LanPacket { type = "cut", cutIndex = 11, version = version });
        var denied = await PumpUntil(host, g1.ReadUntil(p => p.type == "error"));
        Require(host.Game.Round == 0 && host.CutSeat == 3 && denied.type == "error", "wrong seat cannot cut");
        g3.Send(new LanPacket { type = "cut", cutIndex = 17, version = version });
        async Task<LanPacket[]> Views(long after)
        {
            var packets = await PumpUntil(host, Task.WhenAll(guests.Select(g => g.ReadUntil(p => p.type == "state" && p.version > after))));
            Require(packets.All(p => p.version == packets[0].version), "shared authoritative version");
            for (int i = 0; i < packets.Length; i++)
            {
                var packet = packets[i];
                int seat = i + 1;
                var view = JsonUtility.FromJson<GameSnapshot>(packet.state);
                Require(packet.seat == seat && LanWire.IsPrivateRoundView(view, seat), "private seat envelope");
                Require(view.hand.SequenceEqual(host.Game.CardsInHandForAuthority(seat)), "only assigned hand");
                for (int other = 0; other < 4; other++)
                    if (other != seat)
                        Require(!view.hand.Intersect(host.Game.CardsInHandForAuthority(other)).Any(), "no foreign private cards");
                using var doc = JsonDocument.Parse(packet.state);
                Require(!doc.RootElement.TryGetProperty("hands", out _) && !doc.RootElement.TryGetProperty("seed", out _),
                    "no authority-only payload");
                Require(view.matchPoints.SequenceEqual(host.Game.Score) && view.tricksWon.SequenceEqual(host.Game.Tricks),
                    "outcome derives from host rules");
            }
            return packets;
        }
        var dealt = await Views(version);
        Require(host.Game.CutIndex == 17 && host.Game.Phase == GamePhase.ChoosingTrump, "valid cut accepted");
        version = dealt[0].version;
        g2.Send(new LanPacket { type = "trump", suit = 3, version = version });
        await PumpUntil(host, g2.ReadUntil(p => p.type == "error"));
        Require(host.Game.Phase == GamePhase.ChoosingTrump && host.Game.Trump == -1, "guest cannot choose host trump");
        host.LocalChooseTrump(0);
        dealt = await Views(version);
        version = dealt[0].version;
        Require(host.Game.Trump == 0 && host.Game.Phase == GamePhase.Playing, "host trump");
        host.LocalPlay(host.Game.LegalCards(0)[0]);
        dealt = await Views(version);
        version = dealt[0].version;
        int turn = host.Game.Turn;
        Require(turn >= 1 && turn <= 3, "guest turn");
        Guest actor = guests[turn - 1];
        int stolen = host.Game.CardsInHandForAuthority(0)[0];
        actor.Send(new LanPacket { type = "play", card = stolen, version = version });
        await PumpUntil(host, actor.ReadUntil(p => p.type == "error"));
        Require(host.Game.CurrentTrickCount == 1 && host.Game.Turn == turn, "foreign card cannot mutate host");
        int legal = host.Game.LegalCards(turn)[0];
        actor.Send(new LanPacket { type = "play", card = legal, version = version - 1 });
        await PumpUntil(host, actor.ReadUntil(p => p.type == "error"));
        Require(host.Game.CurrentTrickCount == 1, "stale command cannot mutate host");
        actor.Send(new LanPacket { type = "play", card = legal, version = version });
        dealt = await Views(version);
        version = dealt[0].version;
        Require(host.Game.CurrentTrickCount == 2 && !host.Game.CardsInHandForAuthority(turn).Contains(legal), "legal play applied once");
        while (host.Game.CurrentTrickCount != 0)
        {
            int seat = host.Game.Turn;
            int card = host.Game.LegalCards(seat)[0];
            if (seat == 0) host.LocalPlay(card);
            else guests[seat - 1].Send(new LanPacket { type = "play", version = version, card = card });
            dealt = await Views(version);
            version = dealt[0].version;
        }
        Require(host.Game.Tricks.Sum() == 1, "one trick scored exclusively by host core");
        Console.WriteLine("PASS: S05-W01-T02 real LAN host three peers private snapshots, authority-only cut/trump/play and trick result");
    }

    internal static async Task RunSessionAsync()
    {
        using var host = new LanHost();
        int port = host.Start(IPAddress.Loopback, 0);
        string wrongCode;
        do
        {
            var temporary = LanSecureChannel.NewSecret();
            try { wrongCode = LanSecureChannel.FormatCode(temporary); }
            finally { Array.Clear(temporary, 0, temporary.Length); }
        }
        while (Enumerable.Range(1, 3).Any(s => host.GetJoinCode(s) == wrongCode));
        using (var wrong = new Guest(port, wrongCode))
            Require(await PumpUntil(host, wrong.ClosedByHost()), "unknown pairing proof rejected");
        Require(host.ConnectedPlayers == 1 && host.Game.Round == 0, "unknown guest cannot join or mutate table");

        using var g1 = new Guest(port, host.GetJoinCode(1));
        Require((await PumpUntil(host, g1.ReadUntil(p => p.type == "welcome"))).seat == 1, "first seat acquired");
        using (var duplicate = new Guest(port, host.GetJoinCode(1)))
            Require(await PumpUntil(host, duplicate.ClosedByHost()), "occupied seat cannot be paired twice");
        Require(host.ConnectedPlayers == 2 && host.Game.Round == 0, "duplicate claimant cannot replace live seat");

        using var g2 = new Guest(port, host.GetJoinCode(2));
        using var g3 = new Guest(port, host.GetJoinCode(3));
        Require((await PumpUntil(host, g2.ReadUntil(p => p.type == "welcome"))).seat == 2, "seat two");
        Require((await PumpUntil(host, g3.ReadUntil(p => p.type == "welcome"))).seat == 3, "seat three");
        var cut = await PumpUntil(host, g3.ReadUntil(p => p.type == "cut-state"));
        var command = new LanPacket { type = "cut", cutIndex = 23, version = cut.version };
        byte[] frame = g3.SendRecorded(command);
        Require(frame.Length > 0, "encrypted frame captured locally");
        var state = await PumpUntil(host, g3.ReadUntil(p => p.type == "state"));
        Require(host.Game.Round == 1 && host.Game.CutIndex == 23, "first cut accepted once");
        // Same command in a new authenticated frame is stale; same encrypted
        // frame repeated is a sequence violation and must close the connection.
        g3.Send(command);
        await PumpUntil(host, g3.ReadUntil(p => p.type == "error"));
        Require(host.Game.Round == 1 && host.Game.CutIndex == 23 && host.Game.Trump == -1, "stale cut cannot mutate game");
        g3.ReplayRaw(frame);
        Array.Clear(frame, 0, frame.Length);
        Require(await PumpUntil(host, g3.ClosedByHost()), "exact authenticated frame replay rejected");
        var wait = Stopwatch.StartNew();
        while (host.ConnectedPlayers != 3 && wait.Elapsed < TimeSpan.FromSeconds(2))
        {
            host.Pump();
            await Task.Delay(5);
        }
        Require(host.ConnectedPlayers == 3 && (host.ReplacementMask & 8) != 0 &&
            host.Game.Round == 1 && host.Game.CutIndex == 23 && host.Game.Trump == -1,
            "replay only removes peer, not game history");

        using var reclaim = new Guest(port, host.GetJoinCode(3));
        Require((await PumpUntil(host, reclaim.ReadUntil(p => p.type == "welcome"))).seat == 3,
            "authenticated original seat reclaimed");
        var restored = await PumpUntil(host, reclaim.ReadUntil(p => p.type == "state"));
        Require(restored.version > state.version && restored.seat == 3 &&
            LanWire.IsPrivateRoundView(JsonUtility.FromJson<GameSnapshot>(restored.state), 3) &&
            host.Game.Round == 1 && host.Game.CutIndex == 23 && host.ReplacementMask == 0,
            "same seat private snapshot restored with new ownership fence");
        g2.Send(new LanPacket { type = "state", version = restored.version, state = "{\"winnerTeam\":1}" });
        Require(await PumpUntil(host, g2.ClosedByHost()), "authority-shaped command rejected");
        Require(host.Game.Round == 1 && host.Game.CutIndex == 23 && host.Game.Trump == -1 &&
            host.Game.Score.Sum() == 0 && host.Game.Tricks.Sum() == 0 && host.Game.WinnerTeam == -1,
            "forged result never mutates host");
        g1.SendMalformed(JsonUtility.ToJson(new LanPacket{type="ping"}).Replace("\"type\":\"ping\"","\"type\":\"ping\",\"type\":\"ping\""));
        Require(await PumpUntil(host,g1.ClosedByHost()),"authenticated duplicate guest command rejected");
        Console.WriteLine("PASS: S05-W01-T03 unknown code, duplicate seat, stale command, exact frame replay and forged result rejected");
        Console.WriteLine("PASS: S05-W04-T03 canonical authenticated LAN guest command fence");
    }
}
