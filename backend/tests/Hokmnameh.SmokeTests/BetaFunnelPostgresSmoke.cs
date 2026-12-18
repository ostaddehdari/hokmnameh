using System.Security.Cryptography;
using System.Text.Json;
using Hokmnameh.Api;
using Npgsql;

internal static class BetaFunnelPostgresSmoke
{
    internal static async Task RunAsync(string database, Action<bool,string> assert)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var store = new BetaFunnelEndpoints.Store(database, RandomNumberGenerator.GetBytes(32));
        Guid account = Guid.NewGuid();
        var a = store.Subject(account);
        var b = store.Subject(Guid.NewGuid());
        assert(a.Length == 32 && a.SequenceEqual(store.Subject(account)) && !a.SequenceEqual(b), "beta funnel keyed per-account subject");
        await store.RecordAsync(a,"session-start",ct);
        assert(!await store.HasAsync(a,ct), "beta funnel starts opted out");
        await using var db = new NpgsqlConnection(database);
        await db.OpenAsync(ct);
        async Task<long> Count(byte[] subject)
        {
            await using var q = new NpgsqlCommand("SELECT count(*) FROM development_beta_funnel_days_v1 WHERE subject=@s",db);
            q.Parameters.AddWithValue("s",subject);
            return (long)(await q.ExecuteScalarAsync(ct))!;
        }
        assert(await Count(a)==0,"pre-consent event produces no database row");
        await store.SetAsync(a,true,ct);
        await Task.WhenAll(Enumerable.Range(0,6).Select(_=>store.RecordAsync(a,"session-start",ct)));
        await store.RecordAsync(a,"connect-attempt",ct);
        assert(await Count(a)==2,"consented concurrent same-day events deduplicate");
        await store.SetAsync(b,true,ct);
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO development_beta_funnel_days_v1(subject,observed_day,step)
            SELECT @a, (now() AT TIME ZONE 'UTC')::date-d, 'session-start' FROM unnest(ARRAY[31,10,9,3]) AS t(d)
            UNION ALL
            SELECT @b, (now() AT TIME ZONE 'UTC')::date-d, 'session-start' FROM unnest(ARRAY[2,1]) AS t(d)
            """, db))
        {
            cmd.Parameters.AddWithValue("a",a);
            cmd.Parameters.AddWithValue("b",b);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        using(var summary=JsonDocument.Parse(JsonSerializer.Serialize(await store.SummaryAsync(ct))))
        {
            var e=summary.RootElement;
            assert(e.GetProperty("available").GetBoolean()
                && e.GetProperty("sessionSubjects").GetInt64()==2
                && e.GetProperty("eligibleDay1").GetInt64()==2
                && e.GetProperty("returnedDay1").GetInt64()==2
                && e.GetProperty("eligibleDay7").GetInt64()==1
                && e.GetProperty("returnedDay7").GetInt64()==1, "beta funnel exact closed UTC cohorts, mature day one and seven");
            assert(!e.EnumerateObject().Any(x=>x.Name.Contains("account",StringComparison.OrdinalIgnoreCase)||x.Name=="subject"),"beta funnel aggregate exposes no per-account fields");
        }
        assert(await store.PruneAsync(ct)==1 && await Count(a)==5,"bounded prune removes exactly old event");
        await store.SetAsync(a,false,ct);
        await store.RecordAsync(a,"hand-finished",ct);
        assert(!await store.HasAsync(a,ct) && await Count(a)==0 && await Count(b)==2,"withdrawal cascades and denies later collection without affecting other subject");
        await store.SetAsync(b,false,ct);
        // Real disposable PG cohort; no real user or raw identifiers in the
        // output. A failure marker followed by a success is not an unresolved
        // connection loss, and pre-cohort events must never inflate completion.
        var subjects=Enumerable.Range(0,40).Select(_=>store.Subject(Guid.NewGuid())).ToArray();
        var empty=await store.PrioritySummaryAsync(ct);
        assert(empty.Available&&empty.Priorities.All(x=>x.Status=="insufficient-cohort"&&x.Eligible==null),"small cohort gaps suppressed");
        for(int i=0;i<subjects.Length;i++)
        {
            var subject=subjects[i];await store.SetAsync(subject,true,ct);
            var steps=new List<string>{"session-start"};
            if(i<30)steps.Add("tutorial-finished");
            if(i<32)steps.Add("connect-attempt");
            if(i<25)steps.Add("connect-ok");
            if(i>=18&&i<32)steps.Add("connect-failed");
            if(i<12)steps.Add("hand-finished");
            using(var insert=new NpgsqlCommand("""
                INSERT INTO development_beta_funnel_days_v1(subject,observed_day,step)
                SELECT @s,(now() AT TIME ZONE 'UTC')::date-10,step FROM unnest(@steps) AS t(step)
                """,db))
            {insert.Parameters.AddWithValue("s",subject);insert.Parameters.AddWithValue("steps",steps.ToArray());await insert.ExecuteNonQueryAsync(ct);}
            foreach(int gap in new[]{1,7})
                if(i<(gap==1?16:8))
                {
                    using var insert=new NpgsqlCommand("""
                        INSERT INTO development_beta_funnel_days_v1(subject,observed_day,step)
                        VALUES(@s,(now() AT TIME ZONE 'UTC')::date-10+@gap,'session-start')
                        """,db);
                    insert.Parameters.AddWithValue("s",subject);insert.Parameters.AddWithValue("gap",gap);await insert.ExecuteNonQueryAsync(ct);
                }
        }
        var priorities=await store.PrioritySummaryAsync(ct);
        var metrics=priorities.Priorities.ToDictionary(x=>x.Metric);
        assert(priorities.Available&&priorities.Priorities[0].Metric=="day7-return"&&
            metrics["day7-return"] is {Eligible:40,Missing:32}&&metrics["day1-return"] is {Eligible:40,Missing:24}&&
            metrics["tutorial-onboarding"] is {Eligible:40,Missing:10}&&metrics["connection-recovery"] is {Eligible:32,Missing:7}&&
            metrics["hand-completion"] is {Eligible:25,Missing:13}&&metrics.Values.All(x=>x.Lower95<=x.GapRate&&x.GapRate<=x.Upper95),
            "actual consented closed-UTC aggregate ranks diagnostic gaps without counting recovered connection failures twice");
        foreach(var subject in subjects)await store.SetAsync(subject,false,ct);
        assert((await store.PrioritySummaryAsync(ct)).Priorities.All(x=>x.Eligible==null),"consent withdrawal removes diagnostics");
        Console.WriteLine("PASS: S13-W03-T02 real isolated PG 40 synthetic subjects, intersection-safe retention and connection gaps, low-denominator suppression, ranked priorities and erasure");
        await OperatorFunnelHttpSmoke.FunnelAsync(database,assert);
        Console.WriteLine("PASS: Beta funnel PostgreSQL consent, deduplication, mature cohorts, retention and erasure");
    }
}
