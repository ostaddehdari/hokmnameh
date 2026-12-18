using System.Net;
using System.Net.Sockets;
using System.Text;
using Hokmnameh.Api;
using Hokmnameh.Core;
using Microsoft.Extensions.Configuration;
using Npgsql;

internal static class MatchActorPostgresSmoke
{
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        var ct=CancellationToken.None;var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            {["Hokm:MatchActors:Enabled"]="true",["Hokm:MatchActors:PoolSize"]="8",["Hokm:MatchActors:TickConcurrency"]="2"}).Build();
        var owner1=MatchActorOwnership.Configure(config,cs)!;var owner2=MatchActorOwnership.Configure(config,cs)!;
        var pooled=new NpgsqlConnectionStringBuilder(owner1.Database);
        assert(pooled.MaxPoolSize==8&&pooled.MinPoolSize==0&&pooled.ApplicationName=="hokmnameh-match-actors"&&owner1.TickConcurrency==2,
            "separate bounded actor pool configuration");
        using var db=new NpgsqlConnection(cs);db.Open();
        var account=Guid.NewGuid();Exec(db,"INSERT INTO accounts(id) VALUES(@a)",("a",account));
        Guid Seed()
        {
            var m=Guid.NewGuid();
            Exec(db,"INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at) VALUES(@m,@rules,'free',clock_timestamp())",("m",m),("rules",ClassicRules.ImmutableId));
            Exec(db,"INSERT INTO match_participants(match_id,seat,account_id) VALUES(@m,0,@a)",("m",m),("a",account));
            Exec(db,"""
                INSERT INTO match_room_checkpoints_v1(match_id,state_version,invite_code,game_mode,requires_cut,seat0,turn_deadline)
                VALUES(@m,0,@i,'free',false,@a,clock_timestamp())
                """,("m",m),("i",m.ToString("N")[..8]),("a",account));
            return m;
        }
        var m=Seed();var independent=Seed();var a=owner1.Bind(m,false);var b=owner2.Bind(m,false);
        var race=await Task.WhenAll(Task.Run(()=>a.TryClaimExisting("free")),Task.Run(()=>b.TryClaimExisting("free")));
        assert(race.Count(x=>x)==1,"one owner under actual concurrent PostgreSQL claims");
        var old=race[0]?a:b;var nextOwner=race[0]?owner2:owner1;
        var independentFence=nextOwner.Bind(independent,false);
        assert(independentFence.TryClaimExisting("free")&&independentFence.CanServe,"independent actor remains available");
        void AuthorizedAppend(MatchActorFence fence,Guid match,long seq,NpgsqlConnection? connection=null)
        {
            var conn=connection??db;
            using var tx=conn.BeginTransaction();
            using(var guard=new NpgsqlCommand("SELECT id FROM recorded_matches WHERE id=@m FOR UPDATE",conn,tx))
            {guard.Parameters.AddWithValue("m",match);guard.ExecuteScalar();}
            fence.AuthorizeWrite(conn,tx,match);
            using(var ins=new NpgsqlCommand("""
                INSERT INTO match_events_v1(match_id,sequence,action_id,actor_seat,ruleset_version,happened_at,state_version,kind)
                VALUES(@m,@seq,@id,-1,@rules,clock_timestamp(),@seq,'fixture')
                """,conn,tx))
            {ins.Parameters.AddWithValue("m",match);ins.Parameters.AddWithValue("seq",seq);ins.Parameters.AddWithValue("id",Guid.NewGuid());
             ins.Parameters.AddWithValue("rules",ClassicRules.ImmutableId);ins.ExecuteNonQuery();}
            using(var cursor=new NpgsqlCommand("UPDATE recorded_matches SET audit_sequence=@seq WHERE id=@m",conn,tx))
            {cursor.Parameters.AddWithValue("m",match);cursor.Parameters.AddWithValue("seq",seq);cursor.ExecuteNonQuery();}
            using(var cp=new NpgsqlCommand("UPDATE match_room_checkpoints_v1 SET state_version=@seq,updated_at=clock_timestamp() WHERE match_id=@m",conn,tx))
            {cp.Parameters.AddWithValue("m",match);cp.Parameters.AddWithValue("seq",seq);cp.ExecuteNonQuery();}
            tx.Commit();
        }
        AuthorizedAppend(old,m,1);AuthorizedAppend(independentFence,independent,1);
        bool legacyDenied=false;
        try{Exec(db,"UPDATE recorded_matches SET audit_sequence=audit_sequence WHERE id=@m",("m",m));}
        catch(PostgresException e) when(e.SqlState=="55000"){legacyDenied=true;}
        assert(legacyDenied,"legacy un-fenced same-room writer rejected by migration trigger");
        // Advance synthetic lease facts only on isolated rows. No waiting on or
        // killing actual workers; old instance still has local serving window.
        Exec(db,"UPDATE match_actor_leases_v1 SET acquired_at=clock_timestamp()-interval '2 minutes',lease_expires_at=clock_timestamp()-interval '1 second' WHERE match_id=@m",("m",m));
        var hint=await ExerciseHints(assert,m,owner2.WorkerId);
        var candidates=await nextOwner.CandidatesAsync(hint,ct);
        assert(candidates.Count<=MatchActorOwnership.RecoveryBatch&&candidates.Any(x=>x.MatchId==m)&&candidates.All(x=>x.MatchId!=independent),
            "hint loss falls back to authoritative expired-lease candidates; healthy actor omitted");
        var replacement=nextOwner.Bind(m,false);
        assert(replacement.TryClaimExisting("free"),"disposable replacement claims next epoch");
        var denied=false;
        try{AuthorizedAppend(old,m,2);}
        catch(PostgresException e) when(e.SqlState=="55000"){denied=true;}
        catch(GameRuleException){denied=true;}
        assert(denied,"superseded fence cannot append after takeover");
        AuthorizedAppend(replacement,m,2);AuthorizedAppend(independentFence,independent,2);
        using(var q=new NpgsqlCommand("""
            SELECT (SELECT epoch FROM match_actor_leases_v1 WHERE match_id=@m),
                   (SELECT count(*) FROM match_events_v1 WHERE match_id=@m),
                   (SELECT count(*) FROM match_events_v1 WHERE match_id=@other)
            """,db))
        {q.Parameters.AddWithValue("m",m);q.Parameters.AddWithValue("other",independent);
         using var r=q.ExecuteReader();assert(r.Read()&&r.GetInt64(0)==2&&r.GetInt64(1)==2&&r.GetInt64(2)==2,"monotone epoch, stale append no duplicate, other match continues");}
        replacement.Complete();
        assert(!owner1.Bind(m,false).TryClaimExisting("free"),"completed actor cannot be reclaimed");
        Exec(db,"UPDATE match_actor_handoffs_v1 SET observed_at=clock_timestamp()-interval '8 days' WHERE match_id=@m AND epoch=1",("m",m));
        await owner1.PruneHistoryAsync(ct);
        using(var q=new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM match_actor_handoffs_v1 WHERE match_id=@m),
                   (SELECT epoch FROM match_actor_leases_v1 WHERE match_id=@m),
                   (SELECT count(*) FROM match_events_v1 WHERE match_id=@m)
            """,db))
        {q.Parameters.AddWithValue("m",m);using var r=q.ExecuteReader();
         assert(r.Read()&&r.GetInt64(0)==1&&r.GetInt64(1)==2&&r.GetInt64(2)==2,"bounded handoff history prune leaves monotone fence and replay events");}
        // S12-W01-T03: actual concurrent bounded-pool event writes and a
        // dashboard-like read over synthetic rooms, with no staging traffic.
        const int roomCount=12,eventsPerRoom=24;
        var rooms=Enumerable.Range(0,roomCount).Select(_=>Seed()).ToArray();
        var timings=new System.Collections.Concurrent.ConcurrentBag<double>();
        var poolWait=new System.Collections.Concurrent.ConcurrentBag<double>();
        var pressureClock=System.Diagnostics.Stopwatch.StartNew();
        using var pressureLimit=new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var readers=Task.Run(async ()=>
        {
            long previous=0;
            using var read=new NpgsqlConnection(owner1.Database);
            await read.OpenAsync(pressureLimit.Token);
            for(int i=0;i<20;i++)
            {
                using var q=new NpgsqlCommand("SELECT count(*) FROM match_events_v1 WHERE match_id=ANY(@ids)",read);
                q.Parameters.AddWithValue("ids",rooms);
                var count=(long)(await q.ExecuteScalarAsync(pressureLimit.Token)??throw new Exception("missing aggregate"));
                if(count<previous||count>roomCount*eventsPerRoom)throw new Exception("invalid concurrent event aggregate");
                previous=count;
                await Task.Delay(10,pressureLimit.Token);
            }
        },pressureLimit.Token);
        var writers=Parallel.ForEachAsync(rooms,new ParallelOptions{MaxDegreeOfParallelism=4,CancellationToken=pressureLimit.Token},
            (match,token)=>
            {
                token.ThrowIfCancellationRequested();
                var fence=owner1.Bind(match,false);
                if(!fence.TryClaimExisting("free"))throw new Exception("fixture actor claim failed");
                for(long seq=1;seq<=eventsPerRoom;seq++)
                {
                    token.ThrowIfCancellationRequested();
                    var stopwatch=System.Diagnostics.Stopwatch.StartNew();
                    using var write=new NpgsqlConnection(owner1.Database);write.Open();
                    poolWait.Add(stopwatch.Elapsed.TotalMilliseconds);
                    AuthorizedAppend(fence,match,seq,write);
                    timings.Add(stopwatch.Elapsed.TotalMilliseconds);
                }
                fence.Complete();
                return ValueTask.CompletedTask;
            });
        await Task.WhenAll(readers,writers).WaitAsync(pressureLimit.Token);
        using(var q=new NpgsqlCommand("""
            SELECT count(*),count(*) FILTER (WHERE count_events=@expected AND audit_sequence=@expected AND state_version=@expected)
            FROM (SELECT m.id,m.audit_sequence,c.state_version,
                  (SELECT count(*) FROM match_events_v1 e WHERE e.match_id=m.id) count_events
                  FROM recorded_matches m JOIN match_room_checkpoints_v1 c ON c.match_id=m.id
                  WHERE m.id=ANY(@ids)) matched
            """,db))
        {
            q.Parameters.AddWithValue("ids",rooms);q.Parameters.AddWithValue("expected",eventsPerRoom);
            using var result=q.ExecuteReader();
            assert(result.Read()&&result.GetInt64(0)==roomCount&&result.GetInt64(1)==roomCount&&
                timings.Count==roomCount*eventsPerRoom&&poolWait.Count==timings.Count,
                "parallel event commits and checkpoint cursors converge without missing or duplicate writes");
        }
        static double P95(IEnumerable<double> values)
        {
            var data=values.Order().ToArray();return data[(int)Math.Ceiling(data.Length*.95)-1];
        }
        Console.WriteLine(FormattableString.Invariant(
            $"PASS: S12-W01-T03 isolated PostgreSQL writes={timings.Count}, rooms={roomCount}, write_p95_ms={P95(timings):F2}, open_p95_ms={P95(poolWait):F2}, elapsed_ms={pressureClock.Elapsed.TotalMilliseconds:F2}; no production SLA"));
        Console.WriteLine("PASS: Match Actor PostgreSQL concurrent ownership, stale fence, isolated takeover and retention; synthetic Valkey protocol");
    }
    // This small loopback responder proves the actual client sends the bounded
    // protocol and falls back on connection failure. It is not a real Valkey TTL
    // expiry, persistence or cluster failover test.
    private static async Task<Guid?> ExerciseHints(Action<bool,string> assert,Guid match,Guid worker)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
        var port=((IPEndPoint)listener.LocalEndpoint).Port;
        var hints=new MatchActorValkeyHints("127.0.0.1",port,false,null,null,"fixture:actors:");
        async Task Respond()
        {
            using(var client=await listener.AcceptTcpClientAsync(limit.Token))
            {
                var stream=client.GetStream();
                var command=await ReadCommand(stream,limit.Token);
                assert(command.Length==5&&command[0]=="EVAL"&&command[1].Contains("LTRIM",StringComparison.Ordinal)&&
                    command[1].Contains("0, 127",StringComparison.Ordinal)&&command[1].Contains("20000",StringComparison.Ordinal)&&
                    command[^1]==match.ToString("D"),"Valkey hint script has bounded FIFO and TTL; only match identifier");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(":1\r\n"),limit.Token);
            }
            using(var client=await listener.AcceptTcpClientAsync(limit.Token))
            {
                var stream=client.GetStream();
                var presence=await ReadCommand(stream,limit.Token);
                assert(presence.SequenceEqual(new[]{"SET","fixture:actors:worker:"+worker.ToString("D"),"present","PX","10000"}),
                    "Valkey presence TTL and no auth/game payload");
                await stream.WriteAsync(Encoding.ASCII.GetBytes("+OK\r\n"),limit.Token);
                var pop=await ReadCommand(stream,limit.Token);
                assert(pop.SequenceEqual(new[]{"LPOP","fixture:actors:wake"}),"Valkey read only bounded wake channel");
                await stream.WriteAsync(Encoding.ASCII.GetBytes("$36\r\n"+match.ToString("D")+"\r\n"),limit.Token);
            }
        }
        try
        {
            var response=Respond();
            await hints.HintAsync(match,limit.Token);
            assert(await hints.PollAsync(worker,limit.Token)==match,"actual client parses synthetic wake hint");
            await response;
        }
        finally{listener.Stop();}
        var absent=await hints.PollAsync(worker,limit.Token);
        assert(absent==null,"lost Valkey transport returns no authoritative hint");
        return absent;
    }
    private static async Task<string[]> ReadCommand(Stream stream,CancellationToken ct)
    {
        async Task<string> Line()
        {
            var bytes=new List<byte>();var b=new byte[1];
            while(bytes.Count<512){await stream.ReadExactlyAsync(b,ct);if(b[0]==10)break;bytes.Add(b[0]);}
            if(bytes.Count<1||bytes[^1]!=13)throw new IOException("fixture RESP");
            return Encoding.ASCII.GetString(bytes.Take(bytes.Count-1).ToArray());
        }
        var n=int.Parse((await Line())[1..],System.Globalization.CultureInfo.InvariantCulture);
        var result=new string[n];
        for(int i=0;i<n;i++)
        {
            int len=int.Parse((await Line())[1..],System.Globalization.CultureInfo.InvariantCulture);
            var buf=new byte[len+2];await stream.ReadExactlyAsync(buf,ct);
            result[i]=Encoding.UTF8.GetString(buf.AsSpan(0,len));
        }
        return result;
    }
    private static void Exec(NpgsqlConnection db,string sql,params (string Key,object Value)[] args)
    {using var cmd=new NpgsqlCommand(sql,db);foreach(var (key,value) in args)cmd.Parameters.AddWithValue(key,value);cmd.ExecuteNonQuery();}
}
