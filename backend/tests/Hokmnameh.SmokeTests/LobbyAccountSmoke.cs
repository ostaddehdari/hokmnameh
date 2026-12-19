using System.Text.Json;
using Hokmnameh.Unity;

internal static class LobbyAccountSmoke
{
    internal static void Run(Action<bool,string> assert)
    {
        string Visual(string s)=>LegacyPersianVisual.TryShape(s,out var result)?result:"INVALID";
        assert(Visual("علی")=="\ufbfd\ufee0\ufecb"&&Visual("سلام")=="\ufee1\ufefc\ufeb3"&&
            Visual("علی ۱۲۳")=="۱۲۳ \ufbfd\ufee0\ufecb"&&Visual("Ali علی")=="Ali \ufbfd\ufee0\ufecb",
            "legacy Persian visual shaping preserves connected glyphs, lam-alef and digit order");
        assert(Visual("علی ABC 123")=="ABC 123 \ufbfd\ufee0\ufecb"&&Visual("علی\u200cعلی")==
            "\ufbfd\ufee0\ufecb\ufbfd\ufee0\ufecb"&&Visual("۱۲۳ / ۴۵")=="۱۲۳ / ۴۵"&&Visual("۳۳٫۳٪")=="۳۳٫۳٪",
            "legacy Persian visual directional runs and ZWNJ");
        assert(new[]{"علی\u202e","عَلی","علی!","علی123","\u200cعلی","علی\u200dعلی","علی  تهران","<علی>","علی🙂"}
            .All(s=>!LegacyPersianVisual.TryShape(s,out _))&&LegacyPersianVisual.NeedsFont("۱۲۳")&&
            !LegacyPersianVisual.NeedsFont("abc"),"legacy Persian visual rejects unsupported or ambiguous grammar");
        Console.WriteLine("PASS: bounded legacy Persian visual shaping (headless; font rendering not tested)");
        var actor=Guid.NewGuid();
        var sample=new LobbyAccountSample{schemaVersion=1,accountId=actor.ToString("D"),serverTime=DateTimeOffset.UtcNow.ToString("O"),
            nickname="Fixture",avatarId="avatar-03",avatarVersion=2,level=4,hasReputation=true,reputation=0,reputationVersion=1,
            hasCups=true,cups=42,leagueId="bronze",leagueVersion=2,hasCoins=true,coins=0,hasDiamonds=true,diamonds=long.MaxValue};
        var unknown=LobbyPresentationPolicy.UnknownValue;
        assert(sample.ValidFor(actor)&&!sample.ValidFor(Guid.NewGuid())&&
            LobbyAccountPresentation.Metrics(null,false).All(x=>x==unknown),"lobby unknown values and own identity");
        assert(LobbyAccountPresentation.Metrics(sample,false).SequenceEqual(new[]{"42","bronze","0","9223372036854775807",unknown})&&
            LobbyAccountPresentation.Metrics(sample,true).SequenceEqual(new[]{"۴۲","bronze","۰","۹۲۲۳۳۷۲۰۳۶۸۵۴۷۷۵۸۰۷",unknown}),
            "lobby known zero, independent currencies, Persian digits and unknown missions");
        assert(LobbyAccountPresentation.Avatar(sample)==3&&LobbyAccountPresentation.Level(sample,true)=="۴"&&
            LobbyAccountPresentation.Trust(sample,false)=="0","independent avatar, level, true zero reputation");
        sample.avatarId="avatar-99";sample.leagueId="<invalid>";
        assert(LobbyAccountPresentation.Avatar(sample)==0&&LobbyAccountPresentation.Metrics(sample,false)[1]==unknown,
            "invalid avatar or badge cannot become another profile's default or markup");
        sample.avatarId="avatar-03";sample.leagueId="bronze";
        sample.nickname="بازیکن\u200cایرانی";
        assert(LobbyAccountPresentation.Nickname(sample)==sample.nickname,"Persian joiner stays intact");
        sample.nickname="نام\u202eوارونه";
        assert(LobbyAccountPresentation.Nickname(sample)==unknown&&LobbyAccountPresentation.Metrics(sample,false)[0]=="42"&&sample.ValidFor(actor),
            "unsafe nickname is masked without withholding unrelated verified metrics");
        sample.nickname="Fixture";
        sample.lucky=new(){hasCycle=true,charged=2,required=3,hasPool=true,capacity=10,remaining=0,
            kind="card-back",cosmeticId="fixture-back",closesAt=DateTimeOffset.UtcNow.AddHours(4).ToString("O"),
            rule="eligible-capacity-no-draw",rewardHours=24};
        assert(LobbyLuckyPresentation.Lines(sample,true).SequenceEqual(new[]{"Charge: ۲ / ۳","card-back / fixture-back · ۲۴ h","Pool: ۰ / ۱۰ · no draw"}),
            "lucky exhausted pool is displayed as true zero, not chance or entitlement");
        sample.lucky.remaining=11;
        assert(LobbyLuckyPresentation.Lines(sample,false)[0]=="Charge: —","invalid pool fails closed");
        sample.lucky=null;
        var tracker=new LobbyAccountTracker();int first=tracker.Begin(actor,100);
        assert(tracker.Accept(first,sample,100.2)&&tracker.Current(129.9)==sample&&tracker.Current(130.1)==null,
            "lobby snapshot expires from request time");
        int second=tracker.Begin(actor,131);
        assert(!tracker.Accept(first,sample,132)&&!tracker.Accept(second,sample,144),
            "superseded and slow responses cannot restore snapshot");
        int third=tracker.Begin(Guid.NewGuid(),145);
        assert(!tracker.Accept(third,sample,145.1),"actor switch fences prior snapshot");
        tracker.Reset();assert(tracker.Current(145.1)==null,"hidden UI clears private values");
        var local=new OnlineClient("http://127.0.0.1:5081/hokmnameh",actor);
        LobbyAccountSample? returned=null;bool open=true;
        assert(local.ReadLobbyAccountSnapshot(s=>returned=s,()=>open)&&local.Sent.Count==1&&
            local.Sent[0].Method=="GET"&&local.Sent[0].Path=="/api/v1/lobby/me"&&local.Sent[0].Body==null,
            "remembered-session reader issues own GET only");
        var response=JsonSerializer.Serialize(sample,new JsonSerializerOptions{IncludeFields=true});
        local.Sent[0].Reply(response);assert(returned?.accountId==sample.accountId,"runtime JsonUtility glue reads real DTO");
        returned=null;open=false;local.Sent[0].Reply(response);
        assert(returned==null,"hidden lobby fences late callback");
        open=true;local.SwitchForFixture(Guid.NewGuid());local.Sent[0].Reply(response);
        assert(returned==null,"bearer change fences late callback");
        var remote=new OnlineClient("https://example.invalid/hokmnameh",actor);
        assert(!remote.ReadLobbyAccountSnapshot(_=>{},()=>true)&&remote.Sent.Count==0,
            "pilot client makes no remote snapshot request");
        Console.WriteLine("PASS: lobby metric and profile projection, exact GET, stale and identity fences (headless)");
    }
}
