using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Hokmnameh.Core;
using UnityEngine;

namespace Hokmnameh.Unity
{
    public sealed class LanClient : IDisposable
    {
        private const string Ended = "<ended>"; // not a valid JSON packet
        private TcpClient _socket;
        private readonly ConcurrentQueue<string> _inbox = new ConcurrentQueue<string>();
        private readonly BlockingCollection<string> _outbox = new BlockingCollection<string>(16);
        private volatile bool _disposed;
        private bool _connected, _commandPending;
        private long _version = -1;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private TimeSpan _nextPing;
        public int Seat { get; private set; } = -1;
        public GameSnapshot Snapshot { get; private set; }
        public string Status { get; private set; } = "Not connected";
        public int CutSeat { get; private set; } = -1;
        public string CutCommitment { get; private set; } = "";
        public bool CanCut => _connected && !_commandPending && CutSeat >= 0 && CutSeat == Seat;
        public bool SessionEnded { get; private set; }
        public int ReplacementMask { get; private set; }
        private int _cutRound;
        public bool CanAct => _connected && !_commandPending && CutSeat < 0 && Snapshot != null && Snapshot.yourSeat == Seat &&
            ((Snapshot.phase == (int)GamePhase.ChoosingTrump && Snapshot.hakem == Seat) ||
             (Snapshot.phase == (int)GamePhase.Playing && Snapshot.turn == Seat));

