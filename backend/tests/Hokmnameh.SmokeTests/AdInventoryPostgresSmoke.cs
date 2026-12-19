using System.Security.Cryptography;
using Hokmnameh.Api;
using Npgsql;

internal static class AdInventoryPostgresSmoke
{
    private sealed class Clock(DateTimeOffset now):TimeProvider
    {public DateTimeOffset Current=now;public override DateTimeOffset GetUtcNow()=>Current;}
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        // Exact local Unity guard, with no advertiser/creative/receipt or physical-device claim.
        var lease=new Hokmnameh.Unity.InlineAdVisualLease();
        var home=Hokmnameh.Unity.InlineAdVisualLease.Surface.Lobby;
        var results=Hokmnameh.Unity.InlineAdVisualLease.Surface.CompletedResults;
        assert(!lease.Present(home,null,10,0),"S10-W01-T03 local banner defaults off without navigation");
        lease.Observe(home,null,true,false,1);
        assert(lease.Present(home,null,10,1)&&lease.Visible(1.1),"S10-W01-T03 local approved surface fresh display");
        lease.Observe(home,null,true,false,1.2);
        assert(lease.Visible(1.3)&&!lease.Visible(1.5),"S10-W01-T03 stale frame clears local banner");
        lease.Observe(home,null,true,false,1.6);
        assert(!lease.Visible(1.6),"S10-W01-T03 missed observation cannot resume banner");
        assert(lease.Present(home,null,1,1.6),"S10-W01-T03 explicit fresh presentation");
        lease.Observe(home,null,true,true,1.7);
        assert(!lease.Visible(1.7)&&!lease.Present(home,null,1,1.7),"S10-W01-T03 blocking overlay denies banner");
        var fixtureMatch=Guid.NewGuid();
        lease.Observe(results,fixtureMatch,true,false,2);
        assert(!lease.Present(results,Guid.NewGuid(),1,2)&&lease.Present(results,fixtureMatch,1,2),"S10-W01-T03 exact completed result identity");
        lease.Observe(results,fixtureMatch,false,false,2.1);
        assert(!lease.Visible(2.1),"S10-W01-T03 loss of focus clears banner");
        lease.Observe(results,fixtureMatch,true,false,3);
        assert(!lease.Present(results,fixtureMatch,double.NaN,3)&&lease.Present(results,fixtureMatch,.1,3)&&!lease.Visible(3.11),"S10-W01-T03 finite monotonic expiry");
        // Exact home-route async response fence with synthetic routeSession epochs.
        var route=new Hokmnameh.Unity.LobbyInlineAdRoute();
        Guid routeSession=Guid.NewGuid(),routeOtherSession=Guid.NewGuid();
        assert(route.Observe(Guid.Empty,true,false,1)==Guid.Empty,"anonymous home cannot capture banner");
        var epoch=route.Observe(routeSession,true,false,2);
        assert(epoch!=Guid.Empty&&route.Observe(routeSession,true,false,2.1)==epoch&&route.Allows(epoch,2.2),"fresh exact home route accepts only captured epoch");
        assert(!route.Allows(Guid.NewGuid(),2.2)&&!route.Allows(epoch,2.4),"wrong/stalled response rejected");
        var resumed=route.Observe(routeSession,true,false,2.5);
        assert(resumed!=epoch&&!route.Allows(epoch,2.5),"frame gap rotates route");
        var fa=route.Observe(routeSession,true,true,2.6);
        assert(fa!=resumed&&!route.Allows(resumed,2.6),"language rebuild rotates route");
        var changed=route.Observe(routeOtherSession,true,true,2.7);
        assert(changed!=fa&&!route.Allows(fa,2.7),"changed account routeSession rotates route");
        assert(route.Observe(routeOtherSession,false,true,2.8)==Guid.Empty&&!route.Allows(changed,2.8),"modal or unsafe navigation denies pending response");
        var back=route.Observe(routeOtherSession,true,true,2.9);
        assert(back!=changed&&!route.Allows(changed,2.9),"return home requires new capture");
        assert(route.Observe(routeOtherSession,true,true,2.8)==Guid.Empty,"clock rollback clears route");
        route.Reset();assert(route.Capture(3)==Guid.Empty,"synchronous hide clears navigation");
        route.Observe(routeSession,true,false,4);
        var firstTicket=route.Issue(4,true);
        var secondTicket=route.Issue(4.01,true);
        assert(firstTicket!=Guid.Empty&&secondTicket!=Guid.Empty&&firstTicket!=secondTicket&&
            !route.TryConsume(firstTicket,4.02,true)&&route.TryConsume(secondTicket,4.02,true)&&
            !route.TryConsume(secondTicket,4.03,true),"same-route late and duplicate creative replies denied");
        var oldTicket=route.Issue(4.04,true);
        route.Observe(routeSession,true,true,4.05);
        assert(!route.TryConsume(oldTicket,4.05,true),"route rotation discards delivery ticket");
        var expiredTicket=route.Issue(4.06,true);
        assert(!route.TryConsume(expiredTicket,4.31,true)&&!route.TryConsume(expiredTicket,4.07,true),
            "expired delivery ticket consumed even upon refusal");
        route.Observe(routeSession,true,true,4.4);
        var hiddenTicket=route.Issue(4.41,true);route.Reset();
        assert(!route.TryConsume(hiddenTicket,4.42,true)&&route.Issue(4.42,true)==Guid.Empty,"hide prevents delivery and new ticket");
        // A safe-area/focus observation can become invalid between frame
        // samples and a request or asynchronous delivery. No ticket survives it.
        route.Observe(routeSession,true,false,5);
        var unsafeDelivery=route.Issue(5,true);
        assert(!route.TryConsume(unsafeDelivery,5.01,false)&&route.Capture(5.02)==Guid.Empty&&
            !route.TryConsume(unsafeDelivery,5.02,true)&&route.Issue(5.02,true)==Guid.Empty,
            "unsafe delivery clears route and cannot be replayed after recovery before next frame");
        route.Observe(routeSession,true,false,5.03);
        var unsafeRequest=route.Issue(5.03,true);
        assert(route.Issue(5.04,false)==Guid.Empty&&!route.TryConsume(unsafeRequest,5.05,true),
            "unsafe off-frame capture also clears earlier pending delivery");
        route.Observe(routeSession,true,false,5.06);
        var restoredTicket=route.Issue(5.06,true);
        assert(restoredTicket!=Guid.Empty&&!route.TryConsume(unsafeDelivery,5.07,true)&&
            route.TryConsume(restoredTicket,5.07,true),"stale response cannot clear a new genuinely safe ticket");
        route.Observe(routeSession,true,false,7);
        var midframeTicket=route.Issue(7.10,true);
        assert(midframeTicket!=Guid.Empty&&!route.TryConsume(midframeTicket,7.05,true)&&
            route.Capture(7.11)==Guid.Empty&&route.Issue(7.12,true)==Guid.Empty,
            "off-frame clock rollback within one fresh navigation frame revokes route and delivery");
        var freshAfterRollback=route.Observe(routeSession,true,false,7.13);
        var freshTicket=route.Issue(7.14,true);
        assert(freshAfterRollback!=Guid.Empty&&freshTicket!=Guid.Empty&&route.TryConsume(freshTicket,7.15,true),
            "fresh safe navigation after clock loss can capture a new one-shot response");
        var staleCaptureTicket=route.Issue(7.16,true);
        assert(staleCaptureTicket!=Guid.Empty&&route.Capture(7.40)==Guid.Empty&&
            !route.TryConsume(staleCaptureTicket,7.17,true)&&route.Issue(7.18,true)==Guid.Empty,
            "stale off-frame capture resets all authority even if later timestamp looks fresh");
        route.Observe(routeSession,true,false,8);
        var frameRewindTicket=route.Issue(8.10,true);
        assert(frameRewindTicket!=Guid.Empty&&route.Observe(routeSession,true,false,8.05)==Guid.Empty&&
            !route.TryConsume(frameRewindTicket,8.11,true),"navigation sample must also follow last off-frame sample");
        route.Observe(routeSession,true,false,9);
        var badClockTicket=route.Issue(9.01,true);
        assert(badClockTicket!=Guid.Empty&&route.Capture(double.NaN)==Guid.Empty&&
            !route.TryConsume(badClockTicket,9.02,true),"invalid off-frame clock revokes pending route");
        Console.WriteLine("PASS: S10-W01-T03 off-frame creative route clock and expiry invalidate tickets; synthetic only");
        assert(Hokmnameh.Unity.LobbyInlineAdRoute.FitsViewport(1000,1000,0,0,400,720)&&
            !Hokmnameh.Unity.LobbyInlineAdRoute.FitsViewport(1000,1000,950,0,500,1000)&&
            !Hokmnameh.Unity.LobbyInlineAdRoute.FitsViewport(1000,1000,0,950,1000,500)&&
            !Hokmnameh.Unity.LobbyInlineAdRoute.FitsViewport(1000,1000,float.NaN,0,1000,1000),
            "reservation is measured against clipped viewport, not misleading raw safe-area width/height");
        Console.WriteLine("PASS: S10-W01-T03 off-frame unsafe request/delivery invalidation and clipped reservation geometry; synthetic only");
        Console.WriteLine("PASS: S10-W01-T03 one-shot newest creative ticket and route invalidation");
        assert(Hokmnameh.Unity.LobbyInlineAdRoute.Fits(144,72)&&
            !Hokmnameh.Unity.LobbyInlineAdRoute.Fits(143,72)&&
            !Hokmnameh.Unity.LobbyInlineAdRoute.Fits(144,double.NaN),"small or invalid reserved geometry fails closed");
        Console.WriteLine("PASS: S10-W01-T03 actual lobby route epoch fence rejects stale account, modal, language, frame-gap and undersized placement");
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var clock=new Clock(now);var store=new AdInventoryStore(cs,clock);
        using var db=new NpgsqlConnection(cs);db.Open();
        var a=Guid.NewGuid();var b=Guid.NewGuid();var s=Guid.NewGuid();var s2=Guid.NewGuid();var sb=Guid.NewGuid();
        foreach(var owner in new[]{a,b})
        {
            Exec(db,"INSERT INTO accounts(id) VALUES(@a)",("a",owner));
            var nickname="ad_"+owner.ToString("N")[..12];
            Exec(db,"INSERT INTO profiles(account_id,nickname,nickname_normalized,level) VALUES(@a,@n,@n,7)",("a",owner),("n",nickname));
        }
        foreach(var (owner,session) in new[]{(a,s),(a,s2),(b,sb)})
        {
            // Random synthetic hash is a fixture DB row, not a usable credential.
            Exec(db,"INSERT INTO auth_sessions(id,account_id,token_hash,expires_at) VALUES(@s,@a,@h,@end)",
                ("s",session),("a",owner),("h",SHA256.HashData(session.ToByteArray())),("end",now.AddHours(2)));
        }
        var facts=new AdTargetingFacts(a,s,"IR",AdDeviceClass.AndroidPhone);
        AdSurfaceObservation Scene(AdTargetingFacts f,AdSurface surface,Guid? match=null)=>
            new(f.AccountId,f.SessionId,match,surface,clock.Current,true,false);
        AdCampaignRevision Campaign(AdSlot slot,bool targeted=false)=>new(new(Guid.NewGuid(),1),"fixture_ad",
            slot,AdFormat.Inline,now.AddMinutes(-1),now.AddMinutes(30),targeted?"IR":null,targeted?5:null,targeted?10:null,
            targeted?AdDeviceClass.AndroidPhone:null,1000,6000);
        AdCampaignApproval Approval(AdCampaignRevision c)=>new(c.Key,Guid.NewGuid(),now);
        var target=Campaign(AdSlot.LobbyBanner,true);var approval=Approval(target);
        assert(store.Publish(target,default)==AdPublicationStatus.Rejected&&
            store.Publish(target,approval)==AdPublicationStatus.Published&&
            store.Publish(target,approval)==AdPublicationStatus.AlreadyPublished&&
            store.Publish(target with {CreativeAssetId="different"},approval)==AdPublicationStatus.Conflict,"approved immutable ad campaign revision");
        assert(store.Issue(target.Key,facts,Scene(facts,AdSurface.Lobby)).Status==AdPlacementStatus.Unavailable,
            "targeted default private even matching region/level/device");
        assert(store.UpdateConsent(a,s,0,true,false,true)&&
            store.Issue(target.Key,facts,Scene(facts,AdSurface.Lobby)).Status==AdPlacementStatus.Unavailable,
            "partial consent cannot use withheld level");
        assert(store.UpdateConsent(a,s,1,true,true,true)&&!store.UpdateConsent(a,s,1,false,false,false),
            "explicit versioned consent and stale update denied");
        assert(store.Issue(target.Key,facts with {CoarseRegion="XX"},Scene(facts,AdSurface.Lobby)).Status==AdPlacementStatus.Unavailable&&
            store.Issue(target.Key,facts with {DeviceClass=AdDeviceClass.Desktop},Scene(facts,AdSurface.Lobby)).Status==AdPlacementStatus.Unavailable,
            "consented but mismatched region/device not selected");
        var lobby=Scene(facts,AdSurface.Lobby);
        foreach(var surface in Enum.GetValues<AdSurface>().Where(v=>v!=AdSurface.Lobby))
            assert(store.Issue(target.Key,facts,Scene(facts,surface)).Status==AdPlacementStatus.Unavailable,
                "lobby campaign unavailable outside exact safe surface");
        assert(store.Issue(target.Key,facts,lobby with {BlockingInteraction=true}).Status==AdPlacementStatus.Unavailable&&
            store.Issue(target.Key,facts,lobby with {Foreground=false}).Status==AdPlacementStatus.Unavailable&&
            store.Issue(target.Key,facts,lobby with {ObservedAt=now.AddSeconds(-6)}).Status==AdPlacementStatus.Unavailable,
            "blocking, background or stale observation does not issue placement");
        var first=store.Issue(target.Key,facts,lobby);
        assert(first is {Status:AdPlacementStatus.Issued,Placement.ConsentRevision:2}&&
            store.Issue(target.Key,facts,lobby).Placement?.PlacementId==first.Placement!.PlacementId,"one scope placement exact reissue");
        AdVerifiedRender Evidence(AdPlacement p,AdSurface surface)=>new(Guid.NewGuid(),p.PlacementId,p.AccountId,p.SessionId,p.MatchId,
            p.Campaign,p.Slot,p.CreativeAssetId,surface,p.IssuedAt,p.IssuedAt.AddSeconds(2),7000,true,true);
        clock.Current=now.AddSeconds(3);
        var old=Evidence(first.Placement!,AdSurface.Lobby);
        assert(store.UpdateConsent(a,s,2,false,false,false)&&store.Record(old)==AdImpressionStatus.Rejected,
            "consent revoked before billing invalidates outstanding targeted placement");
        assert(store.UpdateConsent(a,s,3,true,true,true),"fresh consent revision");
        var renewed=store.Issue(target.Key,facts,Scene(facts,AdSurface.Lobby));
        assert(renewed is {Status:AdPlacementStatus.Issued,Placement.ConsentRevision:4}&&
            renewed.Placement!.PlacementId!=first.Placement!.PlacementId,"stale unbilled placement replaced, not reused");
        clock.Current=now.AddSeconds(6);
        var render=Evidence(renewed.Placement!,AdSurface.Lobby);
        assert(store.Record(render with {ContinuousForeground=false})==AdImpressionStatus.Rejected&&
            store.Record(render with {SafeSurfaceThroughout=false})==AdImpressionStatus.Rejected&&
            store.Record(render with {VisibleUntil=render.VisibleFrom.AddMilliseconds(500)})==AdImpressionStatus.Rejected&&
            store.Record(render with {MinimumVisibleBasisPoints=5999})==AdImpressionStatus.Rejected&&
            store.Record(render with {SessionId=s2})==AdImpressionStatus.Rejected&&
            store.Record(render with {Surface=AdSurface.Turn})==AdImpressionStatus.Rejected,"invalid visibility, interrupted gameplay and wrong session never billed");
        var race=await Task.WhenAll(Task.Run(()=>store.Record(render)),Task.Run(()=>store.Record(render)));
        assert(race.Count(v=>v==AdImpressionStatus.Recorded)==1&&race.Count(v=>v==AdImpressionStatus.Duplicate)==1&&
            store.Record(render with {EvidenceId=Guid.NewGuid()})==AdImpressionStatus.Conflict&&
            store.Issue(target.Key,facts,Scene(facts,AdSurface.Lobby)).Status==AdPlacementStatus.AlreadyBilled,
            "exact concurrent replay one billing receipt and no changed-evidence duplicate");
        var result=Campaign(AdSlot.ResultsBanner);assert(store.Publish(result,Approval(result))==AdPublicationStatus.Published,
            "publish non-targeted result campaign");
        Guid Match(string mode,bool complete)
        {
            var m=Guid.NewGuid();
            Exec(db,"""
                INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at,ended_at,winning_team)
                VALUES(@m,'fixture',@mode,@start,CASE WHEN @complete THEN @end ELSE NULL END,
                  CASE WHEN @complete THEN 0::smallint ELSE NULL END)
                """,("m",m),("mode",mode),("start",now.AddMinutes(-10)),("end",now.AddMinutes(-1)),("complete",complete));
            Exec(db,"INSERT INTO match_participants(match_id,account_id,seat) VALUES(@m,@a,0)",("m",m),("a",a));
            return m;
        }
        var m=Match("free",true);var practice=Match("practice",true);var active=Match("free",false);
        var otherFacts=new AdTargetingFacts(b,sb,null,null);var otherSession=facts with {SessionId=s2,CoarseRegion=null,DeviceClass=null};
        assert(store.Issue(result.Key,otherFacts,Scene(otherFacts,AdSurface.CompletedResults,m)).Status==AdPlacementStatus.ScopeUnavailable&&
            store.Issue(result.Key,facts,Scene(facts,AdSurface.CompletedResults,practice)).Status==AdPlacementStatus.ScopeUnavailable&&
            store.Issue(result.Key,facts,Scene(facts,AdSurface.CompletedResults,active)).Status==AdPlacementStatus.ScopeUnavailable&&
            store.Issue(result.Key,facts,Scene(facts,AdSurface.Turn,m)).Status==AdPlacementStatus.Unavailable,"completed eligible match and roster required");
        var resultPlacement=store.Issue(result.Key,otherSession,Scene(otherSession,AdSurface.CompletedResults,m));
        assert(resultPlacement is {Status:AdPlacementStatus.Issued,Placement.ConsentRevision:0},"untargeted placement does not require profiling");
        clock.Current=now.AddSeconds(9);
        assert(store.Record(Evidence(resultPlacement.Placement!,AdSurface.CompletedResults))==AdImpressionStatus.Recorded&&
            store.Issue(result.Key,facts,Scene(facts,AdSurface.CompletedResults,m)).Status==AdPlacementStatus.AlreadyBilled,
            "match billing scope cannot double count on another session");
        Exec(db,"UPDATE auth_sessions SET revoked_at=@t WHERE id=@s",("t",clock.Current),("s",s2));
        assert(store.Issue(result.Key,otherSession,Scene(otherSession,AdSurface.CompletedResults,m)).Status==AdPlacementStatus.ScopeUnavailable,
            "revoked session unavailable");
        var summary=store.ReadBillingSummary(now,now.AddMinutes(1)).Where(x=>x.Campaign==target.Key||x.Campaign==result.Key).ToArray();
        assert(summary.Length==2&&summary.All(x=>x.ValidImpressions==1),"aggregated synthetic billing receipt counts only, no charge");
        Console.WriteLine("PASS: ad PostgreSQL fixture consent, safe surfaces, valid impression and exact session/match billing scope");
    }
    private static void Exec(NpgsqlConnection db,string sql,params (string Name,object Value)[] args)
    {
        using var cmd=new NpgsqlCommand(sql,db);
        foreach(var (name,value) in args)cmd.Parameters.AddWithValue(name,value);
        cmd.ExecuteNonQuery();
    }
}
