using Hokmnameh.Api;
using Npgsql;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Hokmnameh.Core;
using Hokmnameh.Unity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using UnityEngine;

internal static class TableReactionPostgresSmoke
{
    internal static async Task RunAsync(string cs, Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        using var db=new NpgsqlConnection(cs);db.Open();
        var accounts=Enumerable.Range(0,5).Select(_=>Guid.NewGuid()).ToArray();
        foreach(var a in accounts)Exec(db,"INSERT INTO accounts(id) VALUES(@a)",("a",a));
        var policy=new TableReactionReleasePolicy(TableReactionReleasePolicy.Current,true,30,120);
        var delivery=new TableReactionDelivery(cs,policy);
        // Deliberately synthetic snapshots of the validated-window storage contract.
        // OpenFreeResult's encrypted complete-replay verifier is NOT simulated or called here.
        // Separate fixed phases avoid sleeping/racing a common release deadline.
        var choosing=Seed(db,accounts,"free",0,true);
        var released=Seed(db,accounts,"free",-45,true);
        var expired=Seed(db,accounts,"free",-180,true);
        var active=Seed(db,accounts,"free",0,false);
        var ranked=Seed(db,accounts,"ranked",0,false);
        assert(delivery.Read(active,accounts[0])==null&&delivery.Read(ranked,accounts[0])==null&&
            delivery.Choose(active,accounts[0],"gg")==TableReactionResult.Unavailable&&
            delivery.Choose(ranked,accounts[0],"gg")==TableReactionResult.Unavailable,"reactions require an existing free result window");
        var disabled=new TableReactionDelivery(cs,policy with {Approved=false});
        var badSchedule=new TableReactionDelivery(cs,policy with {ChooseSeconds=10});
        assert(disabled.Read(choosing,accounts[0])==null&&badSchedule.Read(choosing,accounts[0])==null,
            "release stays denied if approval or persisted schedule disagrees");
        assert(delivery.Read(choosing,accounts[4])==null&&delivery.Choose(choosing,accounts[4],"gg")==TableReactionResult.Unavailable,
            "nonparticipant cannot read or send");
        assert(delivery.Choose(choosing,accounts[0],"invalid-fixture")==TableReactionResult.Invalid&&
            delivery.Choose(choosing,accounts[0],"GG")==TableReactionResult.Invalid&&
            delivery.Choose(choosing,accounts[3],"gg")==TableReactionResult.Unavailable,"exact catalog only; synthetic abandoned seat cannot send");
        var one=delivery.Choose(choosing,accounts[0],"gg");
        assert(one==TableReactionResult.Accepted&&delivery.Choose(choosing,accounts[0],"gg")==TableReactionResult.Replay&&
            delivery.Choose(choosing,accounts[0],"thanks")==TableReactionResult.Conflict,"immutable one choice per original sender");
        var race=await Task.WhenAll(Task.Run(()=>delivery.Choose(choosing,accounts[1],"handshake")),
            Task.Run(()=>delivery.Choose(choosing,accounts[1],"applause")));
        assert(race.Count(x=>x==TableReactionResult.Accepted)==1&&race.Count(x=>x==TableReactionResult.Conflict)==1,
            "concurrent choices serialized");
        var before=delivery.Read(choosing,accounts[2]);
        var own=delivery.Read(choosing,accounts[0]);
        assert(before is {Phase:TableReactionPhase.Choosing,CanChoose:true,OwnChoice:null}&&before.Items.Count==0&&
            before.RemainingMilliseconds is >0 and <=30000&&own is {OwnChoice:"gg",CanChoose:false}&&own.Items.Count==0,
            "before deadline no other choices, count, ordering or click-time payload");
        // Hold the exact shared rows used by peer mutations. The private
        // pre-release projection must not queue behind either lock.
        using(var lockTx=db.BeginTransaction())
        {
            using(var matchLock=new NpgsqlCommand("SELECT id FROM recorded_matches WHERE id=@m FOR UPDATE",db,lockTx))
            { matchLock.Parameters.AddWithValue("m",choosing);matchLock.ExecuteScalar(); }
            using(var windowLock=new NpgsqlCommand("SELECT match_id FROM table_reaction_windows_v1 WHERE match_id=@m FOR UPDATE",db,lockTx))
            { windowLock.Parameters.AddWithValue("m",choosing);windowLock.ExecuteScalar(); }
            var reads=Task.WhenAll(Task.Run(()=>delivery.Read(choosing,accounts[0])),
                Task.Run(()=>delivery.Read(choosing,accounts[2])));
            bool independent=await Task.WhenAny(reads,Task.Delay(TimeSpan.FromSeconds(3)))==reads;
            lockTx.Rollback();
            var views=await reads;
            assert(independent&&views[0] is {Phase:TableReactionPhase.Choosing,OwnChoice:"gg"}&&
                views[1] is {Phase:TableReactionPhase.Choosing,OwnChoice:null}&&views.All(v=>v!.Items.Count==0),
                "multiple participant reads do not wait for peer match/window locks or expose peer choices");
        }
        assert(delivery.Report(choosing,accounts[2],0,"suspected-signaling")==TableReactionResult.Closed,
            "no reporting or exposure during choice phase");
        // Released fixture choices are DB snapshots, not actual choices submitted late.
        InsertChoice(db,released,2,"thanks");InsertChoice(db,released,0,"gg");InsertChoice(db,released,1,"applause");
        assert(delivery.Choose(released,accounts[2],"thanks")==TableReactionResult.Replay&&
            delivery.Choose(released,accounts[2],"handshake")==TableReactionResult.Conflict&&
            delivery.Choose(released,accounts[3],"gg")==TableReactionResult.Unavailable,"released batch immutable");
        assert(delivery.Report(released,accounts[0],1,"harassment")==TableReactionResult.Unavailable,
            "report requires prior authorized delivery exposure");
        assert(delivery.SetMute(released,accounts[0],1,true)==TableReactionResult.Accepted&&
            delivery.SetMute(released,accounts[0],1,true)==TableReactionResult.Replay&&
            delivery.SetMute(released,accounts[0],0,true)==TableReactionResult.Invalid,"private mute and self-target validation");
        var muted=delivery.Read(released,accounts[0]);var peer=delivery.Read(released,accounts[2]);
        assert(muted is {Phase:TableReactionPhase.Released,CanChoose:false}&&
            muted.MutedSeats.SequenceEqual(new[]{1})&&muted.Items.Select(x=>x.Seat).SequenceEqual(new[]{0,2})&&
            peer!=null&&peer.MutedSeats.Count==0&&peer.Items.Select(x=>x.Seat).SequenceEqual(new[]{0,1,2}),
            "fixed canonical batch; mute is viewer-specific and never revealed to peers");
        assert(delivery.Report(released,accounts[0],1,"harassment")==TableReactionResult.Unavailable,
            "muted unseen content does not become evidence");
        assert(delivery.SetMute(released,accounts[0],1,false)==TableReactionResult.Accepted,"private unmute");
        var unmuted=delivery.Read(released,accounts[0]);
        assert(unmuted!=null&&unmuted.Items.Select(x=>x.Seat).SequenceEqual(new[]{0,1,2})&&
            delivery.Report(released,accounts[0],1,"harassment")==TableReactionResult.Accepted&&
            delivery.Report(released,accounts[0],1,"harassment")==TableReactionResult.Replay&&
            delivery.Report(released,accounts[0],1,"other-policy")==TableReactionResult.Conflict&&
            delivery.Report(released,accounts[0],2,"invalid-fixture")==TableReactionResult.Invalid,
            "previously exposed fixed reason reporting, immutable replay and harmless invalid reason rejection");
        var reporter=delivery.Read(released,accounts[0]);var sender=delivery.Read(released,accounts[1]);
        assert(reporter!=null&&reporter.ReportedSeats.SequenceEqual(new[]{1})&&sender!=null&&sender.ReportedSeats.Count==0,
            "report receipts private to reporter, no notification to sender");
        var closed=delivery.Read(expired,accounts[0]);
        assert(closed is {Phase:TableReactionPhase.Closed,CanChoose:false,RemainingMilliseconds:0,OwnChoice:null}&&
            closed.Items.Count==0&&closed.MutedSeats.Count==0&&closed.ReportedSeats.Count==0&&
            delivery.Choose(expired,accounts[0],"gg")==TableReactionResult.Closed&&
            delivery.SetMute(expired,accounts[0],1,true)==TableReactionResult.Closed&&
            delivery.Report(expired,accounts[0],1,"harassment")==TableReactionResult.Closed,"expired window hides content and denies commands");
        Exec(db,"UPDATE accounts SET status='restricted' WHERE id=@a",("a",accounts[2]));
        assert(delivery.Read(released,accounts[2])==null,"restricted account cannot retrieve batch");
        using(var check=new NpgsqlCommand("SELECT count(*) FROM match_events_v1 WHERE match_id=ANY(@ids)",db))
        {
            check.Parameters.AddWithValue("ids",new[]{choosing,released,expired,active,ranked});
            assert((long)check.ExecuteScalar()! == 5,"reaction choices, mutes and reports never append gameplay events");
        }
        Console.WriteLine("PASS: table reaction PostgreSQL synthetic terminal windows, catalog, concurrent choices, fixed release, private mute/report");
        await RunHttpAsync(cs,db,assert);
    }
    private static async Task RunHttpAsync(string cs,NpgsqlConnection db,Action<bool,string> assert)
    {
        // Explicit isolated synthetic gate and transient audit key, no deployed
        // configuration or real credentials. Reuse the existing committed-window
        // fixtures; a real encrypted full replay remains a separate gate.
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct=deadline.Token;
        WebApplication Build(bool enabled)
        {
            var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Development"});
            b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:Postgres"]=cs,["Hokm:AuditKeyBase64"]=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                ["Hokm:TableReactions:Enabled"]=enabled.ToString(),["Hokm:TableReactions:ApprovedRevision"]=TableReactionReleasePolicy.Current,
                ["Hokm:TableReactions:ChooseSeconds"]="30",["Hokm:TableReactions:ReadSeconds"]="120"});
            b.Services.AddSingleton<AuthService>();
            b.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("authenticated-command",l=>{l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
            var app=b.Build();app.UseRouting();app.UseRateLimiter();
            assert(app.MapGroup("/hokmnameh").MapTableReactionResults(app.Configuration)==enabled,"result reaction routes require explicit policy");
            return app;
        }
        const string root="/hokmnameh/api/v1/rooms/";
        string Path(Guid id)=>root+id.ToString("D")+"/result-reactions";
        await using(var off=Build(false))
        {
            await off.StartAsync(ct);
            try{using var http=new HttpClient{BaseAddress=new Uri(off.Urls.Single())};using var response=await http.GetAsync(Path(Guid.NewGuid()),ct);
                assert((int)response.StatusCode==404,"result reaction pilot disabled route absent");}
            finally{await off.StopAsync();}
        }
        await using var host=Build(true);await host.StartAsync(ct);
        try
        {
            using var http=new HttpClient{BaseAddress=new Uri(host.Urls.Single())};
            var auth=host.Services.GetRequiredService<AuthService>();
            // var inferred identity result type may change; collect explicit
            // account/token tuples from created guests instead.
            var accounts=new List<Guid>();var bearers=new List<string>();
            for(int i=0;i<5;i++)
            {var guest=await auth.CreateGuestAsync(ct);accounts.Add(guest.AccountId);bearers.Add(guest.AccessToken);}
            var ids=accounts.ToArray();
            Guid choosing=Seed(db,ids,"free",0,true),released=Seed(db,ids,"free",-45,true),active=Seed(db,ids,"free",0,false),
                ranked=Seed(db,ids,"ranked",0,false),closed=Seed(db,ids,"free",-180,true);
            InsertChoice(db,released,0,"gg");InsertChoice(db,released,1,"thanks");
            async Task<(int Code,ResultReactionView? View)> Send(Guid match,HttpMethod method,int who,string suffix="",object? body=null)
            {
                using var req=new HttpRequestMessage(method,Path(match)+suffix);
                if(who>=0)req.Headers.Authorization=new("Bearer",bearers[who]);
                if(body!=null)req.Content=JsonContent.Create(body);
                using var result=await http.SendAsync(req,ct);
                assert(result.Headers.CacheControl?.NoStore==true,"result reaction HTTP responses no-store");
                if(result.StatusCode!=System.Net.HttpStatusCode.OK)return ((int)result.StatusCode,null);
                string raw=await result.Content.ReadAsStringAsync(ct);
                assert(RealtimeEnvelope.TryResultReactionJson(raw),"exact authenticated reaction wire before Unity parser");
                foreach(string field in new[]{"ownSeat","phase","canChoose","remainingMilliseconds"})
                {
                    var altered=System.Text.Json.Nodes.JsonNode.Parse(raw)!.AsObject();
                    altered.Remove(field);
                    assert(!RealtimeEnvelope.TryResultReactionJson(altered.ToJsonString()),"missing reaction "+field+" must not become default");
                }
                var duplicate=System.Text.Json.Nodes.JsonNode.Parse(raw)!.AsObject();
                duplicate["OwnSeat"]=0;
                assert(!RealtimeEnvelope.TryResultReactionJson(duplicate.ToJsonString()),"ambiguous reaction seat rejected");
                return ((int)result.StatusCode,JsonUtility.FromJson<ResultReactionView>(raw));
            }
            int done=(int)GamePhase.Finished;
            assert(ResultReactionPanelPolicy.FinishedFree("free",done,done,false)&&
                !ResultReactionPanelPolicy.FinishedFree("ranked",done,done,false)&&
                !ResultReactionPanelPolicy.FinishedFree("free",done,done,true)&&
                !ResultReactionPanelPolicy.FinishedFree("free",0,0,false),"S09-W03-T03 active decision, wait and ranked never render result panel");
            assert((await Send(choosing,HttpMethod.Get,-1)).Code==401&&(await Send(choosing,HttpMethod.Get,4)).Code==404&&
                (await Send(active,HttpMethod.Get,0)).Code==404&&(await Send(ranked,HttpMethod.Get,0)).Code==404,
                "nonmember or live/ranked result route unavailable");
            var first=await Send(choosing,HttpMethod.Get,0);
            assert(first.View?.IsValidFor(0)==true&&first.View.items.Length==0&&ResultReactionPanelPolicy.Choose(first.View,"gg")&&
                !ResultReactionPanelPolicy.Choose(first.View,"custom"),"S09-W03-T03 actual choosing wire accepts controlled presets only");
            assert((await Send(choosing,HttpMethod.Post,0,"/choice",new{presetId="gg"})).Code==204&&
                (await Send(choosing,HttpMethod.Post,0,"/choice",new{presetId="thanks"})).Code==409,"immutable real HTTP reaction");
            var peer=await Send(choosing,HttpMethod.Get,1);
            assert(peer.View?.IsValidFor(1)==true&&peer.View.items.Length==0&&string.IsNullOrEmpty(peer.View.ownChoice),"peer choice not exposed before release");
            var visible=await Send(released,HttpMethod.Get,0);
            assert(visible.View?.IsValidFor(0)==true&&ResultReactionPanelPolicy.Mute(visible.View,1)&&
                ResultReactionPanelPolicy.Report(visible.View,1,"harassment")&&!ResultReactionPanelPolicy.Report(visible.View,0,"harassment"),
                "S09-W03-T03 actual released wire enables only visible peer mute/report");
            assert((await Send(released,HttpMethod.Put,0,"/mutes/1",new{muted=true})).Code==204,"authenticated private mute");
            var muted=await Send(released,HttpMethod.Get,0);
            assert(muted.View?.IsValidFor(0)==true&&muted.View.mutedSeats.SequenceEqual(new[]{1})&&
                !ResultReactionPanelPolicy.Report(muted.View,1,"harassment")&&ResultReactionPanelPolicy.Mute(muted.View,1),
                "muted peer is hidden; unmute remains accessible");
            assert((await Send(released,HttpMethod.Put,0,"/mutes/1",new{muted=false})).Code==204&&
                (await Send(released,HttpMethod.Get,0)).Code==200&&
                (await Send(released,HttpMethod.Post,0,"/reports/1",new{reason="harassment"})).Code==204,
                "authenticated released report");
            var reported=await Send(released,HttpMethod.Get,0);var other=await Send(released,HttpMethod.Get,1);
            assert(reported.View?.IsValidFor(0)==true&&reported.View.reportedSeats.SequenceEqual(new[]{1})&&
                !ResultReactionPanelPolicy.Report(reported.View,1,"harassment")&&other.View?.reportedSeats.Length==0,"report receipt private and not repeated");
            var expired=await Send(closed,HttpMethod.Get,0);
            assert(expired.View?.IsValidFor(0)==true&&expired.View.phase==ResultReactionView.Closed&&
                !ResultReactionPanelPolicy.Choose(expired.View,"gg")&&!ResultReactionPanelPolicy.Mute(expired.View,1),
                "expired result view has no mutation buttons");
            var window=new ReactionWindowFence();
            var choosingWindow=new ResultReactionView{phase=ResultReactionView.Choosing,remainingMilliseconds=1000};
            var releasedWindow=new ResultReactionView{phase=ResultReactionView.Released,remainingMilliseconds=5000};
            var closedWindow=new ResultReactionView{phase=ResultReactionView.Closed,remainingMilliseconds=0};
            assert(window.Accept(choosingWindow,10,10.2)&&window.Visible(ResultReactionView.Choosing,10.9)&&
                !window.Visible(ResultReactionView.Choosing,11),"exclusive conservative reaction deadline");
            assert(window.Accept(choosingWindow,11,11.1)&&window.Deadline==11&&
                !window.Visible(ResultReactionView.Choosing,11.1),"repeat GET cannot revive same expired phase");
            assert(window.Accept(releasedWindow,11.2,11.3)&&window.Visible(ResultReactionView.Released,11.3)&&
                !window.Accept(choosingWindow,11.4,11.5),"forward-only phases");
            assert(window.Accept(closedWindow,12,12.1)&&window.Visible(ResultReactionView.Closed,12.1)&&
                !window.Accept(releasedWindow,12.2,12.3),"closed phase cannot reopen");
            assert(!window.Visible(ResultReactionView.Closed,11)&&!window.Visible(ResultReactionView.Closed,13),
                "clock rollback latches reaction window closed");
            window.Reset();
            assert(!window.Accept(choosingWindow,2,1)&&window.Accept(choosingWindow,2,2)&&
                !window.Visible(ResultReactionView.Choosing,double.NaN)&&!window.Visible(ResultReactionView.Choosing,2.1),
                "invalid send times and nonfinite monotonic clock fail closed");
            Console.WriteLine("PASS: S09-W03-T03 conservative reaction window, phase regression and clock rollback fence");
            Console.WriteLine("PASS: S09-W03-T03 authenticated terminal reaction wire requires complete seat, phase, timer and choice fields");
            Console.WriteLine("PASS: S09-W03-T03 actual authenticated reaction HTTP -> Unity result wire and isolated controls, no active decision overlay");
        }
        finally{await host.StopAsync();}
    }
    private static Guid Seed(NpgsqlConnection db,Guid[] accounts,string mode,int offset,bool window)
    {
        var m=Guid.NewGuid();
        // Use one DB timestamp to preserve exact interval equality.
        Exec(db,"""
            INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at,ended_at,audit_sequence)
            VALUES(@m,'fixture',@mode,statement_timestamp()-interval '20 minutes',
                   CASE WHEN @terminal THEN statement_timestamp()+(@offset*interval '1 second') ELSE NULL END,1)
            """,("m",m),("mode",mode),("offset",offset),("terminal",window));
        for(short seat=0;seat<4;seat++)
            Exec(db,"INSERT INTO match_participants(match_id,account_id,seat) VALUES(@m,@a,@s)",
                ("m",m),("a",accounts[seat]),("s",seat));
        Exec(db,"""
            INSERT INTO match_events_v1(match_id,sequence,action_id,actor_seat,ruleset_version,happened_at,state_version,kind)
            SELECT id,1,@action,-1,'fixture',coalesce(ended_at,started_at),1,@kind FROM recorded_matches WHERE id=@m
            """,("m",m),("action",Guid.NewGuid()),("kind",window?"round-closed":"fixture-active"));
        if(!window)return m;
        Exec(db,"""
            INSERT INTO table_reaction_windows_v1(match_id,terminal_sequence,terminal_at,release_at,expires_at,policy_revision)
            SELECT match_id,sequence,happened_at,happened_at+interval '30 seconds',happened_at+interval '150 seconds',
                   'table-reaction-postmatch-v1' FROM match_events_v1 WHERE match_id=@m
            """,("m",m));
        for(short seat=0;seat<4;seat++)
            Exec(db,"INSERT INTO table_reaction_seats_v1(match_id,seat,account_id,may_send) VALUES(@m,@s,@a,@send)",
                ("m",m),("s",seat),("a",accounts[seat]),("send",seat!=3));
        return m;
    }
    private static void InsertChoice(NpgsqlConnection db,Guid match,short seat,string id)=>
        Exec(db,"INSERT INTO table_reaction_choices_v1(match_id,sender_seat,preset_id) VALUES(@m,@s,@id)",
            ("m",match),("s",seat),("id",id));
    private static void Exec(NpgsqlConnection db,string sql,params (string Name,object Value)[] args)
    {
        using var cmd=new NpgsqlCommand(sql,db);
        foreach(var (name,value) in args)cmd.Parameters.AddWithValue(name,value);
        cmd.ExecuteNonQuery();
    }
}

