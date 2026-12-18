using System.Net.Http.Json;
using System.Text.Json;
using Hokmnameh.Api;
using Hokmnameh.Unity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static class SocialProfileHttpSmoke
{
    private sealed class BoardAuthority:ISocialBoardAuthority
    {
        internal Guid Viewer;internal bool Complete=true;
        public Task<SocialBoardSnapshot?> ReadAsync(Guid viewer,RankedSeasonWindow season,SocialLeaderboardScope scope,CancellationToken ct)
        {
            if(viewer!=Viewer||scope!=SocialLeaderboardScope.Country)return Task.FromResult<SocialBoardSnapshot?>(null);
            var account=Guid.NewGuid();var region=new SocialRegionPath("fixture-country",null,null);
            var candidate=new SocialLeaderboardCandidate(new(new(account,SocialVisibility.Public,false,true,SocialRegionDisclosure.Country,1),
                Guid.NewGuid(),"Fixture","avatar-01",region),SocialFriendPair.Empty(viewer,account),new(account,season.Id,123,4,3));
            return Task.FromResult<SocialBoardSnapshot?>(new(viewer,season,new(scope,region),Complete,DateTimeOffset.UtcNow.AddSeconds(-1),[candidate]));
        }
    }
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var config=new NpgsqlConnectionStringBuilder(cs);
        if(config.Database!="hokmnameh_ci"||config.Host is not("localhost" or "127.0.0.1"))return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));var ct=timeout.Token;
        var boardAuthority=new BoardAuthority();
        WebApplication Builder(string env,bool enable)
        {
            var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName=env});
            builder.Logging.ClearProviders();builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:Postgres"]=cs,["Hokm:SocialProfiles:Enabled"]=enable.ToString(),["Hokm:SocialLeaderboard:Enabled"]="true"});
            builder.Services.AddSingleton<AuthService>();builder.Services.AddSingleton<ISocialBoardAuthority>(boardAuthority);
            builder.Services.AddRateLimiter(options=>
            {
                options.RejectionStatusCode=429;
                options.AddFixedWindowLimiter("authenticated-command",o=>{o.PermitLimit=100;o.Window=TimeSpan.FromMinutes(1);o.QueueLimit=0;});
                options.AddFixedWindowLimiter("social-write",o=>{o.PermitLimit=20;o.Window=TimeSpan.FromMinutes(1);o.QueueLimit=0;});
            });
            var app=builder.Build();app.UseRouting();app.UseRateLimiter();var api=app.MapGroup("/hokmnameh");api.MapDevelopmentSocialProfiles(app);api.MapDevelopmentSocialLeaderboard(app);return app;
        }
        const string root="/hokmnameh/api/v1/social";
        await using(var disabled=Builder("Development",false))
        {
            await disabled.StartAsync(ct);
            try{using var client=new HttpClient{BaseAddress=new Uri(disabled.Urls.Single())};
                using var read=await client.GetAsync(root+"/me",ct);assert((int)read.StatusCode==404,"disabled social pilot is absent");
                using var board=await client.GetAsync(root+"/leaderboard?scope=country&metric=cups",ct);assert((int)board.StatusCode==404,"disabled social leaderboard absent");}
            finally{await disabled.StopAsync(CancellationToken.None);}
        }
        await using(var production=Builder("Production",true))
        {
            await production.StartAsync(ct);
            try{using var client=new HttpClient{BaseAddress=new Uri(production.Urls.Single())};
                using var read=await client.GetAsync(root+"/me",ct);assert((int)read.StatusCode==404,"social pilot absent outside Development even with flag");
                using var board=await client.GetAsync(root+"/leaderboard?scope=country&metric=cups",ct);assert((int)board.StatusCode==404,"production social leaderboard absent");}
            finally{await production.StopAsync(CancellationToken.None);}
        }
        await using var host=Builder("Development",true);
        await host.StartAsync(ct);
        try
        {
            using var client=new HttpClient{BaseAddress=new Uri(host.Urls.Single())};
            var auth=host.Services.GetRequiredService<AuthService>();
            var a=await auth.CreateGuestAsync(ct);var b=await auth.CreateGuestAsync(ct);var outsider=await auth.CreateGuestAsync(ct);
            async Task<(int Code,JsonElement? Json,bool NoStore)> Send(string path,HttpMethod method,string? bearer,object? data=null)
            {
                using var req=new HttpRequestMessage(method,root+path);
                if(bearer!=null)req.Headers.Authorization=new("Bearer",bearer);
                if(data!=null)req.Content=JsonContent.Create(data);
                using var res=await client.SendAsync(req,ct);
                var body=await res.Content.ReadAsStringAsync(ct);JsonElement? element=null;
                if(res.IsSuccessStatusCode&&body.Length>0)
                {using var json=JsonDocument.Parse(body);element=json.RootElement.Clone();}
                return ((int)res.StatusCode,element,res.Headers.CacheControl?.NoStore==true);
            }
            assert((await Send("/me",HttpMethod.Get,null)).Code==401,"pilot requires bearer");
            boardAuthority.Viewer=a.AccountId;
            const string boardPath="/leaderboard?scope=country&metric=cups";
            var board=await Send(boardPath,HttpMethod.Get,a.AccessToken);
            assert(board.Code==200&&board.NoStore&&board.Json!.Value.GetProperty("total").GetInt32()==1&&
                board.Json.Value.GetProperty("rows")[0].GetProperty("cups").GetInt32()==123&&
                !board.Json.Value.GetProperty("rows")[0].TryGetProperty("accountId",out _)&&
                !board.Json.Value.GetProperty("rows")[0].TryGetProperty("region",out _),"S09-W01-T03 authorized consent-scoped leaderboard exposes aliases only");
            var boardQuery=SocialPlayerQuery.Rankings(SocialLeaderboardPresentation.Scope.Country,SocialLeaderboardPresentation.Metric.Cups);
            var actualBoard=SocialPlayerData.Parse(boardQuery,board.Json!.Value.GetRawText());
            assert(actualBoard?.Board.rows.Length==1&&actualBoard.Board.rows[0].Format(false).WinRate=="75.0%"&&
                actualBoard.Board.rows[0].Format(true).Cups=="۱۲۳","S09-W01-T03 actual authenticated board maps to Unity localized metric rows");
            foreach(var key in new[]{"wins","played","cups","hasWinPercent","displayWinPercent"})
            {
                var altered=System.Text.Json.Nodes.JsonNode.Parse(board.Json.Value.GetRawText())!;
                altered["rows"]!.AsArray()[0]!.AsObject().Remove(key);
                assert(SocialPlayerData.Parse(boardQuery,altered.ToJsonString())==null,"missing ranking metric rejected before default");
            }
            string duplicateBoard=board.Json.Value.GetRawText().Replace("\"cups\":","\"cups\":0,\"Cups\":");
            assert(SocialPlayerData.Parse(boardQuery,duplicateBoard)==null,"duplicate case-ambiguous ranking metric rejected");
            Console.WriteLine("PASS: S09-W01-T03 actual authenticated leaderboard denies incomplete or ambiguous metric wire");
            var lease=new SocialPlayerReadLease();lease.Begin(boardQuery,double.NaN);
            assert(!lease.Accept(boardQuery,actualBoard,10),"invalid monotonic lease baseline denied");
            lease.Begin(boardQuery,10);
            assert(lease.Accept(boardQuery,actualBoard,10.1)&&lease.Current(10.1)==actualBoard&&lease.Current(50)==null,
                "social read lease expires rather than exposing stale ranking");
            assert(lease.Current(10.2)==null&&!lease.Accept(boardQuery,actualBoard,10.3),
                "expired social source cannot reappear after clock rollback or a second reply");
            lease.Begin(boardQuery,10);
            assert(lease.Accept(boardQuery,actualBoard,10.1)&&lease.Current(10.2)==actualBoard&&
                lease.Current(10.15)==null&&lease.Current(10.3)==null&&!lease.Accept(boardQuery,actualBoard,10.4),
                "even rollback inside the active lifetime revokes the exact social command source");
            lease.Begin(boardQuery,10);
            assert(lease.Current(10.2)==null&&!lease.Accept(boardQuery,actualBoard,10.1)&&lease.Current(10.3)==null,
                "clock rollback before the first reply revokes pending lease");
            foreach(var badClock in new[]{double.NaN,double.PositiveInfinity,double.NegativeInfinity})
            {
                lease.Begin(boardQuery,10);
                assert(lease.Accept(boardQuery,actualBoard,10.1)&&lease.Current(badClock)==null&&lease.Current(10.2)==null,
                    "invalid monotonic read cannot later resurrect cached social data");
            }
            lease.Begin(boardQuery,10);
            assert(lease.Accept(boardQuery,actualBoard,10.1)&&lease.Current(10.1)==actualBoard,
                "explicit fresh authorized query can acquire a new lease after clock/expiry fault");
            lease.Begin(boardQuery,10);
            assert(lease.Current(23)==null&&!lease.Accept(boardQuery,actualBoard,10.1),
                "timed out pending read cannot acquire a lease by rewinding time");
            Console.WriteLine("PASS: S09-W01-T03 social read lease irrevocable expiration and monotonic clock fault; actual isolated HTTP projection");
            var otherQuery=SocialPlayerQuery.Rankings(SocialLeaderboardPresentation.Scope.City,SocialLeaderboardPresentation.Metric.Wins);
            lease.Begin(otherQuery,10);
            assert(!lease.Accept(boardQuery,actualBoard,10.1)&&SocialPlayerData.Parse(otherQuery,board.Json.Value.GetRawText())==null,
                "old scope and metric cannot fill new social page");
            assert((await Send(boardPath,HttpMethod.Get,null)).Code==401&&
                (await Send(boardPath,HttpMethod.Get,b.AccessToken)).Code==404&&
                (await Send("/leaderboard?scope=wrong&metric=cups",HttpMethod.Get,a.AccessToken)).Code==400,
                "leaderboard authorization, consent and canonical scope");
            boardAuthority.Complete=false;
            assert((await Send(boardPath,HttpMethod.Get,a.AccessToken)).Code==503,"partial board cannot masquerade as complete");
            boardAuthority.Complete=true;
            var aSettings=await Send("/me",HttpMethod.Get,a.AccessToken);var bSettings=await Send("/me",HttpMethod.Get,b.AccessToken);
            var aJson=aSettings.Json!.Value;var bJson=bSettings.Json!.Value;
            Guid aa=aJson.GetProperty("publicProfileId").GetGuid(),bb=bJson.GetProperty("publicProfileId").GetGuid();
            assert(aSettings.NoStore&&bSettings.NoStore&&aa!=a.AccountId&&bb!=b.AccountId&&aa!=bb&&
                aJson.GetProperty("visibility").GetString()=="private"&&!aJson.GetProperty("allowFriendRequests").GetBoolean()&&
                !aJson.TryGetProperty("accountId",out _),"own settings default private; genuine independent social alias; no private account ID");
            string Profile(Guid alias)=>"/profiles/"+alias.ToString("D");
            string Relation(Guid alias)=>"/relationships/"+alias.ToString("D");
            async Task<int> Action(string bearer,Guid alias,long version,string action)=>
                (await Send(Relation(alias)+"/action",HttpMethod.Post,bearer,new{expectedVersion=version,action,accountId=outsider.AccountId})).Code;
            assert((await Send(Profile(bb),HttpMethod.Get,a.AccessToken)).Code==404&&
                (await Send(Relation(bb),HttpMethod.Get,a.AccessToken)).Code==404&&
                await Action(a.AccessToken,bb,0,"request")==404&&
                await Action(a.AccessToken,b.AccountId,0,"request")==404,
                "private, unknown and private-account-ID lookups denied uniformly");
            var privacy=await Send("/me/privacy",HttpMethod.Put,b.AccessToken,new{expectedVersion=1,visibility="public",allowFriendRequests=true,allowLeaderboard=false});
            assert(privacy.Code==200&&privacy.Json!.Value.GetProperty("version").GetInt64()==2&&
                (await Send("/me/privacy",HttpMethod.Put,b.AccessToken,new{expectedVersion=1,visibility="private",allowFriendRequests=false,allowLeaderboard=false})).Code==409,
                "explicit opt-in and stale privacy mutation rejected");
            var publicView=await Send(Profile(bb),HttpMethod.Get,a.AccessToken);
            assert(publicView.Code==200&&publicView.NoStore&&publicView.Json!.Value.GetProperty("publicProfileId").GetGuid()==bb&&
                !publicView.Json.Value.TryGetProperty("accountId",out _)&&publicView.Json.Value.GetProperty("region").ValueKind==JsonValueKind.Null,
                "public projection has no private ID or inferred region");
            var pair=await Task.WhenAll(Action(a.AccessToken,bb,0,"request"),Action(a.AccessToken,bb,0,"request"));
            assert(pair.Count(x=>x==204)==1&&pair.Count(x=>x==409)==1,"one durable request under concurrent CAS");
            var inbox=await Send("/relationships",HttpMethod.Get,b.AccessToken);
            var invitation=inbox.Json!.Value.EnumerateArray().Single();
            assert(inbox.NoStore&&invitation.GetProperty("publicProfileId").GetGuid()==aa&&invitation.GetProperty("connection").GetString()=="incoming"&&
                invitation.GetProperty("version").GetInt64()==1&&!invitation.TryGetProperty("accountId",out _),
                "recipient sees incoming alias only, even when requester profile is private");
            var friendQuery=SocialPlayerQuery.List(SocialPlayerPage.Friends);
            var friendPage=SocialPlayerData.Parse(friendQuery,inbox.Json!.Value.GetRawText());
            var missingBlock=System.Text.Json.Nodes.JsonNode.Parse(inbox.Json.Value.GetRawText())!.AsArray();
            missingBlock[0]!.AsObject().Remove("blockedByMe");
            assert(SocialPlayerData.Parse(friendQuery,missingBlock.ToJsonString())==null,"missing relationship blocking flag cannot default false");
            assert(friendPage?.Friends.Length==1&&friendPage.Friends[0].connection=="incoming"&&Guid.Parse(friendPage.Friends[0].publicProfileId)==aa,
                "S09-W01-T03 actual relationship JSON maps to Unity incoming public alias");
            var incomingDetail=await Send(Relation(aa),HttpMethod.Get,b.AccessToken);
            var incoming=SocialPlayerData.Parse(SocialPlayerQuery.Detail(SocialPlayerPage.Relationship,aa.ToString("D")),
                incomingDetail.Json!.Value.GetRawText());
            var accept=SocialPlayerCommand.Friend(incoming,"accept");
            assert(accept!=null&&SocialPlayerCommand.Friend(incoming,"request")==null&&SocialPlayerCommand.Friend(friendPage,"accept")==null&&
                !accept.Json.Contains("accountId"),"S09-W01-T03 action requires actual fresh incoming detail, exact alias/version and no actor override");
            using var acceptBody=JsonDocument.Parse(accept!.Json);
            assert(await Action(a.AccessToken,bb,1,"accept")==404&&await Action(outsider.AccessToken,aa,1,"accept")==404&&
                (await Send(accept.Path.Substring("/api/v1/social".Length),HttpMethod.Post,b.AccessToken,acceptBody.RootElement)).Code==204,
                "only requested recipient can accept via actual runtime command JSON");
            var friends=await Send(Relation(bb),HttpMethod.Get,a.AccessToken);
            assert(friends.Json!.Value.GetProperty("connection").GetString()=="friends"&&
                (await Send("/me/privacy",HttpMethod.Put,b.AccessToken,new{expectedVersion=2,visibility="friends",allowFriendRequests=true,allowLeaderboard=false})).Code==200&&
                (await Send(Profile(bb),HttpMethod.Get,a.AccessToken)).Code==200&&(await Send(Profile(bb),HttpMethod.Get,outsider.AccessToken)).Code==404,
                "friends-only visibility permits only accepted friend");
            assert(await Action(b.AccessToken,aa,2,"block")==204&&
                (await Send(Profile(bb),HttpMethod.Get,a.AccessToken)).Code==404&&
                (await Send(Relation(bb),HttpMethod.Get,a.AccessToken)).Code==404&&
                (await Send("/relationships",HttpMethod.Get,a.AccessToken)).Json!.Value.GetArrayLength()==0,
                "block clears connection, hides peer block and removes relationship from other inbox");
            var ownBlock=await Send(Relation(aa),HttpMethod.Get,b.AccessToken);
            assert(ownBlock.Json!.Value.GetProperty("blockedByMe").GetBoolean()&&await Action(b.AccessToken,aa,3,"unblock")==204&&
                (await Send(Profile(bb),HttpMethod.Get,a.AccessToken)).Code==404,"unblock never restores friendship or prior consent");
            assert((await Send("/me/privacy",HttpMethod.Put,b.AccessToken,new{expectedVersion=3,visibility="public",allowFriendRequests=true,allowLeaderboard=false})).Code==200&&
                await Action(a.AccessToken,bb,4,"request")==204&&await Action(b.AccessToken,aa,5,"accept")==204&&
                await Action(a.AccessToken,bb,6,"remove")==204,"new consent and removal through actual alias API");
            assert((await Send("/relationships",HttpMethod.Get,a.AccessToken)).Json!.Value.GetArrayLength()==0,
                "removed relation is no longer in inbox");
            // The named mutation limiter is exercised without writing data.
            bool limited=false;
            for(int i=0;i<20;i++)
            {if(await Action(a.AccessToken,Guid.Empty,0,"invalid")==429){limited=true;break;}}
            assert(limited,"social mutation limiter rejects excessive requests");
            Console.WriteLine("PASS: S09-W01-T01 actual loopback social alias API, privacy CAS, receiver consent, friend-only projection, block/unblock, remove, no-store and rate-limit; Development-only");
        }
        finally{await host.StopAsync(CancellationToken.None);}
    }
}

