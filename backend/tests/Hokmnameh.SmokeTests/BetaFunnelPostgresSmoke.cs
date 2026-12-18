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
        await OperatorFunnelHttpSmoke.FunnelAsync(database,assert);
        Console.WriteLine("PASS: Beta funnel PostgreSQL consent, deduplication, mature cohorts, retention and erasure");
    }
}
