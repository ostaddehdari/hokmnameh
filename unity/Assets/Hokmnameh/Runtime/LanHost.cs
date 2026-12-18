#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
    // Host is the sole authority. All gameplay mutations remain on the Unity main thread;
    // bounded transport workers keep I/O, pairing and slow peers away from that thread.
    public sealed class LanHost : IDisposable
    {
        public const int Port = 37991;
        private sealed class Peer
        {
            public readonly TcpClient Client;
            public readonly LanSecureChannel Channel;
            public readonly int Seat;
            public Peer(TcpClient client, LanSecureChannel channel, int seat)
            { Client = client; Channel = channel; Seat = seat; }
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
        private readonly byte[][] _seatSecrets = { Array.Empty<byte>(), LanSecureChannel.NewSecret(), LanSecureChannel.NewSecret(), LanSecureChannel.NewSecret() };
        private TcpListener? _listener;
        private volatile bool _disposed;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private TimeSpan _deadline, _nextHeartbeat;
        private long _version;
        private readonly Guid _matchId;
        private readonly Func<Guid, ulong, string, E04Round> _createCut;
        private E04Round? _pendingCut;
        private int _pendingHakem;
        public HokmGame Game { get; }
        public LanHost() : this(Guid.NewGuid(), E04Shuffle.CreateRandom) { }
        // Production uses the random factory; deterministic acceptance can
        // supply the same committed seed/nonce as a backend authority.
        internal LanHost(Guid matchId, Func<Guid, ulong, string, E04Round> createCut)
        {
            _matchId = matchId;
            _createCut = createCut ?? throw new ArgumentNullException(nameof(createCut));
            Game = new HokmGame(_matchId);
        }
        public int CutSeat => _pendingCut == null ? -1 : (_pendingHakem + 3) % 4;
        public string CutCommitment => _pendingCut?.CommitmentHex ?? "";
        public bool CanCut => CutSeat == 0 && _clock.Elapsed < _deadline;
        public int ReplacementMask
        {
            get { int mask = 0; foreach (int seat in _lostSeats) mask |= 1 << seat; return mask; }
        }
        public int ConnectedPlayers => _peers.Count + 1;
        public string Status { get; private set; } = "Waiting for players";
        public string GetJoinCode(int seat)
        {
            if (seat < 1 || seat > 3) throw new ArgumentOutOfRangeException(nameof(seat));
            return LanSecureChannel.FormatCode(_seatSecrets[seat]);
        }
        public string JoinCodesLabel => "Seat 1: " + GetJoinCode(1) + "\nSeat 2: " + GetJoinCode(2) + "\nSeat 3: " + GetJoinCode(3);

        // Read on the Unity main thread, like Register and Disconnect. A closing
        // peer holds its slot until Disconnect removes it from the table.
        internal bool IsGuestSeatPaired(int seat) => _peers.ContainsKey(seat);
        internal bool IsGuestSeatReclaimable(int seat) => seat is >= 1 and <= 3 &&
            _lostSeats.Contains(seat) && !_peers.ContainsKey(seat);

        public void Start() { Start(IPAddress.Any, Port); }

        // The same listener and authority are exercised on an isolated ephemeral
        // loopback port in the headless smoke test, without exposing test listeners.
        internal int Start(IPAddress address, int port)
        {
            if (_disposed || _listener != null) throw new InvalidOperationException("Host already started or closed");
            var listener = new TcpListener(address, port);
            listener.Start(8);
            _listener = listener;
            _ = Task.Run(() => AcceptLoop(listener));
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private async Task AcceptLoop(TcpListener listener)
        {
            while (!_disposed)
            {
                try
                {
                    var c = await listener.AcceptTcpClientAsync();
                    var remote = c.Client.RemoteEndPoint as IPEndPoint;
                    if (_disposed || remote == null || !LanWire.IsLocalAddress(remote.Address) || _connections.Count >= 8)
                    { c.Close(); continue; }
                    if (!_connections.TryAdd(c, 0)) { c.Close(); continue; }
                    if (_disposed) { c.Close(); _connections.TryRemove(c, out _); return; }
                    _ = Task.Run(() => Pair(c));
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
                var peer = new Peer(c, channel, seat);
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
            // A lost seat may be reclaimed using the SAME private pairing code.
            // The old socket is already removed before it enters _lostSeats; the
            // live peer map prevents two controllers from owning one seat.
            bool reclaim = _lostSeats.Contains(peer.Seat);
            if (_disposed || _peers.ContainsKey(peer.Seat) ||
                (!reclaim && (Game.Round > 0 || _pendingCut != null)))
            { peer.Close(); _connections.TryRemove(peer.Client, out _); return; }
            _peers[peer.Seat] = peer;
            if (reclaim)
            {
                _lostSeats.Remove(peer.Seat);
                // Fence every command from the former connection and publish
                // the new control mask before the next timer decision.
                _version++;
            }
            SendNotice(peer,"welcome","Paired LAN seat");
            Task.Run(() => WriteLoop(peer));
            Task.Run(() => ReadLoop(peer));
            Status = reclaim ? "Seat " + peer.Seat + " returned" : "Players: " + ConnectedPlayers + "/4";
            if (reclaim) Publish();
            else if (_peers.Count == 3) BeginCut(0);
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
            if (_peers.TryGetValue(peer.Seat, out var existing) && ReferenceEquals(existing, peer))
            {
                _peers.Remove(peer.Seat);
                if (Game.Round > 0 || _pendingCut != null)
                {
                    _lostSeats.Add(peer.Seat);
                    Status = "Seat " + peer.Seat + " left; bot takes over";
                    // Ownership changed, not the action deadline. Invalidate in-flight commands.
                    _version++;
                    Publish();
                }
                else Status = "Players: " + ConnectedPlayers + "/4";
            }
            peer.Close();
        }
        private void Receive(Peer peer, string json)
        {
            if (_disposed || peer.Closed || !_peers.TryGetValue(peer.Seat, out var active) || !ReferenceEquals(active, peer)) return;
            if(!RealtimeEnvelope.TryLanPacketJson(json)) { peer.Close(); return; }
            LanPacket packet;
            try { packet = JsonUtility.FromJson<LanPacket>(json); }
            catch (ArgumentException) { peer.Close(); return; }
            // Authenticated frames are not necessarily valid guest commands.
            // Reject an authority-shaped or mixed payload before any mutation.
            if (!LanWire.IsGuestCommand(packet)) { peer.Close(); return; }
            if (packet.type == "ping") return;
            if (packet.type == "cut")
            {
                if (_pendingCut != null && peer.Seat == CutSeat && packet.version == _version &&
                    packet.cutIndex >= 1 && packet.cutIndex <= 51 && _clock.Elapsed < _deadline)
                    FinishCut(packet.cutIndex);
                else
                {
                    SendNotice(peer,"error","Cut unavailable; synchronizing");
                    if (Game.Round > 0 || _pendingCut != null) SendState(peer);
                }
                return;
            }
            if (_pendingCut != null || Game.Round == 0 || Game.Phase == GamePhase.Finished || _lostSeats.Contains(peer.Seat) ||
                packet.version != _version || _clock.Elapsed >= _deadline)
            {
                SendNotice(peer,"error","Move expired; synchronizing");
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
                SendNotice(peer,"error","Illegal move");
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
            _pendingCut = _createCut(_matchId, (ulong)(Game.Round + 1), ClassicRules.ImmutableId);
            _pendingHakem = hakem;
            _version++;
            _deadline = _clock.Elapsed + TimeSpan.FromSeconds(8);
            Publish();
        }
        private void FinishCut(int index)
        {
            var pending = _pendingCut ?? throw new InvalidOperationException("No pending cut");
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
            if (_pendingCut != null || _clock.Elapsed >= _deadline) throw new GameRuleException("Move unavailable");
        }
        private void Changed()
        {
            _version++;
            _deadline = _clock.Elapsed + TimeSpan.FromSeconds(30);
            Publish();
        }
        public void Pump()
        {
            if (_disposed) return;
            // Limit work per frame; network traffic may not indefinitely postpone game timers.
            for (int count = 0; count < 64 && _mainThread.TryDequeue(out var action); count++) action();
            if (_clock.Elapsed >= _nextHeartbeat)
            {
                _nextHeartbeat = _clock.Elapsed + TimeSpan.FromSeconds(5);
                foreach (var peer in _peers.Values) SendNotice(peer,"heartbeat",Status);
            }
            if (_pendingCut != null)
            {
                if (_lostSeats.Contains(CutSeat) || _clock.Elapsed >= _deadline)
                    FinishCut(_pendingCut.CutIndex);
                return;
            }
            if (Game.Round == 0 || Game.Phase == GamePhase.Finished) return;
            if (Game.Phase == GamePhase.Waiting)
            {
                BeginCut(Game.Hakem); return;
            }
            int seat = Game.Phase == GamePhase.ChoosingTrump ? Game.Hakem : Game.Turn;
            if (_lostSeats.Contains(seat) || _clock.Elapsed >= _deadline)
            {
                if (Game.Phase == GamePhase.ChoosingTrump) Game.ChooseTrump(seat, HokmBot.PickTrump(Game, seat));
                else Game.Play(seat, HokmBot.ChooseCard(Game, seat, PracticeDifficultyPresentation.LanReplacementDifficulty));
                Changed();
            }
        }
        private void SendNotice(Peer peer,string type,string message)
        {
            peer.Send(new LanPacket {type=type,seat=peer.Seat,version=_version,
                replacementMask=ReplacementMask,message=message});
        }
        private void SendState(Peer peer)
        {
            if (_pendingCut != null)
                peer.Send(new LanPacket
                {
                    type = "cut-state", version = _version, seat = peer.Seat, cutSeat = CutSeat,
                    round = Game.Round + 1, commitment = _pendingCut.CommitmentHex, replacementMask = ReplacementMask
                });
            else
                peer.Send(new LanPacket
                {
                    type = "state", version = _version, seat = peer.Seat,
                    state = JsonUtility.ToJson(Game.Snapshot(peer.Seat)), replacementMask = ReplacementMask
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
