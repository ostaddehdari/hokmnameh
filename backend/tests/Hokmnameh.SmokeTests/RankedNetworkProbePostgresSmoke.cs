using System.Net.WebSockets;
using System.Net.Http.Json;
using System.Text.Json;
using Hokmnameh.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static class RankedNetworkProbePostgresSmoke
{
    private sealed class Authority:IRankedSubjectPolicyAuthority
    {
        public Task<RankedSubjectPolicy?> ResolveAsync(Guid actor,DateTimeOffset now,CancellationToken ct)=>
            Task.FromResult<RankedSubjectPolicy?>(new(new(actor,true,true,true,false,new RankedSkill(100,.1),RankedParticipation.None,true),
                new("fixture-probe-v1",TimeSpan.FromMinutes(1),2,1000,1000,.05),"fixture-probe"));
    }
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        using var time=new CancellationTokenSource(TimeSpan.FromSeconds(40));var ct=time.Token;
        const string root="/hokmnameh/api/v1/ranked/network/pilot",queue="/hokmnameh/api/v1/ranked/pilot";
        WebApplication Build(string env,bool flag,bool valid)
        {
            var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName=env});
            b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:Postgres"]=cs,["Hokm:Ranked:DevelopmentQueueEnabled"]="true",
                ["Hokm:Ranked:DevelopmentNetworkProbeEnabled"]=flag.ToString(),["Hokm:Ranked:DevelopmentProbeRegion"]="fixture-probe",
                ["Hokm:Ranked:DevelopmentProbePolicyVersion"]="fixture-probe-v1",["Hokm:Ranked:DevelopmentProbeSamples"]=valid?"4":"0",
                ["Hokm:Ranked:DevelopmentProbeTimeoutMs"]="300",["Hokm:Ranked:DevelopmentProbeSpacingMs"]="40"});
            b.Services.AddSingleton<AuthService>();b.Services.AddSingleton<IRankedSubjectPolicyAuthority>(new Authority());
            b.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("authenticated-command",l=>{l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
            var app=b.Build();app.UseRouting();app.UseWebSockets();app.UseRateLimiter();var api=app.MapGroup("/hokmnameh");
            api.MapDevelopmentRankedNetworkProbe(app);api.MapDevelopmentRankedQueue(app);return app;
        }
        foreach(var (env,flag,valid) in new[]{("Production",true,true),("Development",false,true),("Development",true,false)})
        {
            await using var disabled=Build(env,flag,valid);await disabled.StartAsync(ct);
            try{using var h=new HttpClient{BaseAddress=new Uri(disabled.Urls.Single())};using var r=await h.GetAsync(root+"/latest",ct);
                assert((int)r.StatusCode==404,"network probe route requires explicit bounded Development policy");}
            finally{await disabled.StopAsync(CancellationToken.None);}
        }
        await using var host=Build("Development",true,true);await host.StartAsync(ct);
        try
        {
            var auth=host.Services.GetRequiredService<AuthService>();
            var a=await auth.CreateGuestAsync(ct);var b=await auth.CreateGuestAsync(ct);
            var store=new PostgresRankedProbeStore(cs);
            using var http=new HttpClient{BaseAddress=new Uri(host.Urls.Single())};
            async Task<int> Join(GuestIdentity who)
            {
                using var req=new HttpRequestMessage(HttpMethod.Post,queue+"/solo");req.Headers.Authorization=new("Bearer",who.AccessToken);
                req.Content=JsonContent.Create(new{ticketId=Guid.NewGuid(),rttMs=0,jitterMs=0,lossRatio=0,region="fixture-probe"});
                using var res=await http.SendAsync(req,ct);return (int)res.StatusCode;
            }
            async Task Probe(GuestIdentity who,bool omitLast,bool tamper)
            {
                using var ws=new ClientWebSocket();ws.Options.SetRequestHeader("Authorization","Bearer "+who.AccessToken);
                var addr=new UriBuilder(host.Urls.Single()){Scheme="ws",Path=root,Query="rttMs=0&region=spoofed"}.Uri;
                await ws.ConnectAsync(addr,ct);var bytes=new byte[64];int n=0;
                try
                {
                    while(true)
                    {
                        var msg=await ws.ReceiveAsync(bytes.AsMemory(),ct);
                        if(msg.MessageType==WebSocketMessageType.Close){await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure,"",ct);break;}
                        assert(msg.MessageType==WebSocketMessageType.Binary&&msg.EndOfMessage&&msg.Count==16,"server generates fixed-length challenge");
                        n++;
                        if(tamper){bytes[0]^=1;await ws.SendAsync(bytes.AsMemory(0,16),WebSocketMessageType.Binary,true,ct);break;}
                        if(omitLast&&n==4)continue;
                        await ws.SendAsync(bytes.AsMemory(0,16),WebSocketMessageType.Binary,true,ct);
                    }
                }
                catch(WebSocketException) when(omitLast||tamper){}
                if(tamper)await Task.Delay(500,ct);
            }
            async Task<RankedStoredProbe> Eventually(GuestIdentity who,Guid? previous=null)
            {
                for(int i=0;i<80;i++)
                {
                    var row=await store.ReadLatestAsync(who.AccountId,"fixture-probe","fixture-probe-v1",ct);
                    if(row!=null&&row.ProbeId!=previous)return row;
                    await Task.Delay(50,ct);
                }
                throw new InvalidOperationException("expected probe receipt absent");
            }
            assert(await Join(a)==422&&await Join(b)==422,"caller measurement fields cannot bypass missing server proof");
            await Probe(b,false,true);
            assert(await store.ReadLatestAsync(b.AccountId,"fixture-probe","fixture-probe-v1",ct)==null,"unknown nonce creates no measurement");
            await Probe(a,true,false);var partial=await Eventually(a);
            assert(partial.Observation is {Sent:4,Received:3,LossRatio:.25}&&partial.Region=="fixture-probe",
                "actual omitted echo is measured as 25 percent loss; caller region ignored");
            assert(await Join(a)==422,"committed loss above trusted threshold rejects admission");
            await Task.Delay(200,ct);
            await Probe(a,false,false);var full=await Eventually(a,partial.ProbeId);
            assert(full.Observation is {Received:4,LossRatio:0,RttMs:>=0,JitterMs:>=0}&&
                full.Snapshot(a.AccountId)?.AccountId==a.AccountId,"actual loopback echo creates server-owned RTT and jitter");
            assert(await store.ReadLatestAsync(b.AccountId,"fixture-probe","fixture-probe-v1",ct)==null&&
                await store.ReadLatestAsync(a.AccountId,"other","fixture-probe-v1",ct)==null&&
                await store.ReadLatestAsync(a.AccountId,"fixture-probe","other")==null,"scope binds account, region and policy revision");
            using var own=new HttpRequestMessage(HttpMethod.Get,root+"/latest");own.Headers.Authorization=new("Bearer",a.AccessToken);
            using var ownRes=await http.SendAsync(own,ct);var json=await ownRes.Content.ReadAsStringAsync(ct);
            assert(ownRes.IsSuccessStatusCode&&ownRes.Headers.CacheControl?.NoStore==true&&json.Contains("fixture-probe"),"own measured state is readable, non-cacheable");
            assert(await Join(a)==200&&await Join(b)==422,"actual measurement authority joins only independently measured actor");
            Console.WriteLine("PASS: S07-W04-T04 actual loopback WebSocket server challenge, loss/jitter/RTT, durable scoped proof and admission");
        }
        finally{await host.StopAsync(CancellationToken.None);}
    }
}
