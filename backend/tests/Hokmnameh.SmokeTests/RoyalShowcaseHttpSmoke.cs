using System.Net.Http.Json;
using System.Text.Json;
using Hokmnameh.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

internal static class RoyalShowcaseHttpSmoke
{
    internal static async Task RunAsync(string cs,RoyalProfileShowcaseStore store,GuestIdentity owner,GuestIdentity viewer,
        Guid alias,long profileVersion,RoyalContentRevision[] selection,Action<bool,string> assert)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(35));var ct=timeout.Token;
        const string root="/hokmnameh/api/v1/royal/showcase";
        WebApplication Build(string env,bool enabled,bool authority)
        {
            var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName=env});
            builder.Logging.ClearProviders();builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:Postgres"]=cs,["Hokm:Royal:DevelopmentShowcaseEnabled"]=enabled.ToString()});
            builder.Services.AddSingleton<AuthService>();if(authority)builder.Services.AddSingleton(store);
            builder.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("authenticated-command",l=>
            {l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
            var app=builder.Build();app.UseRouting();app.UseRateLimiter();app.MapGroup("/hokmnameh").MapDevelopmentRoyalShowcase(app);return app;
        }
        foreach(var (env,enabled,authority) in new[]{("Development",false,true),("Development",true,false),("Production",true,true)})
        {
            await using var disabled=Build(env,enabled,authority);await disabled.StartAsync(ct);
            try
            {
                using var client=new HttpClient{BaseAddress=new Uri(disabled.Urls.Single())};
                using var res=await client.GetAsync(root+"/own",ct);
                assert((int)res.StatusCode==404,"showcase disabled without flag/authority or outside Development");
            }
            finally{await disabled.StopAsync(CancellationToken.None);}
        }
        await using var host=Build("Development",true,true);await host.StartAsync(ct);
        try
        {
            using var client=new HttpClient{BaseAddress=new Uri(host.Urls.Single())};
            async Task<(int Code,JsonElement? Json,bool NoStore)> Send(string path,HttpMethod method,GuestIdentity? actor,object? body=null)
            {
                using var req=new HttpRequestMessage(method,root+path);
                if(actor!=null)req.Headers.Authorization=new("Bearer",actor.AccessToken);
                if(body!=null)req.Content=JsonContent.Create(body);
                using var res=await client.SendAsync(req,ct);string content=await res.Content.ReadAsStringAsync(ct);
                JsonElement? data=null;
                if(res.IsSuccessStatusCode&&content.Length>0){using var parsed=JsonDocument.Parse(content);data=parsed.RootElement.Clone();}
                return ((int)res.StatusCode,data,res.Headers.CacheControl?.NoStore==true);
            }
            string publicPath="/"+alias.ToString("D");
            assert((await Send(publicPath,HttpMethod.Get,null)).Code==401&&
                (await Send(publicPath,HttpMethod.Get,viewer)).Code==404,
                "showcase bearer required and hidden default returns generic absence");
            var own=await Send("/own",HttpMethod.Get,owner);
            assert(own.Code==200&&own.NoStore&&own.Json!.Value.GetProperty("version").GetInt64()==3,"own hidden version only through bearer");
            var request=new{expectedVersion=3,expectedProfileVersion=profileVersion,selected=selection,accountId=viewer.AccountId};
            assert((await Send("/own",HttpMethod.Put,owner,request)).Code==200&&
                (await Send("/own",HttpMethod.Put,viewer,request)).Code==409,"owner-only selective opt-in; forged actor ignored");
            var en=await Send(publicPath+"?lang=en",HttpMethod.Get,viewer);
            var fa=await Send(publicPath+"?lang=fa",HttpMethod.Get,viewer);
            assert(en.Code==200&&en.NoStore&&fa.Code==200&&fa.NoStore&&
                en.Json!.Value.EnumerateObject().Select(x=>x.Name).OrderBy(x=>x,StringComparer.Ordinal).SequenceEqual(new[]{"artwork","publicProfileId"})&&
                en.Json.Value.GetProperty("artwork").EnumerateArray().Count()==3&&
                en.Json.Value.GetProperty("artwork").EnumerateArray().All(x=>x.GetProperty("classificationLabel").GetString()=="Fiction")&&
                fa.Json!.Value.GetProperty("artwork").EnumerateArray().All(x=>x.GetProperty("classificationLabel").GetString()=="افسانه‌ای")&&
                !en.Json.Value.GetRawText().Contains(owner.AccountId.ToString("D"),StringComparison.OrdinalIgnoreCase)&&
                (await Send("/"+owner.AccountId.ToString("D"),HttpMethod.Get,viewer)).Code==404,
                "no-store public alias projection only selected fictional artwork; private account ID denied");
            assert((await Send("/own",HttpMethod.Delete,owner)).Code==204&&
                (await Send(publicPath,HttpMethod.Get,viewer)).Code==404&&
                (await Send("/own",HttpMethod.Put,owner,request)).Code==409,
                "reason-free hide immediately invalidates alias projection and stale enable");
            Console.WriteLine("PASS: S09-W04 actual authenticated Development showcase HTTP, alias privacy, no-store, bilingual fiction labels, selection and hide");
        }
        finally{await host.StopAsync(CancellationToken.None);}
    }
}
