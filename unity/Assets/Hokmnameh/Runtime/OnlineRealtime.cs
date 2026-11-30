#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Hokmnameh.Unity
{
    // Transport only. The Unity main thread drains snapshots and updates the UI.
    internal sealed class OnlineRealtime : IDisposable
    {
        private readonly Uri _uri;
        private readonly string _token;
        private readonly ConcurrentQueue<string> _states = new ConcurrentQueue<string>();
        private readonly SemaphoreSlim _writer = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private ClientWebSocket? _socket;
        private volatile bool _connected;
        public bool IsConnected => _connected;

        public OnlineRealtime(string baseUrl, string roomId, string token)
        {
            var builder = new UriBuilder(baseUrl.TrimEnd('/') + "/ws/rooms/" + Uri.EscapeDataString(roomId));
            builder.Scheme = builder.Scheme == "https" ? "wss" : "ws";
            _uri = builder.Uri;
            _token = token;
            _ = RunAsync();
        }

        public bool TryRead(out string message)
        {
            if (_states.TryDequeue(out var value)) { message = value; return true; }
            message = string.Empty;
            return false;
        }

        public void Acknowledge(long stateVersion)
        {
            if (stateVersion >= 0 && _connected)
                _ = SendAsync("{\"type\":\"ack\",\"stateVersion\":" + stateVersion + "}");
        }

        private async Task SendAsync(string text)
        {
            try
            {
                var ct = _lifetime.Token;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                await _writer.WaitAsync(deadline.Token).ConfigureAwait(false);
                try
                {
                    var socket = _socket;
                    if (socket?.State == WebSocketState.Open)
                    {
                        var bytes = Encoding.UTF8.GetBytes(text);
                        await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, deadline.Token)
                            .ConfigureAwait(false);
                    }
                }
                finally { _writer.Release(); }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (OperationCanceledException) { _connected = false; AbortCurrentSocket(); }
            catch (WebSocketException) { _connected = false; AbortCurrentSocket(); }
            catch (ObjectDisposedException) { _connected = false; }
        }

        private void AbortCurrentSocket()
        {
            try { _socket?.Abort(); } catch (ObjectDisposedException) { }
        }

        private async Task RunAsync()
        {
            var ct = _lifetime.Token;
            var delaySeconds = 1;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using (var socket = new ClientWebSocket())
                    {
                        _socket = socket;
                        socket.Options.SetRequestHeader("Authorization", "Bearer " + _token);
                        await socket.ConnectAsync(_uri, ct).ConfigureAwait(false);
                        _connected = true;
                        delaySeconds = 1;
                        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var heartbeat = HeartbeatAsync(session.Token);
                        var buffer = new byte[8192];
                        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
                        {
                            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                            using (var message = new MemoryStream())
                            {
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
                                {
                                    // Replaceable state: the main thread can resync over HTTP after any gap.
                                    while (_states.TryDequeue(out _)) { }
                                    _states.Enqueue(text);
                                }
                            }
                        }
                        _connected = false;
                        session.Cancel();
                        if (socket.State == WebSocketState.Open) socket.Abort();
                        await heartbeat.ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception) { _connected = false; }
                finally { _socket = null; _connected = false; }
                try { await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                delaySeconds = Math.Min(delaySeconds * 2, 16);
            }
        }

        private async Task HeartbeatAsync(CancellationToken ct)
        {
            while (_connected && !ct.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                if (_connected) await SendAsync("{\"type\":\"ping\"}").ConfigureAwait(false);
            }
        }

        public void Dispose()
        {
            _connected = false;
            _lifetime.Cancel();
            try { _socket?.Abort(); } catch (ObjectDisposedException) { }
        }
    }
}
