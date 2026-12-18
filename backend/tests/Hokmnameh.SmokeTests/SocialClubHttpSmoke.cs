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

internal static class SocialClubHttpSmoke
{
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var config=new NpgsqlConnectionStringBuilder(cs);
        if(config.Database!="hokmnameh_ci"||config.Host is not("localhost" or "127.0.0.1"))return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));var ct=timeout.Token;
        const string root="/hokmnameh/api/v1/social/clubs";
        WebApplication Builder(string env,bool enabled)
        {
            var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName=env});
            builder.Logging.ClearProviders();builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:Postgres"]=cs,["Hokm:SocialProfiles:Enabled"]="true",["Hokm:SocialClubs:Enabled"]=enabled.ToString()});
            builder.Services.AddSingleton<AuthService>();
            builder.Services.AddRateLimiter(options=>
            {
                options.RejectionStatusCode=429;
                options.AddFixedWindowLimiter("authenticated-command",o=>{o.PermitLimit=100;o.Window=TimeSpan.FromMinutes(1);o.QueueLimit=0;});
                options.AddFixedWindowLimiter("social-write",o=>{o.PermitLimit=60;o.Window=TimeSpan.FromMinutes(1);o.QueueLimit=0;});
            });
            var app=builder.Build();app.UseRouting();app.UseRateLimiter();app.MapGroup("/hokmnameh").MapDevelopmentSocialClubs(app);return app;
        }
        foreach(var pair in new[]{("Development",false),("Production",true)})
        {
            await using var disabled=Builder(pair.Item1,pair.Item2);await disabled.StartAsync(ct);
            try{using var client=new HttpClient{BaseAddress=new Uri(disabled.Urls.Single())};using var read=await client.GetAsync(root,ct);
                assert((int)read.StatusCode==404,"club routes absent without flag or outside Development");}
            finally{await disabled.StopAsync(CancellationToken.None);}
        }
        await using var host=Builder("Development",true);await host.StartAsync(ct);
        try
        {
            using var client=new HttpClient{BaseAddress=new Uri(host.Urls.Single())};
            var auth=host.Services.GetRequiredService<AuthService>();
            var a=await auth.CreateGuestAsync(ct);var b=await auth.CreateGuestAsync(ct);var other=await auth.CreateGuestAsync(ct);
            var profiles=new SocialProfileStore(cs);
            var aSettings=(await profiles.EnsureOwnSettingsAsync(a.AccountId,ct))!;
            var bSettings=(await profiles.EnsureOwnSettingsAsync(b.AccountId,ct))!;
            var otherSettings=(await profiles.EnsureOwnSettingsAsync(other.AccountId,ct))!;
            var aa=aSettings.PublicProfileId;var bb=bSettings.PublicProfileId;var oo=otherSettings.PublicProfileId;
            assert(await profiles.ChangePrivacyAsync(b.AccountId,1,SocialVisibility.Public,true,false,SocialRegionDisclosure.None,ct) is not null&&
                await profiles.ApplyAliasActionAsync(a.AccountId,bb,0,SocialFriendAction.Request,ct)==SocialFriendStatus.Proposed&&
                await profiles.ApplyAliasActionAsync(b.AccountId,aa,1,SocialFriendAction.Accept,ct)==SocialFriendStatus.Proposed,
                "fixture accepted friendship established before separate club consent");
            async Task<(int Code,JsonElement? Json,bool NoStore)> Send(string path,HttpMethod method,string? bearer,object? body=null)
            {
                using var req=new HttpRequestMessage(method,root+path);
                if(bearer!=null)req.Headers.Authorization=new("Bearer",bearer);
                if(body!=null)req.Content=JsonContent.Create(body);
                using var res=await client.SendAsync(req,ct);var text=await res.Content.ReadAsStringAsync(ct);JsonElement? json=null;
                if(res.IsSuccessStatusCode&&text.Length>0){using var parsed=JsonDocument.Parse(text);json=parsed.RootElement.Clone();}
                return ((int)res.StatusCode,json,res.Headers.CacheControl?.NoStore==true);
            }
            async Task<int> Consent(string bearer,bool enabled)=>
                (await Send("/consent",HttpMethod.Put,bearer,new{enabled})).Code;
            assert((await Send("",HttpMethod.Get,null)).Code==401&&
                (await Send("/consent",HttpMethod.Get,a.AccessToken)).Json!.Value.GetProperty("enabled").GetBoolean()==false&&
                (await Send("",HttpMethod.Post,a.AccessToken)).Code==409,"club creation denies unauthenticated and nonconsenting actors");
            assert(await Consent(a.AccessToken,true)==200,"leader explicit separate club consent");
            var created=await Send("",HttpMethod.Post,a.AccessToken);
            var club=created.Json!.Value.GetProperty("clubId").GetGuid();string path="/"+club.ToString("D");
            assert(created.Code==201&&created.NoStore&&created.Json.Value.GetProperty("name").GetString()!.StartsWith("Pilot Club ",StringComparison.Ordinal)&&
                (await Send("",HttpMethod.Post,a.AccessToken)).Code==409,"fixed safe name, no paid entitlement, one pilot club membership");
            async Task<int> Action(string bearer,long v,string action,Guid? alias=null,Guid? invite=null)=>
                (await Send(path+"/action",HttpMethod.Post,bearer,new{expectedVersion=v,action,publicProfileId=alias,invitationId=invite,accountId=other.AccountId})).Code;
            assert(await Action(a.AccessToken,1,"invite",bb)==404&&await Consent(b.AccessToken,true)==200&&
                await Consent(other.AccessToken,true)==200&&await Action(a.AccessToken,1,"invite",oo)==404&&
                await Action(a.AccessToken,1,"invite",b.AccountId)==404,"friendship and club opt-in both required; private IDs denied");
            var invited=await Task.WhenAll(Action(a.AccessToken,1,"invite",bb),Action(a.AccessToken,1,"invite",bb));
            assert(invited.Count(x=>x==200)==1&&invited.Count(x=>x==404)==1,"version fence accepts only one concurrent invite");
            var inbox=await Send("",HttpMethod.Get,b.AccessToken);
            var item=inbox.Json!.Value.EnumerateArray().Single();
            Guid invitation=item.GetProperty("invitationId").GetGuid();
            var preview=await Send(path,HttpMethod.Get,b.AccessToken);
            assert(inbox.NoStore&&item.GetProperty("clubId").GetGuid()==club&&item.GetProperty("role").GetString()=="invitee"&&
                preview.Json!.Value.GetProperty("members").GetArrayLength()==0&&
                (await Send(path,HttpMethod.Get,other.AccessToken)).Code==404&&
                await Action(other.AccessToken,2,"accept",invite:invitation)==404,"only invited account can preview/accept; no private roster");
            var clubQuery=SocialPlayerQuery.List(SocialPlayerPage.Clubs);
            var clubList=SocialPlayerData.Parse(clubQuery,inbox.Json!.Value.GetRawText());
            var detailQuery=SocialPlayerQuery.Detail(SocialPlayerPage.Club,club.ToString("D"));
            var previewView=SocialPlayerData.Parse(detailQuery,preview.Json!.Value.GetRawText());
            var incompleteClub=System.Text.Json.Nodes.JsonNode.Parse(preview.Json.Value.GetRawText())!.AsObject();
            incompleteClub.Remove("invitations");
            assert(SocialPlayerData.Parse(detailQuery,incompleteClub.ToJsonString())==null&&
                SocialPlayerData.Parse(SocialPlayerQuery.Consent(),"{\"known\":true}")==null&&
                SocialPlayerData.Parse(SocialPlayerQuery.Consent(),"{\"known\":true,\"enabled\":false}")?.Consent.enabled==false,
                "missing club roster or consent field rejected; explicit false remains valid");
            Console.WriteLine("PASS: S09-W01-T03 actual club projection and explicit consent wire fail closed on omission");
            assert(clubList?.Clubs.Length==1&&clubList.Clubs[0].role=="invitee"&&previewView?.Club.members.Length==0&&
                Guid.Parse(previewView.Club.invitationId)==invitation,"S09-W01-T03 actual club list and invited-only roster map to Unity");
            assert(await Consent(b.AccessToken,false)==200&&(await Send("",HttpMethod.Get,b.AccessToken)).Json!.Value.GetArrayLength()==0&&
                (await Send(path,HttpMethod.Get,b.AccessToken)).Code==404&&await Action(b.AccessToken,2,"accept",invite:invitation)==404,
                "withdrawal hides invitation and blocks acceptance");
            var acceptInvite=SocialPlayerCommand.Club(previewView,"accept");
            assert(acceptInvite!=null&&SocialPlayerCommand.Club(previewView,"leave")==null&&
                SocialPlayerCommand.Invite(previewView,aa.ToString("D"))==null,"S09-W01-T03 actual invitee can accept only matching invitation, no leader action");
            using var inviteBody=JsonDocument.Parse(acceptInvite!.Json);
            assert(await Consent(b.AccessToken,true)==200&&
                (await Send(acceptInvite.Path.Substring("/api/v1/social/clubs".Length),HttpMethod.Post,b.AccessToken,inviteBody.RootElement)).Code==200&&
                await Action(b.AccessToken,2,"accept",invite:invitation)==404,"runtime club acceptance and stale replay rejected");
            var roster=await Send(path,HttpMethod.Get,b.AccessToken);
            assert(roster.NoStore&&roster.Json!.Value.GetProperty("role").GetString()=="member"&&
                roster.Json.Value.GetProperty("members").EnumerateArray().All(m=>!m.TryGetProperty("accountId",out _))&&
                roster.Json.Value.GetProperty("members").EnumerateArray().Any(m=>m.GetProperty("publicProfileId").GetGuid()==aa),
                "member sees club aliases, not account IDs");
            var memberView=SocialPlayerData.Parse(detailQuery,roster.Json!.Value.GetRawText());
            assert(memberView?.Club.role=="member"&&memberView.Club.members.Any(x=>Guid.Parse(x.publicProfileId)==aa),
                "S09-W01-T03 actual member roster DTO uses authorized public aliases");
            assert(await Action(b.AccessToken,3,"transfer",aa)==404&&await Action(a.AccessToken,3,"transfer",bb)==200&&
                await Action(a.AccessToken,4,"remove",bb)==404,"only leader can transfer or remove");
            assert(await Action(b.AccessToken,4,"remove",aa)==200&&(await Send(path,HttpMethod.Get,a.AccessToken)).Code==404&&
                (await Send("",HttpMethod.Get,a.AccessToken)).Json!.Value.GetArrayLength()==0,"removed member cannot read roster");
            // No member-controlled points, close or arbitrary action is exposed.
            assert(await Action(b.AccessToken,5,"score")==400&&await Action(b.AccessToken,5,"close-season")==400,
                "points and closure not caller writable");
            var season=RankedSeasonPolicy.WindowContaining(DateTimeOffset.UtcNow);
            var prior=RankedSeasonPolicy.WindowContaining(season.StartsAt.AddSeconds(-1));
            var store=new SocialClubStore(cs);
            assert(await store.CloseSeasonAsync(club,prior,Guid.NewGuid(),true,ct)==null&&
                await store.RecordScoreAsync(new(club,b.AccountId,Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),season.Id,"fixture",season.StartsAt,season.StartsAt.AddSeconds(1),1),season,true,ct)==SocialClubScoreDecision.Conflict,
                "pilot never writes ranked score or production closure even through internal adapter");
            assert(await Action(b.AccessToken,5,"leave")==200&&(await Send(path,HttpMethod.Get,b.AccessToken)).Code==404,
                "last leader leave closes empty pilot");
            await using var db=new NpgsqlConnection(cs);await db.OpenAsync(ct);
            await using var cmd=new NpgsqlCommand("""
                SELECT (SELECT count(*) FROM social_club_audit_v1 WHERE club_id=@c),
                    (SELECT count(*) FROM social_club_members_v1 WHERE club_id=@c),
                    (SELECT count(*) FROM social_club_scores_v1 WHERE club_id=@c),
                    (SELECT closed FROM social_clubs_v1 WHERE club_id=@c)
                """,db);
            cmd.Parameters.AddWithValue("c",club);await using var row=await cmd.ExecuteReaderAsync(ct);
            assert(await row.ReadAsync(ct)&&row.GetInt64(0)==6&&row.GetInt64(1)==0&&row.GetInt64(2)==0&&row.GetBoolean(3),
                "six exact audited transitions, closed roster, zero scores");
            Console.WriteLine("PASS: S09-W01-T02 actual Development club alias API, separate consent, concurrent invite, acceptance, leader transfer, remove, leave/closure, exact audit, no ranked score write");
        }
        finally{await host.StopAsync(CancellationToken.None);}
    }
}

