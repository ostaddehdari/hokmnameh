using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.RateLimiting;

namespace Hokmnameh.Api;

internal static class HokmOperationalTelemetry
{
    internal const string InstrumentationName = "Hokmnameh.Operations";

    internal static IApplicationBuilder UseHokmOperationalTelemetry(this IApplicationBuilder app) =>
        app.UseMiddleware<HokmOperationalTelemetryMiddleware>();
}

internal sealed class HokmOperationalTelemetryMiddleware
{
    private readonly RequestDelegate next;
    private readonly ILogger<HokmOperationalTelemetryMiddleware> logger;
    private const string CorrelationHeader = "X-Request-ID";
    private static readonly ActivitySource Traces = new(HokmOperationalTelemetry.InstrumentationName, "1.0.0");
    private static readonly Meter Metrics = new(HokmOperationalTelemetry.InstrumentationName, "1.0.0");

    private static readonly Counter<long> Requests = Metrics.CreateCounter<long>("hokmnameh.request.count", "{request}");
    private static readonly UpDownCounter<long> InFlight = Metrics.CreateUpDownCounter<long>("hokmnameh.request.in_flight", "{request}");
    private static readonly Histogram<double> Duration = Metrics.CreateHistogram<double>(
        "hokmnameh.http.request.duration", "s", advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = new double[] { 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10 }
        });
    private static readonly Histogram<double> SocketLifetime = Metrics.CreateHistogram<double>(
        "hokmnameh.websocket.request.lifetime", "s", advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = new double[] { 0.1, 0.5, 1, 5, 15, 30, 60, 120, 300, 900, 3600 }
        });
    private static readonly Counter<long> SuppressedLogs = Metrics.CreateCounter<long>("hokmnameh.operation.log.suppressed", "{event}");
    private static readonly FixedWindowRateLimiter FailureLogBudget = LogBudget(60);
    private static readonly FixedWindowRateLimiter LatencyLogBudget = LogBudget(30);

    private static readonly Action<ILogger, string, string, string, int, long, Exception?> LogFailed =
        LoggerMessage.Define<string, string, string, int, long>(LogLevel.Warning, new EventId(12031, "OperationalRequestFailed"),
            "Request {RequestId} failed in {Operation} using {Method} with status {Status} after {DurationMs} ms");

    private static readonly Action<ILogger, string, string, string, int, long, Exception?> LogSlow =
        LoggerMessage.Define<string, string, string, int, long>(LogLevel.Information, new EventId(12032, "OperationalRequestSlow"),
            "Request {RequestId} slow in {Operation} using {Method} with status {Status} after {DurationMs} ms");

    public HokmOperationalTelemetryMiddleware(RequestDelegate next, ILogger<HokmOperationalTelemetryMiddleware> logger)
    {
        this.next = next;
        this.logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        using var span = StartDetachedSpan();
        var requestId = span?.TraceId.ToHexString() ?? ActivityTraceId.CreateRandom().ToHexString();
        context.TraceIdentifier = requestId;
        context.Response.OnStarting(static state =>
        {
            var (response, correlation) = ((HttpResponse, string))state;
            response.Headers[CorrelationHeader] = correlation;
            return Task.CompletedTask;
        }, (context.Response, requestId));

        var started = Stopwatch.GetTimestamp();
        var escaped = false;
        InFlight.Add(1);
        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            escaped = true;
            throw;
        }
        finally
        {
            InFlight.Add(-1);
            Observe(context, span, requestId, Stopwatch.GetElapsedTime(started), escaped);
        }
    }

    private void Observe(HttpContext context, Activity? span, string requestId, TimeSpan elapsed, bool escaped)
    {
        var operation = Operation(context.GetEndpoint());
        var method = Method(context.Request.Method);
        var status = escaped ? 500 : context.Response.StatusCode;
        var result = Result(status, escaped, context.RequestAborted.IsCancellationRequested);
        TagList tags = new()
        {
            { "hokm.operation", operation },
            { "http.request.method", method },
            { "hokm.outcome", result }
        };
        Requests.Add(1, tags);
        if (operation == "room.socket") SocketLifetime.Record(elapsed.TotalSeconds, tags);
        else Duration.Record(elapsed.TotalSeconds, tags);

        span?.SetTag("hokm.operation", operation);
        span?.SetTag("http.request.method", method);
        span?.SetTag("hokm.outcome", result);
        if (status is >= 100 and <= 599 && result != "cancelled")
            span?.SetTag("http.response.status_code", status);
        if (result == "server_error") span?.SetStatus(ActivityStatusCode.Error);

        long durationMs = (long)elapsed.TotalMilliseconds;
        if (result == "server_error")
        {
            if (CanLog(FailureLogBudget, "failure"))
                LogFailed(logger, requestId, operation, method, status, durationMs, null);
        }
        else if (operation != "room.socket" && result != "cancelled" && durationMs >= 1000)
        {
            if (CanLog(LatencyLogBudget, "slow"))
                LogSlow(logger, requestId, operation, method, status, durationMs, null);
        }
    }

    private static Activity? StartDetachedSpan()
    {
        // Do not inherit an externally supplied trace ID, baggage or user tags.
        // This collector listens to the explicitly allowlisted source, not the
        // ambient ASP.NET HTTP span. Leave that host span's scope unchanged.
        var current = Activity.Current;
        try
        {
            Activity.Current = null;
            return Traces.StartActivity("hokm.request", ActivityKind.Server);
        }
        finally { Activity.Current = current; }
    }

    private static string Operation(Endpoint? endpoint)
    {
        // Only compiled route templates can enter this classifier. Never emit
        // either the route text itself or a concrete URL, parameter, or query.
        var route = (endpoint as RouteEndpoint)?.RoutePattern.RawText?.TrimStart('/');
        if (route is null) return "unmatched";
        if (route.StartsWith("hokmnameh/health/", StringComparison.Ordinal)) return "health";
        if (route.StartsWith("hokmnameh/ws/rooms/", StringComparison.Ordinal)) return "room.socket";
        if (route.StartsWith("hokmnameh/api/v1/identity", StringComparison.Ordinal)) return "identity";
        if (route.EndsWith("/decision-report", StringComparison.Ordinal)) return "coach";
        if (route.EndsWith("/sponsor-skins", StringComparison.Ordinal)) return "cosmetics";
        if (route.StartsWith("hokmnameh/api/v2/rooms", StringComparison.Ordinal)) return "room.command";
        if (route.StartsWith("hokmnameh/api/v1/rooms", StringComparison.Ordinal)) return "room.legacy";
        if (route.StartsWith("hokmnameh/api/v1/profile", StringComparison.Ordinal) ||
            route.StartsWith("hokmnameh/api/v1/academy", StringComparison.Ordinal) ||
            route.StartsWith("hokmnameh/api/v1/behavior", StringComparison.Ordinal)) return "profile";
        if (route.StartsWith("hokmnameh/api/v1/sponsored-tournaments", StringComparison.Ordinal)) return "tournament";
        if (route.StartsWith("hokmnameh/api/v1/operator/", StringComparison.Ordinal) ||
            route.StartsWith("hokmnameh/modirhokm", StringComparison.Ordinal) ||
            route.StartsWith("hokmnameh/sponsorship-ops", StringComparison.Ordinal)) return "operator";
        if (route.StartsWith("hokmnameh/swagger", StringComparison.Ordinal)) return "documentation";
        return "other";
    }

    private static string Method(string method) => method switch
    {
        "GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS" => method,
        _ => "_OTHER"
    };

    private static string Result(int status, bool escaped, bool cancelled) =>
        escaped ? "server_error" : cancelled ? "cancelled" : status switch
        {
            101 or >= 200 and < 300 => "success",
            >= 300 and < 400 => "redirect",
            429 => "rate_limited",
            >= 400 and < 500 => "client_error",
            >= 500 and < 600 => "server_error",
            _ => "other"
        };

    private static FixedWindowRateLimiter LogBudget(int limit) => new(new FixedWindowRateLimiterOptions
    {
        PermitLimit = limit, Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0, AutoReplenishment = false
    });

    private static bool CanLog(FixedWindowRateLimiter budget, string kind)
    {
        budget.TryReplenish();
        using var lease = budget.AttemptAcquire();
        if (lease.IsAcquired) return true;
        SuppressedLogs.Add(1, new KeyValuePair<string, object?>("hokm.log.kind", kind));
        return false;
    }
}