        public Task ConnectAsync(string ip, string joinCode)
        {
            if (_disposed || _socket != null) throw new InvalidOperationException("Client already started or closed");
            if (!IPAddress.TryParse(ip?.Trim(), out var address) || !LanWire.IsLocalAddress(address))
                throw new ArgumentException("Enter the host's local IPv4 address");
            if (!LanSecureChannel.TryParseCode(joinCode, out var secret))
                throw new ArgumentException("Enter the 32-character pairing code supplied privately by the host");
            var socket = new TcpClient(AddressFamily.InterNetwork);
            _socket = socket;
            Status = "Connecting and pairing...";
            return Task.Run(() => ConnectAndRead(socket, address, secret));
        }
        private async Task ConnectAndRead(TcpClient socket, IPAddress address, byte[] secret)
        {
            try
            {
                var connection = socket.ConnectAsync(address, LanHost.Port);
                if (await Task.WhenAny(connection, Task.Delay(8000)) != connection)
                {
                    socket.Close();
                    try { await connection; } catch (Exception) { }
                    throw new IOException("Connection timed out");
                }
                await connection;
                if (_disposed) return;
                socket.NoDelay = true;
                socket.ReceiveTimeout = 8000; socket.SendTimeout = 4000;
                LanSecureChannel channel;
                using (var timer = new Timer(_ => socket.Close(), null, 10000, Timeout.Infinite))
                {
                    channel = LanSecureChannel.Connect(socket.GetStream(), secret);
                    // First encrypted reply proves the host possesses this seat's code.
                    _inbox.Enqueue(channel.Read());
                }
                socket.ReceiveTimeout = 20000;
                Task.Run(() => WriteLoop(socket, channel));
                while (!_disposed)
                {
                    string json = channel.Read();
                    if (_inbox.Count >= 64) throw new IOException("LAN inbox overflow");
                    _inbox.Enqueue(json);
                }
            }
            catch (Exception) { /* no codes, private frames or exception payloads in logs */ }
            finally
            {
                Array.Clear(secret, 0, secret.Length);
                socket.Close();
                _outbox.CompleteAdding();
                if (!_disposed) _inbox.Enqueue(Ended);
            }
        }
        private void WriteLoop(TcpClient socket, LanSecureChannel channel)
        {
            try { foreach (string json in _outbox.GetConsumingEnumerable()) channel.Write(json); }
            catch (Exception) { }
            finally { socket.Close(); }
        }
        public void Pump()
        {
            if (_disposed) return;
            for (int count = 0; count < 64 && _inbox.TryDequeue(out var line); count++)
            {
                if (line == Ended) { EndSession(); break; }
                try
                {
                    var p = JsonUtility.FromJson<LanPacket>(line);
                    if (p == null) throw new ArgumentException("Invalid packet");
                    if (p.type == "welcome" && !_connected && p.seat >= 1 && p.seat <= 3 && p.version >= 0)
                    {
                        Seat = p.seat; _version = p.version; _connected = true;
                        Status = "Paired; waiting for players";
                        _nextPing = _clock.Elapsed;
                    }
                    else if (!_connected) throw new ArgumentException("Missing welcome");
                    else if (p.type == "cut-state")
                    {
                        if (p.seat != Seat || p.version < _version) continue;
                        if (!LanWire.IsReplacementMask(p.replacementMask) ||
                            p.cutSeat < 0 || p.cutSeat > 3 || p.round < 1 || !LanWire.IsCommitment(p.commitment) ||
                            (CutSeat >= 0 &&
                            (_cutRound != p.round || CutCommitment != p.commitment || CutSeat != p.cutSeat)))
                            throw new ArgumentException("Invalid cut state");
                        if (CutSeat < 0 && (p.round != (Snapshot == null ? 1 : Snapshot.round + 1) ||
                            p.version <= _version))
                            throw new ArgumentException("Unexpected cut round");
                        ReplacementMask = p.replacementMask;
                        CutSeat = p.cutSeat; CutCommitment = p.commitment; _cutRound = p.round;
                        Snapshot = null; _version = p.version; _commandPending = false;
                        Status = "Cut pending";
                    }
                    else if (p.type == "state")
                    {
                        if (p.seat != Seat || p.version < _version) continue;
                        var state = JsonUtility.FromJson<GameSnapshot>(p.state);
                        if (!LanWire.IsReplacementMask(p.replacementMask) || !LanWire.IsPrivateRoundView(state, Seat))
                            throw new ArgumentException("Wrong seat, ruleset or deal envelope");
                        if (CutSeat >= 0)
                        {
                            if (p.version <= _version || state.round != _cutRound || state.shuffleCommitment != CutCommitment)
                                throw new ArgumentException("Dealt round does not match the announced commitment");
                        }
                        else if (Snapshot == null || state.round != Snapshot.round ||
                            state.shuffleCommitment != Snapshot.shuffleCommitment || state.cutIndex != Snapshot.cutIndex)
                            throw new ArgumentException("Round or commitment changed without a new cut");
                        ReplacementMask = p.replacementMask;
                        CutSeat = -1; CutCommitment = ""; _cutRound = 0;
                        Snapshot = state; _version = p.version; _commandPending = false;
                        Status = "Local match synchronized";
                    }
                    else if (p.type == "error")
                    { _commandPending = true; Status = p.message; } // wait for authoritative state
                    else if (p.type == "heartbeat")
                    { Status = p.message; }
                    else throw new ArgumentException("Unexpected packet");
                }
                catch (ArgumentException)
                {
                    _socket?.Close(); _outbox.CompleteAdding(); EndSession(); break;
                }
            }
            if (_connected && _clock.Elapsed >= _nextPing)
            {
                _nextPing = _clock.Elapsed + TimeSpan.FromSeconds(8);
                Queue(new LanPacket { type = "ping" });
            }
        }
        public void SelectCut(int index)
        {
            if (!CanCut || index < 1 || index > 51) return;
            if (Queue(new LanPacket { type = "cut", version = _version, cutIndex = index }))
                _commandPending = true;
        }
        public void ChooseTrump(int suit) { Send(new LanPacket { type = "trump", suit = suit }); }
        public void Play(int card) { Send(new LanPacket { type = "play", card = card }); }
        private void Send(LanPacket packet)
        {
            if (!CanAct) return;
            packet.version = _version;
            if (Queue(packet)) _commandPending = true;
        }
        private bool Queue(LanPacket packet)
        {
            try { if (_outbox.TryAdd(JsonUtility.ToJson(packet))) return true; }
            catch (InvalidOperationException) { }
            _socket?.Close(); _outbox.CompleteAdding(); EndSession(); return false;
        }
        private void EndSession()
        {
            if (SessionEnded) return;
            SessionEnded = true;
            Status = Seat >= 1 ? "Host disconnected; local match ended. Start a new table to play again." :
                "Pairing failed. Check local Wi-Fi, IP and your seat code; hotspot may isolate devices.";
            _connected = false; _commandPending = false; Snapshot = null; _version = -1; Seat = -1;
            CutSeat = -1; CutCommitment = ""; _cutRound = 0; ReplacementMask = 0;
        }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _outbox.CompleteAdding(); _socket?.Close();
            _connected = false; Snapshot = null; Seat = -1;
            CutSeat = -1; CutCommitment = ""; _cutRound = 0; ReplacementMask = 0;
        }
    }
}
