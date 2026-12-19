using Hokmnameh.Api;
using Hokmnameh.Unity;

internal static class SocialLeaderboardSmoke
{
    internal static void Run(Action<bool,string> assert)
    {
        for(int mask=0;mask<64;mask++)
        {
            bool B(int bit)=>(mask&(1<<bit))!=0;
            assert(Hokmnameh.Unity.LobbyPresentationPolicy.CanInvokeSocialControl(B(0),B(1),B(2),B(3),B(4),B(5))==(mask==63),
                "social control exact render scope, query, data and enabled state "+mask);
        }
        Console.WriteLine("PASS: S09-W01-T03 social input exact render fence (64 cases)");
        var translations=new Dictionary<string,string>{{"Blocked","مسدود"},{"Friends","دوستان"},{"Rank","رتبه"}};
        foreach(var label in translations.Keys)
        {
            assert(LobbyPresentationPolicy.ResolveUiLabel(label,true,false,translations)==translations[label]&&
                LobbyPresentationPolicy.ResolveUiLabel(label,true,true,translations)==label&&
                LobbyPresentationPolicy.ResolveUiLabel(label,false,false,translations)==label,
                "fixed UI labels can translate but colliding public names/season identifiers remain literal: "+label);
        }
        assert(LobbyPresentationPolicy.ResolveUiLabel("نام باشگاه",true,true,translations)=="نام باشگاه"&&
            LobbyPresentationPolicy.ResolveUiLabel("Unknown",true,false,translations)=="Unknown"&&
            LobbyPresentationPolicy.CanUseUiLabelAtlas(true,false)&&!LobbyPresentationPolicy.CanUseUiLabelAtlas(true,true)&&
            !LobbyPresentationPolicy.CanUseUiLabelAtlas(false,false),"visual atlas and spoken label source separation");
        Console.WriteLine("PASS: S09-W01-T03/S09-W03-T03 dynamic public identity remains literal; fixed atlas label separation; synthetic");
        var season=RankedSeasonPolicy.WindowContaining(new DateTimeOffset(2030,4,1,0,0,0,TimeSpan.Zero));
        var viewer=Guid.NewGuid();
        var profileRegion=new SocialRegionPath("fixture-country","fixture-province","fixture-city");
        SocialLeaderboardCandidate Candidate(string name,SocialVisibility visibility,bool optIn,SocialRegionDisclosure disclosure,
            int cups,int played,int wins,SocialRegionPath region,bool block=false)
        {
            var account=Guid.NewGuid();
            var pair=SocialFriendPair.Empty(viewer,account);
            if(block)pair=pair.Apply(account,viewer,0,SocialFriendAction.Block,season.StartsAt).Pair!;
            var privacy=new SocialPrivacy(account,visibility,false,optIn,disclosure,1);
            return new(new(privacy,Guid.NewGuid(),name,"avatar-01",region),pair,new(account,season.Id,cups,played,wins));
        }
        var a=Candidate("FixtureA",SocialVisibility.Public,true,SocialRegionDisclosure.City,100,4,3,profileRegion);
        var b=Candidate("FixtureB",SocialVisibility.Public,true,SocialRegionDisclosure.Province,150,3,2,profileRegion);
        var c=Candidate("FixtureC",SocialVisibility.Public,true,SocialRegionDisclosure.Country,200,0,0,profileRegion);
        var hidden=Candidate("FixtureHidden",SocialVisibility.Private,false,SocialRegionDisclosure.City,999,1,1,profileRegion);
        var blocked=Candidate("FixtureBlocked",SocialVisibility.Public,true,SocialRegionDisclosure.City,999,1,1,profileRegion,true);
        var optOut=Candidate("FixtureOptOut",SocialVisibility.Public,false,SocialRegionDisclosure.City,999,1,1,profileRegion);
        var other=Candidate("FixtureOther",SocialVisibility.Public,true,SocialRegionDisclosure.City,999,1,1,new("other-country","fixture-province","fixture-city"));
        var aTie=Candidate("FixtureTie",SocialVisibility.Public,true,SocialRegionDisclosure.City,100,2,1,profileRegion);
        SocialLeaderboardCandidate[] rows=[a,b,c,hidden,blocked,optOut,other,aTie];
        var country=new SocialLeaderboardFilter(SocialLeaderboardScope.Country,new("fixture-country",null,null));
        var province=new SocialLeaderboardFilter(SocialLeaderboardScope.Province,new("fixture-country","fixture-province",null));
        var city=new SocialLeaderboardFilter(SocialLeaderboardScope.City,profileRegion);
        var countryResult=SocialLeaderboard.Project(viewer,season,country,SocialLeaderboardMetric.Cups,rows)!;
        assert(countryResult.Count==4&&countryResult[0].PublicProfileId==c.Profile.PublicProfileId&&countryResult[0].WinPercent==null&&
            countryResult[2].Rank==3&&countryResult[3].Rank==3,"country board includes only opted-in unblocked matching country, stable tie rank");
        var provinceResult=SocialLeaderboard.Project(viewer,season,province,SocialLeaderboardMetric.Cups,rows)!;
        var cityResult=SocialLeaderboard.Project(viewer,season,city,SocialLeaderboardMetric.WinRate,rows)!;
        assert(provinceResult.Count==3&&cityResult.Count==2&&cityResult[0].PublicProfileId==a.Profile.PublicProfileId&&cityResult[0].WinPercent==75m,
            "scope respects disclosure; city board ordered by authoritative win percentage");
        assert(SocialLeaderboard.Project(viewer,season,country,SocialLeaderboardMetric.Cups,[a,a])==null&&
            SocialLeaderboard.Project(viewer,season,country,SocialLeaderboardMetric.Cups,[a with {ViewerPair=null}])==null&&
            SocialLeaderboard.Project(viewer,season,country,SocialLeaderboardMetric.WinRate,[a with {Stats=a.Stats with {SeasonId="wrong"}}])==null,
            "duplicate, missing visibility evidence and wrong season fail closed");
        var leading=cityResult[0];
        var fa=SocialLeaderboardPresentation.ForRow(true,leading.Rank,leading.Cups,leading.Wins,leading.Played,leading.WinPercent,true);
        var en=SocialLeaderboardPresentation.ForRow(true,leading.Rank,leading.Cups,leading.Wins,leading.Played,leading.WinPercent,false);
        var unknown=SocialLeaderboardPresentation.ForRow(false,1,100,3,4,75m,true);
        assert(fa.WinRate=="۷۵٫۰٪"&&en.WinRate=="75.0%"&&unknown.Rank=="—"&&unknown.WinRate=="—",
            "bilingual presentation displays current verified numbers and unknown does not mean zero");
        assert(SocialLeaderboardPresentation.ScopeLabel(SocialLeaderboardPresentation.Scope.Country,true)=="کشور"&&
            SocialLeaderboardPresentation.ScopeLabel(SocialLeaderboardPresentation.Scope.Province,true)=="استان"&&
            SocialLeaderboardPresentation.ScopeLabel(SocialLeaderboardPresentation.Scope.City,true)=="شهر","clear geographic filter labels");
    }
}
