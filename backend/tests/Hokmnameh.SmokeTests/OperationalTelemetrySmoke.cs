using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Hokmnameh.Api;

internal static class OperationalTelemetrySmoke
{
    internal static async Task RunAsync(Action<bool,string> assert)
    {
        const string marker="synthetic-private-marker";
        var metrics=new ConcurrentQueue<(string Name,double Value,KeyValuePair<string,object?>[] Tags)>();
        var spans=new ConcurrentQueue<(string Id,KeyValuePair<string,object?>[] Tags)>();
        using var meter=new MeterListener();
        meter.InstrumentPublished=(i,l)=>{if(i.Meter.Name==HokmOperationalTelemetry.InstrumentationName)l.EnableMeasurementEvents(i);};
        meter.SetMeasurementEventCallback<long>((i,v,t,_)=>metrics.Enqueue((i.Name,v,t.ToArray())));
        meter.SetMeasurementEventCallback<double>((i,v,t,_)=>metrics.Enqueue((i.Name,v,t.ToArray())));
        meter.Start();
        using var activity=new ActivityListener
        {
            ShouldListenTo=source=>source.Name==HokmOperationalTelemetry.InstrumentationName,
            Sample=(ref ActivityCreationOptions<ActivityContext> _)=>ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped=span=>spans.Enqueue((span.TraceId.ToHexString(),span.TagObjects.ToArray()))
        };
        ActivitySource.AddActivityListener(activity);
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Development"});
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();using var capture=new Capture();builder.Logging.AddProvider(capture);
        await using var app=builder.Build();
        app.UseRouting();app.UseHokmOperationalTelemetry();
        app.MapGet("/hokmnameh/api/v2/rooms/{room}",()=>Results.Ok());
        app.MapGet("/hokmnameh/api/v1/operator/{item}",()=>Results.StatusCode(403));
        app.MapGet("/hokmnameh/api/v1/identity/{item}",()=>Results.StatusCode(429));
        app.MapGet("/hokmnameh/api/v1/profile/{item}",()=>Results.StatusCode(500));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await app.StartAsync(timeout.Token);
        try
        {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client=new HttpClient{BaseAddress=new Uri(address),Timeout=TimeSpan.FromSeconds(5)};
            var ids=new List<string>();
            foreach(var (path,status) in new[]{("api/v2/rooms",200),("api/v1/operator",403),("api/v1/identity",429),("api/v1/profile",500)})
            {
                using var req=new HttpRequestMessage(HttpMethod.Get,"/hokmnameh/"+path+"/"+marker+"?private="+marker);
                req.Headers.Add("X-Request-ID",marker);
                using var response=await client.SendAsync(req,timeout.Token);
                assert((int)response.StatusCode==status&&response.Headers.TryGetValues("X-Request-ID",out _),"actual loopback request status and server correlation response");
                var id=response.Headers.GetValues("X-Request-ID").Single();
                assert(id.Length==32&&id.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f')&&id!=marker,"opaque server-only request ID");
                ids.Add(id);
            }
            for(int i=0;i<20&&spans.Count<4;i++)await Task.Delay(10,timeout.Token);
            assert(ids.Distinct().Count()==4&&spans.Count==4&&spans.Select(x=>x.Id).ToHashSet().SetEquals(ids),"detached traces match distinct response IDs");
            var counts=metrics.Where(x=>x.Name=="hokmnameh.request.count").ToArray();
            string Outcome(KeyValuePair<string,object?>[] tags)=>tags.Single(x=>x.Key=="hokm.outcome").Value!.ToString()!;
            assert(counts.Length==4&&counts.All(x=>x.Tags.Length==3&&x.Value==1)&&
                counts.Select(x=>Outcome(x.Tags)).ToHashSet().SetEquals(new[]{"success","client_error","rate_limited","server_error"}),
                "bounded classified counter dimensions");
            assert(metrics.Where(x=>x.Name=="hokmnameh.request.in_flight").Sum(x=>x.Value)==0&&
                metrics.Count(x=>x.Name=="hokmnameh.http.request.duration")==4,"balanced in-flight and HTTP histogram");
            assert(metrics.All(x=>x.Tags.All(t=>!t.Key.Contains(marker)&&!(t.Value?.ToString()?.Contains(marker)??false)))&&
                spans.All(x=>x.Tags.All(t=>!t.Key.Contains(marker)&&!(t.Value?.ToString()?.Contains(marker)??false)))&&
                capture.Events.Any(x=>x.Contains("server_error")==false&&x.Contains("failed in profile"))&&
                capture.Events.All(x=>!x.Contains(marker)),"private route, query and caller header absent from allowlisted metrics, spans and own structured log");
            Console.WriteLine("PASS: operational telemetry loopback correlation, bounded dimensions, trace and log privacy");
        }
        finally{await app.StopAsync(CancellationToken.None);}
    }
    private sealed class Capture:ILoggerProvider
    {
        internal ConcurrentQueue<string> Events {get;}=new();
        public ILogger CreateLogger(string categoryName)=>new Sink(categoryName,Events);
        public void Dispose(){}
    }
    private sealed class Sink(string category,ConcurrentQueue<string> events):ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState:notnull=>null;
        public bool IsEnabled(LogLevel logLevel)=>category.Contains("HokmOperationalTelemetryMiddleware",StringComparison.Ordinal);
        public void Log<TState>(LogLevel level,EventId id,TState state,Exception? error,Func<TState,Exception?,string> format)
        {if(IsEnabled(level))events.Enqueue(format(state,error));}
    }
}
