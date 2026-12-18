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

internal static class RoyalPlayerHttpSmoke
{
    private sealed class Authority:IRoyalOperationsAuthority
    {
        internal bool? Held=null;
        public Task<bool> IsAdminAsync(Guid actor,CancellationToken ct)=>Task.FromResult(false);
        public bool? ReadReviewHold(NpgsqlConnection c,NpgsqlTransaction tx,RoyalRewardKey key)=>Held;
    }
    internal static async Task RunAsync(string cs,string ownerToken,string otherToken,Guid owner,Guid corrected,Guid awarded,
        RoyalContentRevision key,Action<bool,string> assert)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));var ct=deadline.Token;
        var authority=new Authority();
        WebApplication Build(string env,bool trusted)
        {
            var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName=env});
            b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:Postgres"]=cs,["Hokm:Royal:DevelopmentFocusEnabled"]="true",
                ["Hokm:Royal:DevelopmentClaimEnabled"]="true"});
            b.Services.AddSingleton<AuthService>();if(trusted)b.Services.AddSingleton<IRoyalOperationsAuthority>(authority);
            b.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("authenticated-command",l=>{l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
            var app=b.Build();app.UseRouting();app.UseRateLimiter();app.MapGroup("/hokmnameh").MapDevelopmentRoyalPlayer(app);return app;
        }
        const string root="/hokmnameh/api/v1/royal/player";
        async Task<(int Code,string? Status)> Send(HttpClient http,HttpMethod method,string path,string? token,object? payload=null)
        {
            using var req=new HttpRequestMessage(method,root+path);
            if(token!=null)req.Headers.Authorization=new("Bearer",token);
            if(payload!=null)req.Content=JsonContent.Create(payload);
            using var response=await http.SendAsync(req,ct);
            var code=(int)response.StatusCode;
            if(code is 200 or 401 or 409 or 422)
                assert(response.Headers.CacheControl is {Private:true,NoStore:true},"Royal player receipt no-store");
            if(code is 200 or 409 or 422)
            {
                using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                return(code,json.RootElement.GetProperty("status").GetString());
            }
            return(code,null);
        }
        var request=Guid.NewGuid();object Claim()=>new{collectionId=key.Id,revision=key.Revision,requestId=request,accountId=owner};
        foreach(var (env,trusted) in new[]{("Production",true),("Development",false),("Development",true)})
        {
            await using var app=Build(env,trusted);await app.StartAsync(ct);
            try
            {
                using var http=new HttpClient{BaseAddress=new Uri(app.Urls.Single()),Timeout=TimeSpan.FromSeconds(6)};
                if(env=="Production"||!trusted)
                {
                    assert((await Send(http,HttpMethod.Post,"/claim",ownerToken,Claim())).Code==404,
                        "Royal claim unavailable outside Development or without authority");
                    continue;
                }
                assert((await Send(http,HttpMethod.Get,"/result/"+awarded,null)).Code==401&&
                    (await Send(http,HttpMethod.Get,"/result/"+awarded,otherToken)).Code==404&&
                    (await Send(http,HttpMethod.Get,"/result/"+corrected,ownerToken))==(200,"Compensated")&&
                    (await Send(http,HttpMethod.Get,"/result/"+awarded,ownerToken))==(200,"Awarded"),
                    "Royal result exact own committed award or compensation, no peer");
                assert((await Send(http,HttpMethod.Post,"/claim",ownerToken,Claim()))==(422,"Unavailable"),
                    "Royal claim unknown review holds");
                authority.Held=false;
                assert((await Send(http,HttpMethod.Post,"/claim",otherToken,Claim()))==(422,"Unavailable"),
                    "Royal claim spoof ignores body account; no peer entitlement");
                var first=await Send(http,HttpMethod.Post,"/claim",ownerToken,Claim());
                var replay=await Send(http,HttpMethod.Post,"/claim",ownerToken,Claim());
                assert(first==(200,"Pending")&&replay==first,"Royal claim explicit authenticated idempotent Pending");
                var entry=new PostgresRoyalRegistry(cs).Read(key)!;
                var ledger=new RoyalRewardLedger(cs,authority.ReadReviewHold);
                var pending=ledger.ReadPending(200).Single(x=>x.Key==new RoyalRewardKey(owner,key.Id,key.Revision));
                assert(ledger.Deliver(pending,entry.Definition,entry.Reward)==RoyalReconciliationStatus.Settled&&
                    (await Send(http,HttpMethod.Post,"/claim",ownerToken,Claim()))==(200,"Claimed"),
                    "Royal claim status only after durable settlement, exact replay");
            }
            finally{await app.StopAsync();}
        }
        Console.WriteLine("PASS: Royal actual HTTP own result and gated explicit claim, correction, review hold and idempotent settlement");
    }
}
