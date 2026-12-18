using System.Collections.Concurrent;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;

// Independent trusted subject/policy resolver, never accepts measurement
// values from the client. No provider is installed in the default host.
internal sealed record RankedSubjectPolicy(RankedAdmissionSubject Subject,RankedNetworkPolicy Network,string Region);
internal interface IRankedSubjectPolicyAuthority
{
    Task<RankedSubjectPolicy?> ResolveAsync(Guid authenticatedAccount,DateTimeOffset utcNow,CancellationToken ct);
}

internal sealed class RankedMeasuredAdmissionAuthority(IRankedSubjectPolicyAuthority subjects,PostgresRankedProbeStore probes,
    RankedProbeSettings settings):IRankedQueuePilotAuthority
{
    public async Task<RankedQueuePilotAdmission?> ResolveAsync(Guid account,DateTimeOffset now,CancellationToken ct)
    {
        var proof=await subjects.ResolveAsync(account,now,ct);
        if(proof==null||proof.Subject.AccountId!=account||proof.Region!=settings.Region||proof.Network.Version!=settings.PolicyVersion)return null;
        var recent=await probes.ReadLatestAsync(account,settings.Region,settings.PolicyVersion,ct);
        if(recent?.Snapshot(account) is not { } measurement)return null;
        // Durable queue admission checks the policy against this latest proof. A caller
        // cannot choose a previous, more favorable observation or policy.
        return new(proof.Subject,measurement,proof.Network,proof.Region);
    }
}
internal static class RankedNetworkProbeEndpoints
{
    private static RankedProbeSettings? Settings(WebApplication app)
    {
        if(!app.Environment.IsDevelopment()||!app.Configuration.GetValue<bool>("Hokm:Ranked:DevelopmentNetworkProbeEnabled"))return null;
        var s=new RankedProbeSettings(app.Configuration["Hokm:Ranked:DevelopmentProbeRegion"]??"",
            app.Configuration["Hokm:Ranked:DevelopmentProbePolicyVersion"]??"",
            app.Configuration.GetValue<int>("Hokm:Ranked:DevelopmentProbeSamples"),
            app.Configuration.GetValue<int>("Hokm:Ranked:DevelopmentProbeTimeoutMs"),
            app.Configuration.GetValue<int>("Hokm:Ranked:DevelopmentProbeSpacingMs"));
        return s.Valid?s:null;
    }
    private static PostgresRankedProbeStore? Store(WebApplication app)=>
        app.Configuration.GetConnectionString("Postgres") is {Length:>0} cs?
            new(new NpgsqlConnectionStringBuilder(cs){Timeout=4,CommandTimeout=5,MaxPoolSize=8,ApplicationName="hokm-ranked-probe-development"}.ConnectionString):null;
    internal static IRankedQueuePilotAuthority? CreateAdmissionAuthority(WebApplication app)=>
        Settings(app) is { } settings&&Store(app) is { } store&&app.Services.GetService<IRankedSubjectPolicyAuthority>() is { } subjects?
            new RankedMeasuredAdmissionAuthority(subjects,store,settings):null;
    internal static bool MapDevelopmentRankedNetworkProbe(this RouteGroupBuilder api,WebApplication app)
    {
        if(Settings(app) is not { } settings||Store(app) is not { } store)return false;
        var active=new ConcurrentDictionary<Guid,byte>();var capacity=new SemaphoreSlim(32,32);
        var route=api.MapGroup("/api/v1/ranked/network/pilot").RequireRateLimiting("authenticated-command");
        route.MapGet("/latest",async (HttpContext ctx,AuthService auth,CancellationToken ct)=>
        {
            ctx.Response.Headers.CacheControl="private, no-store";
            try
            {
                var actor=await auth.ValidateAsync(ctx.Request,ct);
                if(actor==null)return Results.Unauthorized();
                var receipt=await store.ReadLatestAsync(actor.AccountId,settings.Region,settings.PolicyVersion,ct);
                return receipt==null?Results.NotFound():Results.Ok(receipt);
            }
            catch(NpgsqlException){return Results.StatusCode(503);}
        });
        route.MapGet("",async (HttpContext ctx,AuthService auth,CancellationToken ct)=>
        {
            ctx.Response.Headers.CacheControl="private, no-store";
            if(!ctx.WebSockets.IsWebSocketRequest){ctx.Response.StatusCode=400;return;}
            Identity? actor;
            try{actor=await auth.ValidateAsync(ctx.Request,ct);}
            catch(NpgsqlException){ctx.Response.StatusCode=503;return;}
            if(actor==null){ctx.Response.StatusCode=401;return;}
            if(!capacity.Wait(0)){ctx.Response.StatusCode=429;return;}
            if(!active.TryAdd(actor.AccountId,0)){capacity.Release();ctx.Response.StatusCode=429;return;}
            try
            {
                using var socket=await ctx.WebSockets.AcceptWebSocketAsync();
                // Independent bounded server clock. A partial probe may close
                // its socket when the final receive deadline cancels; only
                // a server-computed receipt is persisted, never a client report.
                using var budget=new CancellationTokenSource(TimeSpan.FromMilliseconds(settings.Count*settings.SpacingMs+settings.TimeoutMs+3000));
                RankedProbeObservation? observation;
                try{observation=await RankedWebSocketProbe.MeasureAsync(socket,settings,budget.Token);}
                catch(OperationCanceledException){return;}
                if(observation==null)return;
                var at=DateTimeOffset.UtcNow;at=new(at.Ticks-at.Ticks%10,TimeSpan.Zero);
                using var write=new CancellationTokenSource(TimeSpan.FromSeconds(6));
                try
                {
                    await store.RecordAsync(actor.AccountId,new(Guid.NewGuid(),settings.Region,settings.PolicyVersion,at,observation),write.Token);
                }catch(NpgsqlException){return;}catch(OperationCanceledException){return;}
                if(socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var close=new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    try{await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure,"probe complete",close.Token);}
                    catch(WebSocketException){}catch(OperationCanceledException){}
                }
            }
            finally{active.TryRemove(actor.AccountId,out _);capacity.Release();}
        });
        return true;
    }
}
