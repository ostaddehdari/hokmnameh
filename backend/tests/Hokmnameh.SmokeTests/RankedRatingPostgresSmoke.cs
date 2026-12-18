using Hokmnameh.Api;
using Npgsql;

internal static class RankedRatingPostgresSmoke
{
    internal static async Task RunAsync(string connectionString, Action<bool,string> assert)
    {
        // Only the disposable local GitHub Actions database. Never seed a shared server.
        var cs = new NpgsqlConnectionStringBuilder(connectionString);
        if (cs.Database != "hokmnameh_ci" || (cs.Host != "127.0.0.1" && cs.Host != "localhost"))
        {
            Console.WriteLine("NOT EXECUTED: ranked writer fixture requires disposable loopback hokmnameh_ci DB.");
            return;
        }
        var start = new DateTimeOffset(2098,1,2,0,0,0,TimeSpan.Zero);
        var season = RankedSeasonPolicy.WindowContaining(start);
        const string policy = "synthetic-rating-fixture-v1";
        var accounts = Enumerable.Range(0,4).Select(_=>Guid.NewGuid()).ToArray();
        var match = Guid.NewGuid(); var second = Guid.NewGuid(); var free = Guid.NewGuid();
        var result = Guid.NewGuid();
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync();
        async Task Exec(string sql, params (string Name,object Value)[] values)
        {
            await using var cmd=new NpgsqlCommand(sql,c);
            foreach(var value in values) cmd.Parameters.AddWithValue(value.Name,value.Value);
            await cmd.ExecuteNonQueryAsync();
        }
        await Exec("INSERT INTO ranked_rating_seasons_v1(season_id,starts_at,ends_before,policy_version) VALUES (@id,@start,@end,@policy)",
            ("id",season.Id),("start",season.StartsAt),("end",season.EndsBefore),("policy",policy));
        foreach(var account in accounts)
        {
            await Exec("INSERT INTO accounts(id) VALUES (@id)",("id",account));
            await Exec("INSERT INTO ranked_rating_ladders_v1(season_id,account_id,cups) VALUES (@season,@id,100)",
                ("season",season.Id),("id",account));
        }
        foreach(var fixture in new[]{(Id:match,Mode:"ranked"),(Id:second,Mode:"ranked"),(Id:free,Mode:"free")})
        {
            await Exec("""
                INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at,ended_at,winning_team,audit_checksum)
                VALUES(@id,'iranian-hokm-classic-v1',@mode,@start,@end,0,'synthetic-fixture')
                """,("id",fixture.Id),("mode",fixture.Mode),("start",start),("end",start.AddMinutes(5)));
            for(short seat=0;seat<4;seat++)
                await Exec("INSERT INTO match_participants(match_id,account_id,seat) VALUES(@match,@account,@seat)",
                    ("match",fixture.Id),("account",accounts[seat]),("seat",seat));
        }
        RankedRatingReceipt Receipt(Guid id, Guid resultId, int before, int after) =>
            RankedRatingReceipt.FromAdjudicatedMatch(id,resultId,season,policy,
                accounts.Select(account=>new RankedRatingChange(account,before,after)).ToArray());
        var store = new PostgresRankedRatingStore(connectionString);
        var receipt = Receipt(match,result,100,110);
        var replies=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>store.ApplyAsync(receipt)));
        assert(replies.Count(x=>x==RankedRatingWriteDecision.InsertWholeBatch)==1 &&
            replies.Count(x=>x==RankedRatingWriteDecision.AlreadyRecorded)==3,"four concurrent ranked writer attempts commit one whole batch");
        assert(await store.ApplyAsync(Receipt(match,Guid.NewGuid(),110,120))==RankedRatingWriteDecision.Conflict,
            "renamed result cannot reapply");
        assert(await store.ApplyAsync(Receipt(second,Guid.NewGuid(),100,120))==RankedRatingWriteDecision.Conflict,
            "stale ladder transition rejected");
        assert(await store.ApplyAsync(Receipt(second,result,110,120))==RankedRatingWriteDecision.Conflict,
            "same result ID cannot write another match");
        assert(await store.ApplyAsync(Receipt(free,Guid.NewGuid(),110,120))==RankedRatingWriteDecision.Conflict,
            "free result cannot award ranked cups");
        var changes=accounts.Select(account=>new RankedRatingChange(account,110,120)).ToArray();
        var wrongPolicy=RankedRatingReceipt.FromAdjudicatedMatch(second,Guid.NewGuid(),season,"unapproved-fixture-version",changes);
        var wrongQuarter=RankedRatingReceipt.FromAdjudicatedMatch(second,Guid.NewGuid(),RankedSeasonPolicy.WindowContaining(season.EndsBefore),"synthetic-rating-fixture-v1",changes);
        assert(await store.ApplyAsync(wrongPolicy)==RankedRatingWriteDecision.Conflict&&
            await store.ApplyAsync(wrongQuarter)==RankedRatingWriteDecision.Conflict,
            "ranked ladder rejects different policy version and wrong calendar quarter before writing");
        Console.WriteLine("PASS: S07-W02-T01 ranked-only cups, exact policy version and quarter; replay and stale transitions fenced");
        await using(var check=new NpgsqlCommand("""
            SELECT count(*) FROM ranked_rating_history_v1 WHERE match_id=@match AND cups_before=100 AND cups_after=110
            """,c))
        {
            check.Parameters.AddWithValue("match",match);
            assert((long)(await check.ExecuteScalarAsync() ?? 0L)==4L,"four and only four ranked history rows after retries");
        }
        await using(var check=new NpgsqlCommand("""
            SELECT count(*) FROM ranked_rating_ladders_v1 WHERE season_id=@season AND cups=110 AND version=2
            """,c))
        {
            check.Parameters.AddWithValue("season",season.Id);
            assert((long)(await check.ExecuteScalarAsync() ?? 0L)==4L,"all four cup transitions applied exactly once");
        }
        // Fixtures remain only in the disposable isolated database for the job lifetime.
    }
}
