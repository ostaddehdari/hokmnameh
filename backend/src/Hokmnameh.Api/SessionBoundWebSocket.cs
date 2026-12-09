using System.Diagnostics;
using System.Net.WebSockets;
using Microsoft.Extensions.Logging;

namespace Hokmnameh.Api;

// The room can only write through this socket. Keep the original session binding
// even when another session for the same account is issued. No client claims,
// credential material, account IDs, card contents or proof values are logged.
internal sealed class SessionBoundWebSocket : WebSocket
{
    private static readonly TimeSpan AuthorizationTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MonitorInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InboundWindow = TimeSpan.FromSeconds(10);
    private const int InboundPermitLimit = 64;
    // Leave capacity for ordinary HTTP/worker DB traffic. Excess concurrent
    // socket checks wait only until their existing authorization deadline.
    private static readonly SemaphoreSlim ProcessAuthorization = new(32, 32);
    private readonly WebSocket _inner;
    private readonly Func<CancellationToken, Task<bool>> _sessionCheck;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _authorization = new(1, 1);
    private readonly SemaphoreSlim _writes = new(1, 1);
    private int _stopped;
    // A WebSocket supports one receiver. This frame budget is checked before DB
    // validation so a control-frame flood cannot produce an unbounded query rate.
    private long _windowStart = Stopwatch.GetTimestamp();
    private int _receivedFrames;

    internal SessionBoundWebSocket(WebSocket inner, Func<CancellationToken, Task<bool>> sessionCheck, ILogger logger)
    {
        _inner = inner;
        _sessionCheck = sessionCheck;
        _logger = logger;
    }

    public override WebSocketCloseStatus? CloseStatus => _inner.CloseStatus;
    public override string? CloseStatusDescription => _inner.CloseStatusDescription;
    public override string? SubProtocol => _inner.SubProtocol;
    public override WebSocketState State => Volatile.Read(ref _stopped) != 0 ? WebSocketState.Aborted : _inner.State;

    public override void Abort()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        try { _inner.Abort(); }
        catch (ObjectDisposedException) { }
    }

    private WebSocketException Reject(SocketStopReason reason)
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
        {
            _logger.LogWarning(new EventId(3013, "SocketAccessStopped"),
                "Established room socket stopped: {Reason}", reason);
            try { _inner.Abort(); }
            catch (ObjectDisposedException) { }
        }
        return new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
    }

    private enum SocketStopReason { SessionInactive, AuthorizationUnavailable, FrameBudgetExceeded }

    private async Task AuthorizeAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _stopped) != 0)
            throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);

        // At most one active DB check per connection, no positive verdict is
        // cached between frames. The entire wait/check shares one deadline.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AuthorizationTimeout);
        bool entered = false, processEntered = false;
        bool active;
        try
        {
            await _authorization.WaitAsync(timeout.Token);
            entered = true;
            if (Volatile.Read(ref _stopped) != 0)
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
            await ProcessAuthorization.WaitAsync(timeout.Token);
            processEntered = true;
            if (Volatile.Read(ref _stopped) != 0)
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
            active = await _sessionCheck(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Request shutdown is not an authorization failure; still no frame
            // can be accepted or sent on an interrupted check.
            throw;
        }
        catch (WebSocketException) when (Volatile.Read(ref _stopped) != 0)
        {
            throw;
        }
        catch (Exception)
        {
            // A failed/expired query is not permission. Avoid exception details
            // in logs because DB failures can include sensitive configuration.
            throw Reject(SocketStopReason.AuthorizationUnavailable);
        }
        finally
        {
            if (processEntered) ProcessAuthorization.Release();
            if (entered) _authorization.Release();
        }
        if (!active) throw Reject(SocketStopReason.SessionInactive);
        if (Volatile.Read(ref _stopped) != 0)
            throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
    }

    private bool TakeInboundPermit()
    {
        if (Stopwatch.GetElapsedTime(_windowStart) >= InboundWindow)
        {
            _windowStart = Stopwatch.GetTimestamp();
            _receivedFrames = 0;
        }
        if (_receivedFrames >= InboundPermitLimit) return false;
        _receivedFrames++;
        return true;
    }

    // Idle clients must also stop after revocation/expiry. Active traffic checks
    // the DB independently immediately before send and after receive.
    internal async Task MonitorAsync(CancellationToken ct)
    {
        try
        {
            while (State == WebSocketState.Open)
            {
                await Task.Delay(MonitorInterval, ct);
                if (State != WebSocketState.Open) return;
                await AuthorizeAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (WebSocketException) { } // AuthorizeAsync already aborted/logged.
    }

    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
        bool endOfMessage, CancellationToken ct)
    {
        await _writes.WaitAsync(ct);
        try
        {
            await AuthorizeAsync(ct);
            await _inner.SendAsync(buffer, messageType, endOfMessage, ct);
        }
        catch (ObjectDisposedException) { throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely); }
        finally { _writes.Release(); }
    }

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
    {
        WebSocketReceiveResult result;
        try { result = await _inner.ReceiveAsync(buffer, ct); }
        catch (ObjectDisposedException) { throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely); }
        // A close frame only tears down the socket. All other payloads must pass
        // session checks before the route sees/acts on their ACK or ping values.
        if (result.MessageType == WebSocketMessageType.Close) return result;
        if (!TakeInboundPermit()) throw Reject(SocketStopReason.FrameBudgetExceeded);
        await AuthorizeAsync(ct);
        return result;
    }

    public override async Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct)
    {
        await _writes.WaitAsync(ct);
        try { await _inner.CloseAsync(closeStatus, statusDescription, ct); }
        catch (ObjectDisposedException) { throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely); }
        finally { _writes.Release(); }
    }

    public override async Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct)
    {
        await _writes.WaitAsync(ct);
        try { await _inner.CloseOutputAsync(closeStatus, statusDescription, ct); }
        catch (ObjectDisposedException) { throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely); }
        finally { _writes.Release(); }
    }

    public override void Dispose()
    {
        Interlocked.Exchange(ref _stopped, 1);
        _inner.Dispose();
        // No wait handle is requested from the managed semaphores. A final room
        // broadcast may still hold a captured socket reference; don't dispose
        // its semaphores while a captured operation could be releasing them.
    }
}
