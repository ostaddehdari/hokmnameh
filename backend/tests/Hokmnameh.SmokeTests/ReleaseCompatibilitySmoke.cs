using Hokmnameh.Api;
using Hokmnameh.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;

internal static class ReleaseCompatibilitySmoke
{
    internal static async Task RunAsync(Action<bool,string> assert)
    {
        foreach(bool guarded in new[]{false,true})
        {
            var builder=WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["Hokm:ReleaseCompatibility:RequireDeclaredProtocol"]=guarded.ToString(),
                ["Hokm:ReleaseCompatibility:DrainNewRooms"]=guarded.ToString(),
                ["Hokm:ReleaseCompatibility:AcceptedProtocols:0"]="1",
                ["Hokm:ReleaseCompatibility:AcceptedProtocols:1"]="2"
            });
            await using var app=builder.Build();
            app.UseRouting();
            app.UseHokmReleaseCompatibility();
            app.MapPost("/hokmnameh/api/v1/rooms",()=>Results.Ok());
            app.MapPost("/hokmnameh/api/v2/rooms",()=>Results.Ok());
            app.MapGet("/hokmnameh/api/v2/rooms/{id}",()=>Results.Ok());
            app.MapGet("/hokmnameh/ws/rooms/{id}",()=>Results.Ok());
            app.MapGet("/hokmnameh/health",()=>Results.Ok());
            await app.StartAsync();
            try
            {
                using var http=new HttpClient { BaseAddress=new Uri(app.Urls.Single()),Timeout=TimeSpan.FromSeconds(5) };
                async Task<int> Check(string path,bool post=false,string? protocol=null,string? rules=null)
                {
                    using var req=new HttpRequestMessage(post?HttpMethod.Post:HttpMethod.Get,path);
                    if(protocol!=null)req.Headers.TryAddWithoutValidation("X-Hokm-Client-Protocol",protocol);
                    if(rules!=null) req.Headers.TryAddWithoutValidation("X-Hokm-Ruleset",rules);
                    using var response=await http.SendAsync(req);
                    return (int)response.StatusCode;
                }
                assert(await Check("/hokmnameh/health")==200,"compatibility leaves unrelated health route unchanged");
                foreach(var route in new[]{"/hokmnameh/api/v1/rooms","/hokmnameh/api/v2/rooms"})
                    assert(await Check(route,true,"1",ClassicRules.ImmutableId)==(guarded?503:200),"drain blocks only new Classic rooms");
                foreach(var route in new[]{"/hokmnameh/api/v2/rooms/fixture","/hokmnameh/ws/rooms/fixture"})
                {
                    assert(await Check(route)==(guarded?426:200),"declared protocol default off and guarded missing denied");
                    assert(await Check(route,false,"1",ClassicRules.ImmutableId)==200 && await Check(route,false,"2",ClassicRules.ImmutableId)==200,"old and new accepted protocols can reconnect while drained");
                    assert(await Check(route,false,"3",ClassicRules.ImmutableId)==(guarded?426:200),"unsupported protocol denied only when enabled");
                    assert(await Check(route,false,"1","hokm-arena-v1")== (guarded?426:200),"different ruleset denied only when enabled");
                }
            }
            finally {await app.StopAsync();}
        }
        Console.WriteLine("PASS: loopback Classic compatibility and drain default-off, mixed-version reconnection and incorrect ruleset");
    }
}
