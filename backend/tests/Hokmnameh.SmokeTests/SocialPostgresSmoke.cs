using Hokmnameh.Api;
using Npgsql;

internal static class SocialPostgresSmoke
{
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var config=new NpgsqlConnectionStringBuilder(cs);
        if(config.Database!="hokmnameh_ci"||config.Host is not ("localhost" or "127.0.0.1"))return;
        using var c=new NpgsqlConnection(cs);c.Open();
        async Task Exec(string sql,params (string Name,object Value)[] p)
        {using var cmd=new NpgsqlCommand(sql,c);foreach(var x in p)cmd.Parameters.AddWithValue(x.Name,x.Value);await cmd.ExecuteNonQueryAsync();}
        var accounts=Enumerable.Range(0,4).Select(_=>Guid.NewGuid()).ToArray();
        foreach(var a in accounts)
        {
            await Exec("INSERT INTO accounts(id) VALUES(@id)",("id",a));
            var nickname="Test"+a.ToString("N")[..12];
            await Exec("INSERT INTO profiles(account_id,nickname,nickname_normalized) VALUES(@a,@n,@n)",("a",a),("n",nickname));
        }
        var one=accounts[0];var two=accounts[1];var stranger=accounts[2];
        var profiles=new SocialProfileStore(cs);var clubs=new SocialClubStore(cs);var ct=CancellationToken.None;
        var settings=await Task.WhenAll(accounts.Select(a=>profiles.EnsureOwnSettingsAsync(a,ct)));
        assert(settings.All(s=>s is not null&&s.Privacy.Visibility==SocialVisibility.Private&&!s.Privacy.AllowFriendRequests)&&
            settings.Select(x=>x!.PublicProfileId).Distinct().Count()==4,"private by default; public aliases distinct");
        var alias=settings[1]!.PublicProfileId;
        assert(await profiles.ReadVisibleProfileAsync(one,alias,ct)==null&&await profiles.ReadVisibleProfileAsync(two,alias,ct)!=null&&
            await profiles.ApplyFriendActionAsync(one,two,0,SocialFriendAction.Request,ct)==SocialFriendStatus.Unavailable,
            "private profile and nonconsenting requests unavailable");
        var privacy=await profiles.ChangePrivacyAsync(two,1,SocialVisibility.FriendsOnly,true,false,SocialRegionDisclosure.None,ct);
        assert(privacy?.Privacy.Version==2&&await profiles.ChangePrivacyAsync(two,1,SocialVisibility.Public,true,true,SocialRegionDisclosure.City,ct)==null,
            "privacy version rejects stale device");
        var requests=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>profiles.ApplyFriendActionAsync(one,two,0,SocialFriendAction.Request,ct)));
        assert(requests.Count(x=>x==SocialFriendStatus.Proposed)==1&&requests.Count(x=>x==SocialFriendStatus.StaleVersion)==3,"concurrent friend request once");
        assert(await profiles.ApplyFriendActionAsync(one,two,1,SocialFriendAction.Accept,ct)==SocialFriendStatus.Unavailable&&
            await profiles.ApplyFriendActionAsync(two,one,1,SocialFriendAction.Accept,ct)==SocialFriendStatus.Proposed&&
            (await profiles.ReadVisibleProfileAsync(one,alias,ct))?.PublicProfileId==alias&&await profiles.ReadVisibleProfileAsync(stranger,alias,ct)==null,
            "recipient consent unlocks friends-only, not unrelated account");
        assert(await profiles.ApplyFriendActionAsync(two,one,2,SocialFriendAction.Block,ct)==SocialFriendStatus.Proposed&&
            await profiles.ReadVisibleProfileAsync(one,alias,ct)==null&&
            await profiles.ApplyFriendActionAsync(one,two,3,SocialFriendAction.Request,ct)==SocialFriendStatus.Unavailable,
            "block clears connection and visibility");
        assert(await profiles.ApplyFriendActionAsync(two,one,3,SocialFriendAction.Unblock,ct)==SocialFriendStatus.Proposed&&
            await profiles.ReadVisibleProfileAsync(one,alias,ct)==null,"unblock does not restore old consent");
        assert(await profiles.ApplyFriendActionAsync(one,two,4,SocialFriendAction.Request,ct)==SocialFriendStatus.Proposed&&
            await profiles.ApplyFriendActionAsync(two,one,5,SocialFriendAction.Accept,ct)==SocialFriendStatus.Proposed&&
            await profiles.ApplyFriendActionAsync(one,two,6,SocialFriendAction.Remove,ct)==SocialFriendStatus.Proposed&&
            await profiles.ReadVisibleProfileAsync(one,alias,ct)==null,"new consent and remove connection");
        var club=Guid.NewGuid();
        assert(await clubs.CreateAsync(one,club,"Fixture Club",false,ct)==null,"club creation requires approval");
        var created=await clubs.CreateAsync(one,club,"Fixture Club",true,ct);
        assert(created?.Club.Members[one].Role==SocialClubRole.Leader,"club creation one leader");
        var invite=Guid.NewGuid();var expiry=DateTimeOffset.UtcNow.AddMinutes(10);
        var invited=await clubs.ApplyAsync(club,one,1,SocialClubAction.Invite,two,invite,expiry,true,ct);
        assert(invited?.Club.Version==2&&await clubs.ApplyAsync(club,stranger,2,SocialClubAction.Accept,stranger,invite,null,true,ct)==null,
            "explicit invite, foreign acceptance refused");
        var joined=await clubs.ApplyAsync(club,two,2,SocialClubAction.Accept,two,invite,null,true,ct);
        assert(joined is not null&&joined.Club.Members[two].Role==SocialClubRole.Member&&joined.Club.Version==3,"member explicitly accepts invitation");
        assert(await clubs.ApplyAsync(club,two,3,SocialClubAction.Transfer,one,Guid.Empty,null,true,ct)==null,"nonleader cannot transfer leadership");
        var transfer=await clubs.ApplyAsync(club,one,3,SocialClubAction.Transfer,two,Guid.Empty,null,true,ct);
        assert(transfer is not null&&transfer.Club.Members[two].Role==SocialClubRole.Leader&&transfer.Club.Members[one].Role==SocialClubRole.Member&&
            await clubs.ApplyAsync(club,one,3,SocialClubAction.Transfer,two,Guid.Empty,null,true,ct)==null,"leader transition is versioned and unique");
        var start=DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).AddMilliseconds(1);
        // The disposable fixture's result follows the membership audit.
        await Task.Delay(20);
        var end=DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var season=RankedSeasonPolicy.WindowContaining(start);
        const string ratingPolicy="synthetic-club-rating-v1";
        await Exec("INSERT INTO ranked_rating_seasons_v1(season_id,starts_at,ends_before,policy_version) VALUES(@s,@start,@end,@p) ON CONFLICT DO NOTHING",
            ("s",season.Id),("start",season.StartsAt),("end",season.EndsBefore),("p",ratingPolicy));
        foreach(var a in accounts)await Exec("INSERT INTO ranked_rating_ladders_v1(season_id,account_id,cups) VALUES(@s,@a,100)",("s",season.Id),("a",a));
        async Task<Guid> Match(string mode)
        {
            var m=Guid.NewGuid();await Exec("""
                INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at,ended_at,winning_team,audit_checksum)
                VALUES(@m,'iranian-hokm-classic-v1',@mode,@start,@end,0,'synthetic-club')
                """,("m",m),("mode",mode),("start",start),("end",end));
            for(short s=0;s<4;s++)await Exec("INSERT INTO match_participants(match_id,account_id,seat) VALUES(@m,@a,@s)",("m",m),("a",accounts[s]),("s",s));
            return m;
        }
        var match=await Match("ranked");var result=Guid.NewGuid();
        var scoring=new SocialClubScore(club,two,match,result,joined!.Audit.EventId,season.Id,"synthetic-club-score-v1",start,end,10);
        assert(await clubs.RecordScoreAsync(scoring,season,true,ct)==SocialClubScoreDecision.Conflict,"approval flag alone not a settled result");
        var rating=new PostgresRankedRatingStore(cs);
        var receipt=RankedRatingReceipt.FromAdjudicatedMatch(match,result,season,ratingPolicy,
            accounts.Select(a=>new RankedRatingChange(a,100,110)).ToArray());
        // An earlier isolated fixture may use the real calendar quarter with a different policy; the CI DB has no active season by default.
        assert(await rating.ApplyAsync(receipt)==RankedRatingWriteDecision.InsertWholeBatch,"settled ranked fixture result");
        var scores=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>clubs.RecordScoreAsync(scoring,season,true,ct)));
        assert(scores.Count(x=>x==SocialClubScoreDecision.Append)==1&&scores.Count(x=>x==SocialClubScoreDecision.Replay)==3,
            "four concurrent club scores append one settled contribution");
        assert(await clubs.RecordScoreAsync(scoring with {ResultId=Guid.NewGuid()},season,true,ct)==SocialClubScoreDecision.Conflict&&
            await clubs.RecordScoreAsync(scoring with {MatchId=await Match("free")},season,true,ct)==SocialClubScoreDecision.Conflict,
            "changed result or free match cannot score");
        var priorSeason=RankedSeasonPolicy.WindowContaining(season.StartsAt.AddSeconds(-1));
        var close=Guid.NewGuid();
        assert(await clubs.CloseSeasonAsync(club,season,close,true,ct)==null&&await clubs.CloseSeasonAsync(club,priorSeason,close,false,ct)==null,
            "current quarter or unapproved closure refused");
        var closed=await clubs.CloseSeasonAsync(club,priorSeason,close,true,ct);
        assert(closed is {Points:0,Contributions:0}&&await clubs.CloseSeasonAsync(club,priorSeason,close,true,ct)==closed&&
            await clubs.CloseSeasonAsync(club,priorSeason,Guid.NewGuid(),true,ct)==null,"empty past quarter audited close is immutable and idempotent");
        using var query=new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM social_club_scores_v1 WHERE club_id=@c),
                   (SELECT count(*) FROM social_club_members_v1 WHERE club_id=@c AND role=1),
                   (SELECT count(*) FROM social_club_audit_v1 WHERE club_id=@c),
                   (SELECT count(*) FROM social_friend_events_v1 WHERE actor_id=@a OR actor_id=@b)
            """,c);
        query.Parameters.AddWithValue("c",club);query.Parameters.AddWithValue("a",one);query.Parameters.AddWithValue("b",two);
        using var row=query.ExecuteReader();assert(row.Read()&&row.GetInt64(0)==1&&row.GetInt64(1)==1&&row.GetInt64(2)==4&&row.GetInt64(3)==7,
            "social membership and score events reconcile exactly");
        await SocialProfileHttpSmoke.RunAsync(cs,assert);
        await SocialClubHttpSmoke.RunAsync(cs,assert);
    }
}
