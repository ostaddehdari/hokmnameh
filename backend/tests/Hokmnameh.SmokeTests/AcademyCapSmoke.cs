using System.Security.Cryptography;
using System.Text.Json;
using Hokmnameh.Api;
using Hokmnameh.Core;
using Microsoft.Extensions.Configuration;
using Npgsql;

internal static class AcademyCapSmoke
{
    internal static async Task RunAsync(string database)
    {
        var connection = new NpgsqlConnectionStringBuilder(database);
        if (connection.Host != "127.0.0.1" || connection.Port != 15432 ||
            connection.Database != "hokmnameh_ci" || connection.Username != "hokm_ci")
            throw new InvalidOperationException("Academy acceptance requires the disposable CI database.");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["ConnectionStrings:Postgres"] = database
        }).Build();
        var auth = new AuthService(config);
        var owner = await auth.CreateGuestAsync(CancellationToken.None);
        var other = await auth.CreateGuestAsync(CancellationToken.None);
        var at = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12),TimeSpan.Zero);
        var fixture = Guid.NewGuid();
        await using var db = new NpgsqlConnection(database);
        await db.OpenAsync();
        // Seed an explicitly synthetic prior-day-budget snapshot: nine wins at
        // 12 XP and one loss at 8 XP. The next rounds use the real room, rules,
        // event ledger, round closure and production XP award transaction.
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at,ended_at,winning_team,audit_sequence)
            VALUES (@match,@rules,'practice',@at-interval '1 hour',@at,0,10);
            INSERT INTO match_participants(match_id,account_id,seat) VALUES (@match,@account,0);
            INSERT INTO match_events_v1(match_id,sequence,action_id,actor_seat,ruleset_version,
                happened_at,state_version,kind,public_value)
            SELECT @match,n,gen_random_uuid(),-1,@rules,@at,n,'round-closed',n FROM generate_series(1,10) n;
            INSERT INTO round_results_v1(match_id,event_sequence,winning_team,eligible_seats)
            SELECT @match,n,CASE WHEN n=10 THEN 1 ELSE 0 END,1 FROM generate_series(1,10) n;
            INSERT INTO xp_awards_v1(match_id,event_sequence,account_id,amount,policy_version,policy_day)
            SELECT @match,n,@account,CASE WHEN n=10 THEN 8 ELSE 12 END,1,(@at AT TIME ZONE 'Asia/Tehran')::date
            FROM generate_series(1,10) n;
            UPDATE profiles SET xp=116,level=2 WHERE account_id=@account;
            """,db))
        {
            seed.Parameters.AddWithValue("match",fixture);
            seed.Parameters.AddWithValue("rules",ClassicRules.ImmutableId);
            seed.Parameters.AddWithValue("account",owner.AccountId);
            seed.Parameters.AddWithValue("at",at);
            await seed.ExecuteNonQueryAsync();
        }
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        Guid first = PlayOneRound(database,key,owner.AccountId,at,false);
        Guid second = PlayOneRound(database,key,owner.AccountId,at,false);
        Guid timedOut = PlayOneRound(database,key,other.AccountId,at,true);
        await using (var verify = new NpgsqlCommand("""
            SELECT p.xp,p.level,
               (SELECT coalesce(sum(amount),0) FROM xp_awards_v1 WHERE account_id=@owner AND match_id=@first),
               (SELECT count(*) FROM xp_awards_v1 WHERE account_id=@owner AND match_id=@second),
               (SELECT count(*) FROM round_results_v1 WHERE match_id IN (@first,@second) AND eligible_seats=1),
               (SELECT count(*) FROM round_results_v1 WHERE match_id=@timeout AND eligible_seats=0),
               (SELECT xp FROM profiles WHERE account_id=@other),
               (SELECT count(*) FROM academy_starter_credits_v1 WHERE account_id IN (@owner,@other)),
               (SELECT sum(amount) FROM xp_awards_v1 WHERE account_id=@owner AND policy_day=(@at AT TIME ZONE 'Asia/Tehran')::date)
            FROM profiles p WHERE account_id=@owner
            """,db))
        {
            verify.Parameters.AddWithValue("owner",owner.AccountId);
            verify.Parameters.AddWithValue("other",other.AccountId);
            verify.Parameters.AddWithValue("first",first);
            verify.Parameters.AddWithValue("second",second);
            verify.Parameters.AddWithValue("timeout",timedOut);
            verify.Parameters.AddWithValue("at",at);
            await using var row=await verify.ExecuteReaderAsync();
            Require(await row.ReadAsync() && row.GetInt64(0)==120 && row.GetInt32(1)==2 &&
                row.GetInt64(2)==4 && row.GetInt64(3)==0 && row.GetInt64(4)==2 &&
                row.GetInt64(5)==1 && row.GetInt64(6)==0 && row.GetInt64(7)==0 && row.GetInt64(8)==120,
                "real practice closure clamps XP to 120; capped and timed-out rounds award no XP; no automatic starter credit");
        }
        var academy=new AcademyProgress(database);
        var before=await academy.ReadAsync(owner.AccountId,CancellationToken.None);
        Require(before.CompletedRounds==12 && before.PracticeXp==120 && !before.StarterClaimed,
            "academy counts eligible capped rounds without inventing XP or starter credit");
        var claims=await Task.WhenAll(Enumerable.Range(0,16).Select(_ => academy.ClaimAsync(owner.AccountId,CancellationToken.None)));
        var rejected=await academy.ClaimAsync(other.AccountId,CancellationToken.None);
        Require(claims.All(c=>c.StarterClaimed && c.StarterCredit==200) &&
            !rejected.StarterClaimed && rejected.StarterCredit==0,
            "starter claim retries are idempotent and automatic human fallback is ineligible");
        await using (var count=new NpgsqlCommand("""
            SELECT count(*),coalesce(sum(amount),0) FROM academy_starter_credits_v1 WHERE account_id=@owner
            """,db))
        {
            count.Parameters.AddWithValue("owner",owner.AccountId);
            await using var row=await count.ExecuteReaderAsync();
            Require(await row.ReadAsync() && row.GetInt64(0)==1 && row.GetInt64(1)==200,
                "sixteen concurrent claims persist exactly one 200-credit ledger entry");
        }
        var evidence=new LuckyCardMatchEvidence(new RoyalAdjudicatedMatch(first,Guid.NewGuid(),
            RoyalMatchMode.Practice,RoyalAdjudicationStatus.Final,at,at.AddMinutes(1),0,
            new[] { new RoyalResultSeat(owner.AccountId,0,true,true,false),
                new RoyalResultSeat(Guid.NewGuid(),1,false,false,false),
                new RoyalResultSeat(Guid.NewGuid(),0,false,false,false),
                new RoyalResultSeat(Guid.NewGuid(),1,false,false,false) }),true);
        Require(MatchSoftCoinBudget.Plan(owner.AccountId,evidence,10,100,
            Array.Empty<MatchSoftCoinPosting>(),Array.Empty<MatchSoftCoinPosting>()).Decision==MatchSoftCoinDecision.NotEligible,
            "practice with bots cannot propose soft-coin mint");
        Console.WriteLine("PASS: S03-W03-T02/T03 actual durable practice XP cap, anti-fallback eligibility, one-time starter credit and no coin mint decision");
        await MatchSchemaSmoke.RunAsync(database,first,owner.AccountId);
    }

    private static Guid PlayOneRound(string database,string key,Guid owner,DateTimeOffset at,bool timeout)
    {
        var id=Guid.NewGuid();
        var clock=new ManualTimeProvider(at);
        var store=new PostgresMatchStore(database,key,"practice");
        var room=new GameRoom(id,id.ToString("N")[..8].ToUpperInvariant(),"practice",owner,30,
            ClassicRules.ImmutableId,clock,store,practiceDifficulty:HokmBot.Beginner);
        if (timeout)
        {
            clock.Advance(TimeSpan.FromSeconds(31));
            Require(room.Tick(),"expired human trump is auto-played");
        }
        for (int step=0;step<100;step++)
        {
            using var doc=JsonDocument.Parse(JsonSerializer.Serialize(room.State(owner),JsonOptions.Default));
            var state=doc.RootElement;
            var game=state.GetProperty("game");
            var phase=(GamePhase)game.GetProperty("phase").GetInt32();
            if (phase is GamePhase.Waiting or GamePhase.Finished) return id;
            if (!state.GetProperty("isYourTurn").GetBoolean())
            {
                Require(room.Tick(),"practice bot takes a legal turn");
                continue;
            }
            long version=state.GetProperty("stateVersion").GetInt64();
            if (phase==GamePhase.ChoosingTrump)
                room.ChooseTrump(owner,new VersionedTrumpRequest(0,Guid.NewGuid(),version));
            else if (phase==GamePhase.Playing)
            {
                int[] cards=game.GetProperty("hand").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
                int[] legal=ClassicRules.LegalCards(cards,game.GetProperty("ledSuit").GetInt32());
                room.Play(owner,new VersionedPlayRequest(legal[0],Guid.NewGuid(),version));
            }
            else throw new InvalidOperationException("unexpected practice phase");
        }
        throw new InvalidOperationException("practice round did not close within bounded step limit");
    }

    private static void Require(bool condition,string message)
    {
        if(!condition) throw new Exception("FAILED: "+message);
    }
}
