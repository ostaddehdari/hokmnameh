using System.Diagnostics;
using Hokmnameh.Api;
using Npgsql;

internal static class RankedDatabaseLoadSmoke
{
    private sealed class Clock(DateTimeOffset now):TimeProvider
    { internal DateTimeOffset Current=now;public override DateTimeOffset GetUtcNow()=>Current; }

    internal static async Task RunAsync(string connection,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("127.0.0.1" or "localhost"))
            throw new InvalidOperationException("Ranked database load requires disposable loopback hokmnameh_ci.");
        cfg.MaxPoolSize=24;cfg.CommandTimeout=15;
        string cs=cfg.ConnectionString;
        const int groups=10,attempts=10_000,parallelism=16;
        var start=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var players=Enumerable.Range(0,groups*4).Select(_=>Guid.NewGuid()).ToArray();
        var tickets=players.Select(a=>new RankedQueueTicket(Guid.NewGuid(),a,null,start,true)).ToArray();
        var net=new RankedNetworkPolicy("fixture-load-v1",TimeSpan.FromMinutes(2),2,100,30,.05);
        RankedAdmissionSubject Subject(Guid a)=>new(a,true,true,true,false,new RankedSkill(100,.1),RankedParticipation.None,true);
        RankedNetworkSnapshot Sample(Guid a)=>new(a,"fixture-load",start,5,40,5,.01);
        await using var db=new NpgsqlConnection(cs);await db.OpenAsync();
        await using(var tx=await db.BeginTransactionAsync())
        {
            foreach(var id in players)
            {
                await using var add=new NpgsqlCommand("INSERT INTO accounts(id) VALUES(@a)",db,tx);
                add.Parameters.AddWithValue("a",id);await add.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
        }
        var queue=new PostgresRankedQueueStore(cs);
        foreach(var ticket in tickets)
            assert(await queue.EnqueueAsync(ticket.FirstAccountId,ticket.TicketId,null,null,[Subject(ticket.FirstAccountId)],
                [Sample(ticket.FirstAccountId)],net,"fixture-load",start)==RankedQueueWrite.Appended,"initial isolated ticket");
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var durations=new double[attempts];int replay=0,conflict=0;
        var wall=Stopwatch.StartNew();
        await Parallel.ForEachAsync(Enumerable.Range(0,attempts),
            new ParallelOptions{MaxDegreeOfParallelism=parallelism,CancellationToken=timeout.Token},async(i,ct)=>
        {
            var ticket=tickets[i%tickets.Length];
            bool exact=(i/tickets.Length)%2==0;
            var request=exact?ticket.TicketId:Guid.NewGuid();
            long watch=Stopwatch.GetTimestamp();
            // Independent store instance and database transaction per attempt.
            var result=await new PostgresRankedQueueStore(cs).EnqueueAsync(ticket.FirstAccountId,request,null,null,
                [Subject(ticket.FirstAccountId)],[Sample(ticket.FirstAccountId)],net,"fixture-load",start,ct);
            durations[i]=Stopwatch.GetElapsedTime(watch).TotalMilliseconds;
            if(exact&&result==RankedQueueWrite.AlreadyRecorded)Interlocked.Increment(ref replay);
            else if(!exact&&result==RankedQueueWrite.Conflict)Interlocked.Increment(ref conflict);
            else throw new InvalidOperationException("Ranked durable claim unexpectedly changed under load.");
        });
        wall.Stop();Array.Sort(durations);
        assert(replay==5000&&conflict==5000,"10,000 actual database enqueue attempts: exact replay and competing claims");
        Console.WriteLine(FormattableString.Invariant($"RANKED_DB_LOAD attempts={attempts} workers={parallelism} replay={replay} conflict={conflict} elapsed_ms={wall.Elapsed.TotalMilliseconds:F0} p50_ms={durations[attempts/2-1]:F2} p95_ms={durations[(int)(attempts*.95)-1]:F2} isolated=true"));
        var matchIds=new HashSet<Guid>();
        var reservationIds=new List<Guid>();
        for(int group=0;group<groups;group++)
        {
            var roster=tickets.Skip(group*4).Take(4).ToArray();
            // All timing is fixture time, independent of runner duration.
            var opened=start.AddSeconds(2);var window=TimeSpan.FromSeconds(20);
            var clock=new Clock(opened.AddSeconds(2));
            var proposal=RankedCandidateSelection.Propose(roster,opened,null,_=>0m)
                ??throw new InvalidOperationException("fixture candidate");
            Guid reservation=Guid.NewGuid(),candidate=Guid.NewGuid(),server=Guid.NewGuid();
            reservationIds.Add(reservation);
            var ready=new PostgresRankedReadyStore(cs);
            var check=await ready.ReserveAsync(proposal,candidate,reservation,server,"fixture-load-v1",opened,window)
                ??throw new InvalidOperationException("fixture reservation");
            foreach(var ticket in roster)
                check=await ready.RespondAsync(reservation,check.Fence,check.Revision,ticket.FirstAccountId,ticket.TicketId,
                    Guid.NewGuid(),RankedReadyDecision.Ready,opened.AddSeconds(1))
                    ??throw new InvalidOperationException("fixture response");
            var prepared=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Task.Run(()=>
                new RankedSessionAllocator(cs,[server],clock).Allocate(check,reservation,check.Fence,check.Revision))));
            var assignment=prepared[0];
            assert(prepared.All(x=>x.MatchId==assignment.MatchId&&x.State=="prepared")&&
                matchIds.Add(assignment.MatchId)&&assignment.Seats.Select(s=>s.AccountId).ToHashSet().SetEquals(roster.Select(x=>x.FirstAccountId)),
                "four independently restarted allocators produce one exact prepared roster");
            var allocator=new RankedSessionAllocator(cs,[server],clock);
            var pending=allocator.RequestQueueReturn(candidate,assignment.MatchId,RankedReturnReason.WorkerRejected);
            var pre=new RankedQueueReturnReconciler(new RankedSessionAllocator(cs,[server],clock),new PostgresRankedReadyStore(cs),clock);
            assert(await pre.ReconcileAsync(pending)==null,"definitive failed pre-start worker cannot bypass common Ready deadline");
            clock.Current=opened+window;
            // Alternate restart boundaries: before expiry or after durable expiry but before ack.
            if(group%2==0)
                assert(await new PostgresRankedReadyStore(cs).ExpireAsync(reservation,check.Fence,check.Revision,clock.Current)
                    is {Status:RankedReadyStatus.Expired},"durable ticket restore before simulated worker loss");
            var resumed=await Task.WhenAll(Enumerable.Range(0,2).Select(_=>Task.Run(async()=>
                await new RankedQueueReturnReconciler(new RankedSessionAllocator(cs,[server],clock),
                    new PostgresRankedReadyStore(cs),clock).ReconcileAsync(pending))));
            assert(resumed.All(x=>x is {State:"returned"}&&x.MatchId==assignment.MatchId),
                "workers recover at either restart seam and lost acknowledgement replays");
        }
        async Task<long> Count(string sql)
        {
            await using var query=new NpgsqlCommand(sql,db);
            query.Parameters.AddWithValue("ids",players);query.Parameters.AddWithValue("tickets",tickets.Select(t=>t.TicketId).ToArray());
            query.Parameters.AddWithValue("matches",matchIds.ToArray());query.Parameters.AddWithValue("at",start);
            return (long)(await query.ExecuteScalarAsync())!;
        }
        assert(await Count("SELECT count(*) FROM ranked_queue_claims_v1 WHERE account_id=ANY(@ids)")==players.Length&&
            await Count("SELECT count(*) FROM ranked_queue_tickets_v1 WHERE ticket_id=ANY(@tickets) AND state='queued' AND reservation_id IS NULL AND enqueued_at=@at")==tickets.Length&&
            await Count("SELECT count(*) FROM ranked_active_allocation_claims_v1 WHERE account_id=ANY(@ids)")==0&&
            await Count("SELECT count(*) FROM recorded_matches WHERE id=ANY(@matches)")==0,
            "all original wait history restored, no duplicate claims or ghost active matches");
        foreach(var ticket in tickets)assert(await queue.CancelQueuedAsync(ticket.FirstAccountId,ticket.TicketId),"release synthetic ticket");
        Console.WriteLine("PASS: S12-W05-T02 actual isolated PostgreSQL 10k requests, bounded concurrent worker instances, ten allocation/recovery groups and zero ghost starts");
    }
}
