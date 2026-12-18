#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Hokmnameh.Unity
{
    // A single replaceable snapshot and cumulative ACK, scoped to one connection.
    // A negative epoch means the corresponding connection has ended; zero is initial.
    internal sealed class RealtimeMailbox
    {
        private readonly object _gate = new object();
        private long _epoch;
        private string? _state;
        private long _offeredAck = -1;
        private long _takenAck = -1;
        private readonly SemaphoreSlim _wake = new SemaphoreSlim(0, 1);
        public long Epoch { get { lock (_gate) return _epoch; } }

        public long Begin()
        {
            lock (_gate)
            {
                _epoch = Math.Abs(_epoch) + 1;
                _state = null;
                _offeredAck = _takenAck = -1;
                return _epoch;
            }
        }

        public void End(long epoch)
        {
            lock (_gate)
            {
                if (epoch <= 0 || _epoch != epoch) return;
                _epoch = -epoch;
                _state = null;
            }
        }

        public void Publish(long epoch, string message)
        {
            lock (_gate)
            {
                if (epoch > 0 && _epoch == epoch) _state = message;
            }
        }

        public bool TryRead(out string message, out long epoch)
        {
            lock (_gate)
            {
                epoch = _epoch;
                message = _state ?? string.Empty;
                if (_epoch <= 0 || _state == null) return false;
                _state = null;
                return true;
            }
        }

        public void Acknowledge(long epoch, long version)
        {
            lock (_gate)
            {
                if (epoch <= 0 || _epoch != epoch || version < 0 || version <= _offeredAck) return;
                _offeredAck = version;
                // At most one signal and one cumulative ACK, even if the main thread
                // consumes snapshots much faster than the network can send.
                if (_wake.CurrentCount == 0) _wake.Release();
            }
        }

        public long TakeAck(long epoch)
        {
            lock (_gate)
            {
                if (epoch <= 0 || _epoch != epoch || _offeredAck <= _takenAck) return -1;
                return _takenAck = _offeredAck;
            }
        }

        public Task<bool> WaitForAckAsync(TimeSpan timeout, CancellationToken ct) =>
            _wake.WaitAsync(timeout, ct);
    }

    // A transport heartbeat is not evidence that the projected table is current.
    // Time inputs are monotonic seconds, supplied by the Unity main thread.
    internal static class OnlineAuthorityFreshness
    {
        internal const double FallbackSeconds = 6;
        internal const double LiveSeconds = 20;
        internal const double VerifyAfterSeconds = 8;
        internal const double RetrySeconds = 3;

        internal static bool Recent(double now, double snapshotAt, double maxAge)
        {
            double age = now - snapshotAt;
            return age >= 0 && age <= maxAge;
        }

        internal static bool IsFresh(double now, double httpAt, double socketAt,
            bool unchanged, bool liveSocket) => unchanged &&
            (liveSocket
                ? Recent(now, Math.Max(httpAt, socketAt), LiveSeconds)
                : Recent(now, httpAt, FallbackSeconds));

        internal static bool ShouldVerify(double now, double httpAt, double socketAt,
            bool liveSocket, bool waiting, double lastAttempt) =>
            now - lastAttempt >= RetrySeconds &&
            (waiting || !liveSocket || !Recent(now, Math.Max(httpAt, socketAt), VerifyAfterSeconds));
    }

    // Scope auxiliary presentation reads to one authority generation, even
    // when the same room, identity and exact terminal version survive a loss.
    internal sealed class RoomProjectionFence
    {
        internal long Generation { get; private set; }
        internal void Invalidate() => Generation++;
        internal bool Accept(long ticket, bool authorityFresh) => Matches(ticket, Generation, authorityFresh);
        internal static bool Matches(long captured, long current, bool authorityFresh) =>
            authorityFresh && captured == current;
    }

    // Transport only. The Unity main thread drains snapshots and updates the UI.
    internal sealed class OnlineRealtime : IDisposable
    {
        private readonly Uri _uri;
        private readonly string _token;
        private readonly RealtimeMailbox _mailbox = new RealtimeMailbox();
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private volatile ClientWebSocket? _socket;
        public long ConnectionEpoch => _mailbox.Epoch;
        public bool IsConnected => ConnectionEpoch > 0;

        public OnlineRealtime(string baseUrl, string roomId, string token)
        {
            var builder = new UriBuilder(baseUrl.TrimEnd('/') + "/ws/rooms/" + Uri.EscapeDataString(roomId));
            builder.Scheme = builder.Scheme == "https" ? "wss" : "ws";
            _uri = builder.Uri;
            _token = token;
            _ = RunAsync();
        }

        public bool TryRead(out string message, out long epoch) => _mailbox.TryRead(out message, out epoch);
        public void Acknowledge(long epoch, long stateVersion) => _mailbox.Acknowledge(epoch, stateVersion);

        private static async Task SendAsync(ClientWebSocket socket, string text, CancellationToken ct)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var bytes = Encoding.UTF8.GetBytes(text);
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, deadline.Token)
                .ConfigureAwait(false);
        }

        private static void Abort(ClientWebSocket? socket)
        {
            try { socket?.Abort(); } catch (ObjectDisposedException) { }
        }

        private async Task RunAsync()
        {
            var ct = _lifetime.Token;
            var delaySeconds = 1;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var socket = new ClientWebSocket();
                    _socket = socket;
                    socket.Options.SetRequestHeader("Authorization", "Bearer " + _token);
                    socket.Options.SetRequestHeader(ClientReleaseProtocol.Header, ClientReleaseProtocol.Version);
                    socket.Options.SetRequestHeader(ClientReleaseProtocol.RulesHeader, ClientReleaseProtocol.Rules);
                    using (var connectDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        connectDeadline.CancelAfter(TimeSpan.FromSeconds(15));
                        await socket.ConnectAsync(_uri, connectDeadline.Token).ConfigureAwait(false);
                    }
                    ct.ThrowIfCancellationRequested();
                    using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var epoch = _mailbox.Begin();
                    var connectedFor = Stopwatch.StartNew();
                    var writer = SendLoopAsync(socket, epoch, session.Token);
                    try
                    {
                        var buffer = new byte[8192];
                        while (socket.State == WebSocketState.Open && !session.IsCancellationRequested)
                        {
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                            using var message = new MemoryStream();
                            timeout.CancelAfter(TimeSpan.FromSeconds(45));
                            WebSocketReceiveResult result;
                            do
                            {
                                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token)
                                    .ConfigureAwait(false);
                                if (result.MessageType == WebSocketMessageType.Close) break;
                                if (result.MessageType != WebSocketMessageType.Text || message.Length + result.Count > 65536)
                                    throw new IOException("Unexpected or oversized realtime frame");
                                message.Write(buffer, 0, result.Count);
                            } while (!result.EndOfMessage);
                            if (result.MessageType == WebSocketMessageType.Close) break;
                            var text = Encoding.UTF8.GetString(message.ToArray());
                            if (text.Contains("\"type\":\"state\""))
                                _mailbox.Publish(epoch, text);
                        }
                    }
                    finally
                    {
                        // Also execute on receive timeout, cancellation or frame failure.
                        // Never let the previous heartbeat or ACK use a replacement socket.
                        _mailbox.End(epoch);
                        session.Cancel();
                        Abort(socket);
                        await writer.ConfigureAwait(false);
                        if (connectedFor.Elapsed >= TimeSpan.FromSeconds(30)) delaySeconds = 1;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception) { }
                finally { _socket = null; }
                try { await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                delaySeconds = Math.Min(delaySeconds * 2, 16);
            }
        }

        private async Task SendLoopAsync(ClientWebSocket socket, long epoch, CancellationToken ct)
        {
            var clock = Stopwatch.StartNew();
            var interval = TimeSpan.FromSeconds(15);
            var nextHeartbeat = interval;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (clock.Elapsed >= nextHeartbeat)
                    {
                        await SendAsync(socket, "{\"type\":\"ping\"}", ct).ConfigureAwait(false);
                        nextHeartbeat = clock.Elapsed + interval;
                    }
                    var version = _mailbox.TakeAck(epoch);
                    if (version >= 0)
                    {
                        await SendAsync(socket, "{\"type\":\"ack\",\"stateVersion\":" +
                            version.ToString(CultureInfo.InvariantCulture) + "}", ct).ConfigureAwait(false);
                        continue;
                    }
                    var wait = nextHeartbeat - clock.Elapsed;
                    if (wait > TimeSpan.Zero) await _mailbox.WaitForAckAsync(wait, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception)
            {
                _mailbox.End(epoch);
                Abort(socket);
            }
        }

        public void Dispose()
        {
            _lifetime.Cancel();
            _mailbox.End(_mailbox.Epoch);
            Abort(_socket);
        }
    }
}
