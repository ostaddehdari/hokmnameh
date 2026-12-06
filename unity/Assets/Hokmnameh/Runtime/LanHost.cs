using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Hokmnameh.Core;
using UnityEngine;

namespace Hokmnameh.Unity
{
    // Host is the sole authority. All gameplay mutations remain on the Unity main thread;
    // bounded transport workers keep I/O, pairing and slow peers away from that thread.
    public sealed class LanHost : IDisposable
    {
        public const int Port = 37991;
        private sealed class Peer
        {
            public TcpClient Client;
            public LanSecureChannel Channel;
            public int Seat;
            public int PendingCommands;
            public readonly BlockingCollection<string> Outbox = new BlockingCollection<string>(16);
            private int _closed;
            public bool Closed => Volatile.Read(ref _closed) != 0;
            public void Send(LanPacket packet)
            {
                try { if (!Closed && !Outbox.TryAdd(JsonUtility.ToJson(packet))) Close(); }
                catch (InvalidOperationException) { Close(); }
            }
            public void Close()
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0) return;
                Outbox.CompleteAdding();
                Client.Close();
            }
        }
        private readonly ConcurrentQueue<Action> _mainThread = new ConcurrentQueue<Action>();
        private readonly ConcurrentDictionary<TcpClient, byte> _connections = new ConcurrentDictionary<TcpClient, byte>();
        private readonly Dictionary<int, Peer> _peers = new Dictionary<int, Peer>();
        private readonly HashSet<int> _lostSeats = new HashSet<int>();
        private readonly byte[][] _seatSecrets = { null, LanSecureChannel.NewSecret(), LanSecureChannel.NewSecret(), LanSecureChannel.NewSecret() };
        private TcpListener _listener;
        private volatile bool _disposed;
        private DateTime _deadlineUtc = DateTime.UtcNow, _nextHeartbeatUtc = DateTime.UtcNow;
        private long _version;
        private readonly Guid _matchId = Guid.NewGuid();
        private E04Round _pendingCut;
        private int _pendingHakem;
        public HokmGame Game { get; }
        public LanHost() { Game = new HokmGame(_matchId); }
        public int CutSeat => _pendingCut == null ? -1 : (_pendingHakem + 3) % 4;
        public string CutCommitment => _pendingCut?.CommitmentHex ?? "";
        public bool CanCut => CutSeat == 0 && DateTime.UtcNow < _deadlineUtc;
        public int ConnectedPlayers => _peers.Count + 1;
        public string Status { get; private set; } = "Waiting for players";
        public string GetJoinCode(int seat)
        {
            if (seat < 1 || seat > 3) throw new ArgumentOutOfRangeException(nameof(seat));
            return LanSecureChannel.FormatCode(_seatSecrets[seat]);
        }
        public string JoinCodesLabel => "Seat 1: " + GetJoinCode(1) + "\nSeat 2: " + GetJoinCode(2) + "\nSeat 3: " + GetJoinCode(3);

        public void Start()
        {
            if (_disposed || _listener != null) throw new InvalidOperationException("Host already started or closed");
            _listener = new TcpListener(IPAddress.Any, Port);
            _listener.Start(8);
            Task.Run(AcceptLoop);
        }

        private async Task AcceptLoop()
        {
            while (!_disposed)
            {
                try
                {
                    var c = await _listener.AcceptTcpClientAsync();
                    var remote = c.Client.RemoteEndPoint as IPEndPoint;
                    if (_disposed || remote == null || !LanWire.IsLocalAddress(remote.Address) || _connections.Count >= 8)
                    { c.Close(); continue; }
                    if (!_connections.TryAdd(c, 0)) { c.Close(); continue; }
                    if (_disposed) { c.Close(); _connections.TryRemove(c, out _); return; }
                    Task.Run(() => Pair(c));
                }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { return; }
            }
        }
        private void Pair(TcpClient c)
        {
            bool handedOff = false;
            try
            {
                c.NoDelay = true;
                c.ReceiveTimeout = 6000; c.SendTimeout = 4000;
                // Absolute timeout limits half-open/slow pairing attempts, even if bytes trickle in.
                LanSecureChannel channel;
                int seat;
                using (var timer = new Timer(_ => c.Close(), null, 8000, Timeout.Infinite))
                    channel = LanSecureChannel.Accept(c.GetStream(), _seatSecrets, out seat);
                c.ReceiveTimeout = 25000;
                var peer = new Peer { Client = c, Channel = channel, Seat = seat };
                if (_disposed) return;
                _mainThread.Enqueue(() => Register(peer));
                handedOff = true;
            }
            catch (Exception) { /* do not expose pairing secrets or wire payloads */ }
            finally
            {
                if (!handedOff) { c.Close(); _connections.TryRemove(c, out _); }
            }
        }
        private void Register(Peer peer)
        {
            // The HMAC proof established a specific seat; no packet may claim another seat.
            if (_disposed || _peers.ContainsKey(peer.Seat) || Game.Round > 0 || _pendingCut != null)
            { peer.Close(); _connections.TryRemove(peer.Client, out _); return; }
            _peers[peer.Seat] = peer;
            peer.Send(new LanPacket { type = "welcome", seat = peer.Seat, version = _version, message = "Paired LAN seat" });
            Task.Run(() => WriteLoop(peer));
            Task.Run(() => ReadLoop(peer));
            Status = "Players: " + ConnectedPlayers + "/4";
            if (_peers.Count == 3) BeginCut(0);
        }
        private void WriteLoop(Peer peer)
        {
            try { foreach (string json in peer.Outbox.GetConsumingEnumerable()) peer.Channel.Write(json); }
            catch (Exception) { /* closed socket, invalid frame or full queue */ }
            finally { peer.Close(); }
        }
        private void ReadLoop(Peer peer)
        {
            try
            {
                while (!_disposed && !peer.Closed)
                {
                    string json = peer.Channel.Read();
                    if (Interlocked.Increment(ref peer.PendingCommands) > 24)
                    { peer.Close(); break; }
                    _mainThread.Enqueue(() =>
                    {
                        Interlocked.Decrement(ref peer.PendingCommands);
                        Receive(peer, json);
                    });
                }
            }
            catch (Exception) { /* invalid MAC, sequence, timeout or peer loss all fail closed */ }
            finally
            {
                peer.Close();
                _mainThread.Enqueue(() => Disconnect(peer));
            }
        }
        private void Disconnect(Peer peer)
        {
            _connections.TryRemove(peer.Client, out _);
            Peer existing;
            if (_peers.TryGetValue(peer.Seat, out existing) && ReferenceEquals(existing, peer))
            {
                _peers.Remove(peer.Seat);
                if (Game.Round > 0 || _pendingCut != null)
                {
                    _lostSeats.Add(peer.Seat);
                    Status = "Seat " + peer.Seat + " left; bot takes over";
                }
                else Status = "Players: " + ConnectedPlayers + "/4";
            }
            peer.Close();
        }
        private void Receive(Peer peer, string json)
        {
            if (_disposed || peer.Closed || !_peers.TryGetValue(peer.Seat, out var active) || !ReferenceEquals(active, peer)) return;
            LanPacket packet;
            try { packet = JsonUtility.FromJson<LanPacket>(json); }
            catch (ArgumentException) { peer.Close(); return; }
            if (packet == null) { peer.Close(); return; }
            if (packet.type == "ping") return;
            if (packet.type == "cut")
            {
                if (_pendingCut != null && peer.Seat == CutSeat && packet.version == _version &&
                    packet.cutIndex >= 1 && packet.cutIndex <= 51 && DateTime.UtcNow < _deadlineUtc)
                    FinishCut(packet.cutIndex);
                else
                {
                    peer.Send(new LanPacket { type = "error", message = "Cut unavailable; synchronizing" });
                    if (Game.Round > 0 || _pendingCut != null) SendState(peer);
                }
                return;
            }
            if (packet.type != "trump" && packet.type != "play") { peer.Close(); return; }
            if (_pendingCut != null || Game.Round == 0 || Game.Phase == GamePhase.Finished || _lostSeats.Contains(peer.Seat) ||
                packet.version != _version || DateTime.UtcNow >= _deadlineUtc)
            {
                peer.Send(new LanPacket { type = "error", message = "Move expired; synchronizing" });
                if (Game.Round > 0 || _pendingCut != null) SendState(peer);
                return;
            }
            try
            {
                if (packet.type == "trump") Game.ChooseTrump(peer.Seat, packet.suit);
                else Game.Play(peer.Seat, packet.card);
                Changed();
            }
            catch (GameRuleException)
            {
                peer.Send(new LanPacket { type = "error", message = "Illegal move" });
                SendState(peer);
            }
        }
        public void LocalCut(int index)
        {
            if (!CanCut || index < 1 || index > 51) throw new GameRuleException("Cut unavailable");
            FinishCut(index);
        }
        private void BeginCut(int hakem)
        {
            _pendingCut = E04Shuffle.CreateRandom(_matchId, (ulong)(Game.Round + 1), ClassicRules.ImmutableId);
            _pendingHakem = hakem;
            _version++;
            _deadlineUtc = DateTime.UtcNow.AddSeconds(8);
            Publish();
        }
        private void FinishCut(int index)
        {
            var pending = _pendingCut;
            _pendingCut = null;
            using (pending)
            using (var selected = E04Shuffle.WithCut(pending, index))
                Game.StartRound(_pendingHakem, selected);
            Changed();
        }
        public void LocalChooseTrump(int suit)
        {
            CheckLocalDeadline(); Game.ChooseTrump(0, suit); Changed();
        }
        public void LocalPlay(int card)
        {
            CheckLocalDeadline(); Game.Play(0, card); Changed();
        }
        private void CheckLocalDeadline()
        {
            if (_pendingCut != null || DateTime.UtcNow >= _deadlineUtc) throw new GameRuleException("Move unavailable");
        }
        private void Changed()
        {
            _version++;
            _deadlineUtc = DateTime.UtcNow.AddSeconds(30);
            Publish();
        }
        public void Pump()
        {
            if (_disposed) return;
            // Limit work per frame; network traffic may not indefinitely postpone game timers.
            for (int count = 0; count < 64 && _mainThread.TryDequeue(out var action); count++) action();
            if (DateTime.UtcNow >= _nextHeartbeatUtc)
            {
                _nextHeartbeatUtc = DateTime.UtcNow.AddSeconds(5);
                foreach (var peer in _peers.Values) peer.Send(new LanPacket { type = "heartbeat", message = Status });
            }
            if (_pendingCut != null)
            {
                if (_lostSeats.Contains(CutSeat) || DateTime.UtcNow >= _deadlineUtc)
                    FinishCut(_pendingCut.CutIndex);
                return;
            }
            if (Game.Round == 0 || Game.Phase == GamePhase.Finished) return;
            if (Game.Phase == GamePhase.Waiting)
            {
                BeginCut(Game.Hakem); return;
            }
            int seat = Game.Phase == GamePhase.ChoosingTrump ? Game.Hakem : Game.Turn;
            if (_lostSeats.Contains(seat) || DateTime.UtcNow >= _deadlineUtc)
            {
                if (Game.Phase == GamePhase.ChoosingTrump) Game.ChooseTrump(seat, HokmBot.PickTrump(Game, seat));
                else Game.Play(seat, HokmBot.ChooseCard(Game, seat));
                Changed();
            }
        }
        private void SendState(Peer peer)
        {
            if (_pendingCut != null)
                peer.Send(new LanPacket
                {
                    type = "cut-state", version = _version, seat = peer.Seat, cutSeat = CutSeat,
                    round = Game.Round + 1, commitment = _pendingCut.CommitmentHex
                });
            else
                peer.Send(new LanPacket
                {
                    type = "state", version = _version, seat = peer.Seat,
                    state = JsonUtility.ToJson(Game.Snapshot(peer.Seat))
                });
        }
        private void Publish()
        {
            foreach (var peer in _peers.Values) SendState(peer);
        }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _pendingCut?.Dispose(); _pendingCut = null;
            try { _listener?.Stop(); } catch (SocketException) { }
            foreach (Peer peer in _peers.Values) peer.Close();
            foreach (var c in _connections.Keys) c.Close();
            _peers.Clear();
            _connections.Clear();
        }
    }
}
