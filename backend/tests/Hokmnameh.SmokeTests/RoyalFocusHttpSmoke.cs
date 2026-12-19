using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Hokmnameh.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static class RoyalFocusHttpSmoke
{
    internal static async Task RunAsync(string database,RoyalContentRevision one,RoyalContentRevision two,Action<bool,string> assert)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));var ct=deadline.Token;
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Development"});
        builder.Logging.ClearProviders();builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
            ["ConnectionStrings:Postgres"]=database,["Hokm:Royal:DevelopmentFocusEnabled"]="true"
        });
        builder.Services.AddSingleton<AuthService>();
        builder.Services.AddRateLimiter(options=>options.AddFixedWindowLimiter("authenticated-command",o=>
            {o.PermitLimit=100;o.Window=TimeSpan.FromMinutes(1);o.QueueLimit=0;}));
        await using var app=builder.Build();
        app.UseRouting();app.UseRateLimiter();app.MapGroup("/hokmnameh").MapDevelopmentRoyalFocus(app);
        await app.StartAsync(ct);
        try
        {
            var auth=app.Services.GetRequiredService<AuthService>();
            var user=await auth.CreateGuestAsync(ct);var outsider=await auth.CreateGuestAsync(ct);
            string second=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            await using(var db=new NpgsqlConnection(database))
            {
                await db.OpenAsync(ct);
                await using var q=new NpgsqlCommand("""
                    INSERT INTO auth_sessions(account_id,token_hash,expires_at,device_id)
                    VALUES(@account,@hash,now()+interval '1 hour',@device)
                    """,db);
                q.Parameters.AddWithValue("account",user.AccountId);q.Parameters.AddWithValue("hash",SHA256.HashData(Encoding.UTF8.GetBytes(second)));
                q.Parameters.AddWithValue("device",Guid.NewGuid());await q.ExecuteNonQueryAsync(ct);
            }
            using var http=new HttpClient{BaseAddress=new Uri(app.Urls.Single()),Timeout=TimeSpan.FromSeconds(6)};
            async Task<(int code,JsonElement? body)> Send(string? bearer,HttpMethod method,object? value=null)
            {
                using var req=new HttpRequestMessage(method,"/hokmnameh/api/v1/royal/focus");
                if(bearer!=null)req.Headers.Authorization=new("Bearer",bearer);
                if(value!=null)req.Content=JsonContent.Create(value);
                using var response=await http.SendAsync(req,ct);
                var text=await response.Content.ReadAsStringAsync(ct);
                int code=(int)response.StatusCode;
                if(code is 200 or 409 or 422)
                {
                    assert(response.Headers.CacheControl is {Private:true,NoStore:true},"Royal own Focus private no-store");
                    using var json=JsonDocument.Parse(text);return(code,json.RootElement.Clone());
                }
                return(code,null);
            }
            object Input(RoyalContentRevision k,long v)=>new{collectionId=k.Id,revision=k.Revision,expectedVersion=v};
            assert((await Send(null,HttpMethod.Get)).code==401,"Royal Focus requires bearer");
            var empty=await Send(user.AccessToken,HttpMethod.Get);
            assert(empty.code==200&&empty.body!.Value.GetProperty("version").GetInt64()==0&&
                empty.body.Value.GetProperty("focus").ValueKind==JsonValueKind.Null,"Royal Focus starts unset");
            var concurrent=await Task.WhenAll(Send(user.AccessToken,HttpMethod.Put,Input(one,0)),Send(second,HttpMethod.Put,Input(two,0)));
            assert(concurrent.Count(x=>x.code==200)==1&&concurrent.Count(x=>x.code==409)==1,"two distinct sessions PUT expected version: one accepted and one HTTP 409");
            var accepted=concurrent.Single(x=>x.code==200).body!.Value;
            var stale=concurrent.Single(x=>x.code==409).body!.Value;
            assert(stale.GetProperty("status").GetString()=="stale_version"&&stale.GetProperty("version").GetInt64()==1&&
                stale.GetProperty("focus").GetRawText()==accepted.GetProperty("focus").GetRawText(),"409 returns current Focus sync snapshot");
            var fresh=await Send(second,HttpMethod.Get);
            assert(fresh.body!.Value.GetProperty("focus").GetRawText()==accepted.GetProperty("focus").GetRawText(),"both sessions see same committed Focus");
            var other=await Send(outsider.AccessToken,HttpMethod.Get);
            assert(other.body!.Value.GetProperty("version").GetInt64()==0,"other bearer cannot read user's Focus");
            var spoof=await Send(outsider.AccessToken,HttpMethod.Put,new{collectionId=one.Id,revision=one.Revision,expectedVersion=0,accountId=user.AccountId});
            assert(spoof.code==200&&(await Send(user.AccessToken,HttpMethod.Get)).body!.Value.GetProperty("focus").GetRawText()==accepted.GetProperty("focus").GetRawText(),
                "body account claim ignored; only authenticated account mutation");
            assert((await Send(user.AccessToken,HttpMethod.Put,new{collectionId=one.Id,revision=one.Revision})).code==400,"expected version required");
            await using(var db=new NpgsqlConnection(database))
            {
                await db.OpenAsync(ct);
                await using var q=new NpgsqlCommand("UPDATE auth_sessions SET revoked_at=now() WHERE token_hash=@h",db);
                q.Parameters.AddWithValue("h",SHA256.HashData(Encoding.UTF8.GetBytes(second)));await q.ExecuteNonQueryAsync(ct);
            }
            assert((await Send(second,HttpMethod.Get)).code==401,"revoked Focus session cannot read or mutate");
            Console.WriteLine("PASS: S08-W04-T03 Royal Focus actual HTTP compare-and-swap 409 and safe sync for two synthetic sessions");
        }
        finally{await app.StopAsync();}
    }
}
