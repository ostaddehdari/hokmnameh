using Hokmnameh.Api;
using Npgsql;

internal static class RankedRecoverySmoke
{
    internal static void Run(Action<bool,string> assert)
    {
        var now=new DateTimeOffset(2030,1,1,0,0,0,TimeSpan.Zero);
        var account=Guid.NewGuid();var id=Guid.NewGuid();
        var w=new RankedRecoveryWindow(account,id,"synthetic-r1",now,now.AddDays(1),2);
        var a=new RankedRecoveryCompletion(account,Guid.NewGuid(),id,w.PolicyVersion,now.AddHours(1));
        var b=a with {MatchId=Guid.NewGuid(),ConfirmedCompletedAt=now.AddHours(2)};
        var empty=Array.Empty<RankedRecoveryCompletion>();
        assert(RankedRecoveryProgress.FromAuthorizedSnapshot(account,w,now,empty) is {RemainingCompletions:2,RequirementMet:false},"recovery starts at zero only with complete snapshot");
        assert(RankedRecoveryProgress.FromAuthorizedSnapshot(account,w,now.AddHours(3),new[]{a,b}) is {RemainingCompletions:0,RequirementMet:true,WindowExpired:false},"two distinct eligible completions satisfy recovery");
        assert(RankedRecoveryProgress.FromAuthorizedSnapshot(account,w,w.EndsBefore,new[]{a}) is {RemainingCompletions:1,WindowExpired:true},"finite restriction cannot be silently extended");
        assert(RankedRecoveryProgress.FromAuthorizedSnapshot(account,w,now.AddHours(3),new[]{a,a}) is null &&
            RankedRecoveryProgress.FromAuthorizedSnapshot(account,w,now.AddHours(3),new[]{a with {AccountId=Guid.NewGuid()}}) is null &&
            RankedRecoveryProgress.FromAuthorizedSnapshot(account,w,now.AddHours(3),new[]{a with {PolicyVersion="wrong"}}) is null &&
            RankedRecoveryProgress.FromAuthorizedSnapshot(account,w,now.AddHours(3),new[]{a with {ConfirmedCompletedAt=now}}) is null &&
            RankedRecoveryProgress.FromAuthorizedSnapshot(account,w,w.EndsBefore,new[]{a with {ConfirmedCompletedAt=w.EndsBefore}}) is null &&
            RankedRecoveryProgress.FromAuthorizedSnapshot(account,w,now, new[]{a}) is null &&
            RankedRecoveryProgress.FromAuthorizedSnapshot(account,w,now,null) is null,"duplicate, wrong subject policy and time or missing history fail closed");
    }

    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var parsed=new NpgsqlConnectionStringBuilder(cs);
        if(parsed.Database!="hokmnameh_ci" || (parsed.Host!="127.0.0.1" && parsed.Host!="localhost"))
        {Console.WriteLine("NOT EXECUTED: recovery DB fixture requires disposable loopback hokmnameh_ci.");return;}
        var users=Enumerable.Range(0,4).Select(_=>Guid.NewGuid()).ToArray();
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var window=new RankedRecoveryWindow(users[0],Guid.NewGuid(),"synthetic-r1",now.AddHours(-2),now.AddHours(2),2);
        var d=new RankedRecoveryDecision(window,Guid.NewGuid(),"explicit_leave");
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync();
        async Task Exec(string sql,params (string Name,object Value)[] values)
        {
            await using var cmd=new NpgsqlCommand(sql,c);
            foreach(var v in values) cmd.Parameters.AddWithValue(v.Name,v.Value);
            await cmd.ExecuteNonQueryAsync();
        }
        foreach(var user in users) await Exec("INSERT INTO accounts(id) VALUES(@id)",("id",user));
        async Task<Guid> Game(string mode,int seats=4)
        {
            var id=Guid.NewGuid();
            await Exec("""
                INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at,ended_at,winning_team,audit_checksum)
                VALUES(@id,'iranian-hokm-classic-v1',@mode,@start,@end,0,'synthetic-fixture')
                """,("id",id),("mode",mode),("start",now.AddMinutes(-20)),("end",now.AddMinutes(-5)));
            for(short i=0;i<seats;i++)
                await Exec("INSERT INTO match_participants(match_id,account_id,seat) VALUES(@id,@account,@seat)",("id",id),("account",users[i]),("seat",i));
            return id;
        }
        var store=new PostgresRankedRecoveryStore(cs);
        var creation=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>store.RegisterAsync(d)));
        assert(creation.Count(x=>x==RankedRecoveryWrite.Appended)==1 && creation.Count(x=>x==RankedRecoveryWrite.AlreadyRecorded)==3,"parallel restriction decision exact receipt");
        assert(await store.RegisterAsync(d with {Window=window with {DecisionId=Guid.NewGuid()}})==RankedRecoveryWrite.Conflict &&
            await store.RegisterAsync(d with {Window=window with {RequiredCompletions=3}})==RankedRecoveryWrite.Conflict,
            "reject overlapping restriction and altered decision");
        var first=await Game("free");var receipt=Guid.NewGuid();
        var writes=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>store.RecordCompletionAsync(users[0],window.DecisionId,first,receipt,window.PolicyVersion)));
        assert(writes.Count(x=>x==RankedRecoveryWrite.Appended)==1 && writes.Count(x=>x==RankedRecoveryWrite.AlreadyRecorded)==3,"parallel recovery receipt counts one free match");
        assert(await store.RecordCompletionAsync(users[0],window.DecisionId,first,Guid.NewGuid(),window.PolicyVersion)==RankedRecoveryWrite.Conflict,
            "new receipt cannot count same match twice");
        assert(await store.ReadAuthorizedAsync(users[0],window.DecisionId,now) is {Confirmed:1,Remaining:1,Status:RankedRecoveryStatus.Restricted} &&
            await store.ReadAuthorizedAsync(users[1],window.DecisionId,now) is null,"subject scoped progress");
        assert(await store.RecordCompletionAsync(users[0],window.DecisionId,await Game("practice"),Guid.NewGuid(),window.PolicyVersion)==RankedRecoveryWrite.Conflict &&
            await store.RecordCompletionAsync(users[0],window.DecisionId,await Game("free",3),Guid.NewGuid(),window.PolicyVersion)==RankedRecoveryWrite.Conflict,
            "practice and incomplete roster cannot advance recovery");
        assert(await store.ReadAuthorizedAsync(users[0],window.DecisionId,window.EndsBefore) is {Status:RankedRecoveryStatus.WindowExpired},
            "finite window expires without silent extension");
        var second=await Game("free");
        assert(await store.RecordCompletionAsync(users[0],window.DecisionId,second,Guid.NewGuid(),window.PolicyVersion)==RankedRecoveryWrite.Appended &&
            await store.ReadAuthorizedAsync(users[0],window.DecisionId,now) is {Confirmed:2,Remaining:0,Status:RankedRecoveryStatus.RequirementMet},
            "qualified completions satisfy requirement without currency");
    }
}
