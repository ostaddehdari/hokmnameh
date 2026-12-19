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

// Only synthetic accounts and disposable PostgreSQL; no SMS, public server,
// purchases, prize publication, or production operator credentials.
internal static class OperatorFunnelHttpSmoke
{
    private static void Guard(string database)
    {
        var cfg=new NpgsqlConnectionStringBuilder(database);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("127.0.0.1" or "localhost"))
            throw new InvalidOperationException("HTTP acceptance requires isolated CI database");
    }
    private static WebApplicationBuilder Builder(string environment,Dictionary<string,string?> settings)
    {
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName=environment});
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddSingleton<AuthService>();
        builder.Services.AddRateLimiter(options=>
        {
            options.AddFixedWindowLimiter("authenticated-command",o=>{o.PermitLimit=100;o.Window=TimeSpan.FromMinutes(1);o.QueueLimit=0;});
            options.AddFixedWindowLimiter("admin-write",o=>{o.PermitLimit=100;o.Window=TimeSpan.FromMinutes(1);o.QueueLimit=0;});
        });
        return builder;
    }
    private static HttpClient Client(WebApplication app)=>new(){BaseAddress=new Uri(app.Urls.Single()),Timeout=TimeSpan.FromSeconds(6)};
    private static async Task<(int Code,string Body,bool NoStore)> Send(HttpClient client,string path,HttpMethod method,
        string? bearer,CancellationToken ct,object? body=null)
    {
        using var req=new HttpRequestMessage(method,path);
        if(bearer!=null)req.Headers.Authorization=new("Bearer",bearer);
        if(body!=null)req.Content=JsonContent.Create(body);
        using var response=await client.SendAsync(req,ct);
        return ((int)response.StatusCode,await response.Content.ReadAsStringAsync(ct),response.Headers.CacheControl?.NoStore==true);
    }
    internal static async Task SponsorAsync(string database,Guid op,Guid reviewer,Guid attestor,Guid player,Action<bool,string> assert)
    {
        Guard(database);
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(30));var ct=limit.Token;
        var settings=new Dictionary<string,string?>{["ConnectionStrings:Postgres"]=database,
            ["Hokm:SponsoredTournaments:Enabled"]="true",["Hokm:SponsoredTournaments:OperatorAccounts:0"]=op.ToString("D"),
            ["Hokm:SponsoredTournaments:ReviewerAccounts:0"]=reviewer.ToString("D"),
            ["Hokm:SponsoredTournaments:AttestorAccounts:0"]=attestor.ToString("D")};
        var builder=Builder("Development",settings);
        var disabledBuilder=Builder("Development",new Dictionary<string,string?>{["ConnectionStrings:Postgres"]=database,["Hokm:SponsoredTournaments:Enabled"]="false"});
        await using(var disabled=disabledBuilder.Build())
            assert(!disabled.MapGroup("/hokmnameh").MapSponsoredTournaments(disabled.Configuration),"sponsor operator routes remain off without explicit enablement");
        await using var app=builder.Build();
        app.UseRouting();app.UseRateLimiter();var api=app.MapGroup("/hokmnameh");
        assert(api.MapSponsoredTournaments(app.Configuration),"disjoint synthetic sponsor roles permit isolated route registration");
        api.MapSponsorshipOperatorPage();
        await using var db=new NpgsqlConnection(database);await db.OpenAsync(ct);
        async Task<string> Session(Guid account)
        {
            string bearer=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            using var q=new NpgsqlCommand("INSERT INTO auth_sessions(account_id,token_hash,expires_at) VALUES(@a,@hash,now()+interval '1 hour')",db);
            q.Parameters.AddWithValue("a",account);q.Parameters.AddWithValue("hash",SHA256.HashData(Encoding.UTF8.GetBytes(bearer)));
            await q.ExecuteNonQueryAsync(ct);return bearer;
        }
        var operatorToken=await Session(op);var reviewerToken=await Session(reviewer);
        var attestorToken=await Session(attestor);var playerToken=await Session(player);
        await app.StartAsync(ct);
        try
        {
            using var client=Client(app);
            const string root="/hokmnameh/api/v1/operator/sponsorship";
            using(var html=await client.GetAsync("/hokmnameh/sponsorship-ops",ct))
            {
                var body=await html.Content.ReadAsStringAsync(ct);
                assert((int)html.StatusCode==200&&html.Headers.CacheControl?.NoStore==true&&
                    html.Headers.TryGetValues("Content-Security-Policy",out var csp)&&csp.Single().Contains("frame-ancestors 'none'",StringComparison.Ordinal)&&
                    body.Contains("id=\"campaigns\"",StringComparison.Ordinal)&&body.Contains("id=\"tournaments\"",StringComparison.Ordinal),
                    "served operator HTML includes actual campaign/tournament controls and restrictive headers");
            }
            foreach(var path in new[]{"/hokmnameh/sponsorship-ops.js","/hokmnameh/sponsorship-ops.css"})
            {
                using var asset=await client.GetAsync(path,ct);
                assert(asset.IsSuccessStatusCode&&asset.Headers.CacheControl?.NoStore==true&&asset.Headers.TryGetValues("X-Content-Type-Options",out _),
                    "real embedded operator assets served with no-store/nosniff");
            }
            assert((await Send(client,root+"/me",HttpMethod.Get,null,ct)).Code==401&&
                (await Send(client,root+"/campaigns",HttpMethod.Get,playerToken,ct)).Code==403&&
                (await Send(client,root+"/tournaments",HttpMethod.Get,playerToken,ct)).Code==403,
                "operator reads reject missing bearer and ordinary verified player");
            foreach(var (token,role) in new[]{(operatorToken,"Operator"),(reviewerToken,"Reviewer"),(attestorToken,"Attestor")})
            {
                var me=await Send(client,root+"/me",HttpMethod.Get,token,ct);
                using var json=JsonDocument.Parse(me.Body);
                assert(me.Code==200&&me.NoStore&&json.RootElement.GetProperty("role").GetString()==role,"actual authenticated operator role matches configured account");
            }
            var id=Guid.NewGuid();var campaign=root+"/campaigns/"+id.ToString("D")+"/1";
            var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var input=new{name="HTTP synthetic campaign",startsAt=now.AddMinutes(-5),endsAt=now.AddHours(1),budgetMinor=0,currency="XXX"};
            assert((await Send(client,campaign,HttpMethod.Put,playerToken,ct,input)).Code==403&&
                (await Send(client,campaign,HttpMethod.Put,operatorToken,ct,input)).Code==200&&
                (await Send(client,campaign+"/approval",HttpMethod.Post,operatorToken,ct)).Code==403&&
                (await Send(client,campaign+"/approval",HttpMethod.Post,reviewerToken,ct)).Code==200,
                "operator API enforces proposal/independent approval roles; zero-budget synthetic campaign only");
            var report=await Send(client,root+"/campaigns",HttpMethod.Get,operatorToken,ct);
            using(var json=JsonDocument.Parse(report.Body))
            {
                var own=json.RootElement.EnumerateArray().Single(x=>x.GetProperty("terms").GetProperty("key").GetProperty("id").GetGuid()==id);
                assert(report.Code==200&&report.NoStore&&own.GetProperty("approved").GetBoolean()&&
                    own.GetProperty("allocatedBudgetMinor").GetInt64()==0,"operator report reads committed approval and zero actual allocation");
            }
            using(var revoke=new NpgsqlCommand("UPDATE auth_sessions SET revoked_at=now() WHERE token_hash=@h",db))
            {revoke.Parameters.AddWithValue("h",SHA256.HashData(Encoding.UTF8.GetBytes(operatorToken)));await revoke.ExecuteNonQueryAsync(ct);}
            assert((await Send(client,root+"/me",HttpMethod.Get,operatorToken,ct)).Code==401,"revoked operator session loses access");
            Console.WriteLine("PASS: S10-W03-T02 actual loopback operator HTTP, assets/headers, roles, proposal/approval, committed report and revocation");
        }
        finally{await app.StopAsync(CancellationToken.None);}
    }

    internal static async Task FunnelAsync(string database,Action<bool,string> assert)
    {
        Guard(database);
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(30));var ct=limit.Token;
        var key=RandomNumberGenerator.GetBytes(32);
        var settings=new Dictionary<string,string?>{["ConnectionStrings:Postgres"]=database,["Hokm:BetaFunnel:Enabled"]="true",
            ["Hokm:BetaFunnel:ScopeKeyBase64"]=Convert.ToBase64String(key)};
        const string root="/hokmnameh/api/v1/beta-funnel";
        try
        {
            var builder=Builder("Development",settings);
            await using var app=builder.Build();app.UseRouting();app.UseRateLimiter();
            app.MapGroup("/hokmnameh").MapDevelopmentBetaFunnel(app);
            await app.StartAsync(ct);
            try
            {
                var auth=app.Services.GetRequiredService<AuthService>();
                var a=await auth.CreateGuestAsync(ct);var b=await auth.CreateGuestAsync(ct);
                using var client=Client(app);var store=new BetaFunnelEndpoints.Store(database,key);
                var subject=store.Subject(a.AccountId);var other=store.Subject(b.AccountId);
                await using var db=new NpgsqlConnection(database);await db.OpenAsync(ct);
                async Task<long> Count(byte[] s)
                {
                    using var q=new NpgsqlCommand("SELECT count(*) FROM development_beta_funnel_days_v1 WHERE subject=@s",db);
                    q.Parameters.AddWithValue("s",s);return (long)(await q.ExecuteScalarAsync(ct))!;
                }
                assert((await Send(client,root+"/consent",HttpMethod.Get,null,ct)).Code==401,"beta consent requires actual bearer");
                var empty=await Send(client,root+"/consent",HttpMethod.Get,a.AccessToken,ct);
                using(var json=JsonDocument.Parse(empty.Body))
                    assert(empty.Code==200&&empty.NoStore&&!json.RootElement.GetProperty("allowed").GetBoolean(),"beta funnel HTTP defaults opted out/private");
                assert((await Send(client,root+"/step",HttpMethod.Post,a.AccessToken,ct,new{step="session-start"})).Code==204&&
                    await Count(subject)==0,"pre-consent HTTP event records nothing");
                assert((await Send(client,root+"/consent",HttpMethod.Put,a.AccessToken,ct,new{policyRevision="unknown",allowed=true})).Code==400&&
                    (await Send(client,root+"/consent",HttpMethod.Put,a.AccessToken,ct,new{policyRevision=BetaFunnelEndpoints.Policy,allowed=true,accountId=b.AccountId})).Code==204&&
                    await store.HasAsync(subject,ct)&&!await store.HasAsync(other,ct),"consent binds to authenticated account, rejects wrong revision");
                string[] steps=["session-start","tutorial-finished","connect-attempt","connect-ok","connect-failed","hand-finished"];
                foreach(var step in steps)
                    assert((await Send(client,root+"/step",HttpMethod.Post,a.AccessToken,ct,new{step})).Code==204,"approved aggregate funnel step accepted");
                assert((await Send(client,root+"/step",HttpMethod.Post,a.AccessToken,ct,new{step="raw-card-observation"})).Code==400&&
                    (await Send(client,root+"/step",HttpMethod.Post,a.AccessToken,ct,new{step="session-start"})).Code==204&&
                    await Count(subject)==6&&await Count(other)==0,"six allowlisted steps only, duplicates and other accounts isolated");
                assert((await Send(client,root+"/consent",HttpMethod.Put,a.AccessToken,ct,new{policyRevision=BetaFunnelEndpoints.Policy,allowed=false})).Code==204&&
                    (await Send(client,root+"/step",HttpMethod.Post,a.AccessToken,ct,new{step="hand-finished"})).Code==204&&
                    await Count(subject)==0&&!await store.HasAsync(subject,ct),"HTTP withdrawal removes rows and prevents further collection");
            }
            finally{await app.StopAsync(CancellationToken.None);}
            var prodBuilder=Builder("Production",settings);
            await using(var prod=prodBuilder.Build())
            {
                prod.UseRouting();prod.UseRateLimiter();prod.MapGroup("/hokmnameh").MapDevelopmentBetaFunnel(prod);
                await prod.StartAsync(ct);
                try{using var client=Client(prod);assert((await Send(client,root+"/consent",HttpMethod.Get,null,ct)).Code==404,
                    "beta funnel does not register outside Development even with synthetic enablement");}
                finally{await prod.StopAsync(CancellationToken.None);}
            }
            Console.WriteLine("PASS: S13-W03-T01 actual authenticated loopback consent, allowlisted funnel, erasure and non-Development route absence");
        }
        finally{CryptographicOperations.ZeroMemory(key);}
    }
}
