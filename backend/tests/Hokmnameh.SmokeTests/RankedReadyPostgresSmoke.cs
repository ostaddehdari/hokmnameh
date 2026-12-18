using Hokmnameh.Api;
using Npgsql;

internal static class RankedReadyPostgresSmoke
{
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var parsed=new NpgsqlConnectionStringBuilder(cs);
        if(parsed.Database!="hokmnameh_ci"||(parsed.Host!="localhost"&&parsed.Host!="127.0.0.1"))
        {Console.WriteLine("NOT EXECUTED: Ready fixture requires disposable loopback hokmnameh_ci.");return;}
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var queue=new PostgresRankedQueueStore(cs);var ready=new PostgresRankedReadyStore(cs);
        var players=Enumerable.Range(0,4).Select(_=>Guid.NewGuid()).ToArray();
        var net=new RankedNetworkPolicy("fixture",TimeSpan.FromMinutes(2),2,100,30,.05);
        const string region="fixture";
        var window=TimeSpan.FromSeconds(25);
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync();
        foreach(var p in players)
        {
            await using var add=new NpgsqlCommand("INSERT INTO accounts(id) VALUES(@id)",c);
            add.Parameters.AddWithValue("id",p);await add.ExecuteNonQueryAsync();
        }
        RankedAdmissionSubject Subject(Guid p)=>new(p,true,true,true,false,new RankedSkill(100,.1),RankedParticipation.None,true);
        RankedNetworkSnapshot Sample(Guid p)=>new(p,region,now,5,40,5,.01);
        var tickets=players.Select(p=>new RankedQueueTicket(Guid.NewGuid(),p,null,now,true)).ToArray();
        foreach(var t in tickets)
            assert(await queue.EnqueueAsync(t.FirstAccountId,t.TicketId,null,null,[Subject(t.FirstAccountId)],[Sample(t.FirstAccountId)],net,region,now)==RankedQueueWrite.Appended,
                "queued synthetic Solo");
        var proposal=RankedCandidateSelection.Propose(tickets,now,null,_=>0m)??throw new InvalidOperationException("fixture proposal");
        Guid reservation=Guid.NewGuid(),candidate=Guid.NewGuid(),server=Guid.NewGuid();
        Task<RankedReadyCheck?> Reserve()=>ready.ReserveAsync(proposal,candidate,reservation,server,"fixture-policy",now,window);
        var concurrent=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Reserve()));
        var check=concurrent[0]??throw new InvalidOperationException("reservation missing");
        assert(concurrent.All(x=>x is {Revision:0,Status:RankedReadyStatus.Pending}&&x.Fence==check.Fence),
            "four reservation retries return same persisted fence");
        assert(await ready.ReserveAsync(proposal,Guid.NewGuid(),Guid.NewGuid(),server,"fixture-policy",now,window) is null,
            "intersecting reservation cannot double-claim players");
        assert(!await queue.CancelQueuedAsync(players[0],tickets[0].TicketId),"reserved ticket is not cancellable as queued");
        var receipt=Guid.NewGuid();
        assert(await ready.RespondAsync(reservation,check.Fence+1,0,players[0],tickets[0].TicketId,receipt,RankedReadyDecision.Ready,now.AddSeconds(1)) is null,
            "stale fence rejected");
        var replies=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>ready.RespondAsync(reservation,check.Fence,0,
            players[0],tickets[0].TicketId,receipt,RankedReadyDecision.Ready,now.AddSeconds(1))));
        assert(replies.All(x=>x is {Revision:1,ReadyCount:1}),"exact four concurrent Ready retries append once");
        var restarted=new PostgresRankedReadyStore(cs);check=await restarted.ReadInternalAsync(reservation)??throw new InvalidOperationException("restore missing");
        for(int i=1;i<3;i++)
            check=await restarted.RespondAsync(reservation,check.Fence,check.Revision,players[i],tickets[i].TicketId,Guid.NewGuid(),
                RankedReadyDecision.Ready,now.AddSeconds(2+i))??throw new InvalidOperationException("ready reply missing");
        assert(check.ReadyCount==3&&check.ToAllocatorCandidate(reservation,check.Fence,check.Revision,now.AddSeconds(6)) is null,
            "three committed responses cannot start allocation");
        var expired=await restarted.ExpireAsync(reservation,check.Fence,check.Revision,now+window);
        assert(expired is {Status:RankedReadyStatus.Expired}&&expired.ReadyTicketsToReturn().Count==3,"timeout returns three intact ready tickets");
        await using(var verify=new NpgsqlCommand("""
            SELECT count(*) FROM ranked_queue_tickets_v1 t JOIN ranked_queue_claims_v1 q USING(ticket_id)
            WHERE t.ticket_id=ANY(@ids) AND t.state='queued' AND t.reservation_id IS NULL AND t.enqueued_at=@age
            """,c))
        {
            verify.Parameters.AddWithValue("ids",tickets.Select(t=>t.TicketId).ToArray());
            verify.Parameters.AddWithValue("age",now);
            assert((long)(await verify.ExecuteScalarAsync())! ==3,"returned tickets keep original enqueue time; fourth claim released");
        }
        var later=now.AddSeconds(26);
        var fourth=tickets[3] with {TicketId=Guid.NewGuid(),EnqueuedAt=later};
        assert(await queue.EnqueueAsync(fourth.FirstAccountId,fourth.TicketId,null,null,[Subject(fourth.FirstAccountId)],
            [Sample(fourth.FirstAccountId)],net,region,later)==RankedQueueWrite.Appended,"unready player can explicitly queue again");
        var nextTickets=tickets.Take(3).Append(fourth).ToArray();
        var nextProposal=RankedCandidateSelection.Propose(nextTickets,later,null,_=>0m)!;
        var rid=Guid.NewGuid();var current=await restarted.ReserveAsync(nextProposal,Guid.NewGuid(),rid,server,"fixture-policy",later,window)
            ??throw new InvalidOperationException("reserve after timeout failed");
        assert(current.Fence>check.Fence,"new reservation monotonic fence");
        foreach(var t in nextTickets)
        {
            current=await restarted.RespondAsync(rid,current.Fence,current.Revision,t.FirstAccountId,t.TicketId,Guid.NewGuid(),
                RankedReadyDecision.Ready,later.AddSeconds(1))??throw new InvalidOperationException("response missing");
        }
        assert(current is {ReadyCount:4,Status:RankedReadyStatus.AllReady}&&
            current.ToAllocatorCandidate(rid,current.Fence,current.Revision,later.AddSeconds(2))?.Members.Count==4,
            "four authenticated responses restore candidate, no actual match start");
        // Exercise the real durable allocator against the exact persisted
        // all-ready journal, with an explicit fixture clock and registered server.
        var candidateClock=new ManualTimeProvider(later.AddSeconds(2));
        var allocator=new RankedSessionAllocator(cs,[server],candidateClock);
        bool denied=false;
        try{new RankedSessionAllocator(cs,[],candidateClock).Allocate(current,rid,current.Fence,current.Revision);}
        catch(Hokmnameh.Core.GameRuleException){denied=true;}
        assert(denied,"unregistered server cannot allocate Ready roster");
        var invented=RankedReadyCheck.Open(Guid.NewGuid(),Guid.NewGuid(),server,current.Fence+1,
            nextProposal.Lineup,nextTickets,later,window,false);
        foreach(var ticket in nextTickets)
            invented=invented.Respond(invented.ReservationId,invented.Fence,invented.Revision,
                ticket.FirstAccountId,ticket.TicketId,Guid.NewGuid(),RankedReadyDecision.Ready,later.AddSeconds(1));
        denied=false;
        try{allocator.Allocate(invented,invented.ReservationId,invented.Fence,invented.Revision);}
        catch(Hokmnameh.Core.GameRuleException){denied=true;}
        assert(denied,"fabricated all-ready object without persisted journal cannot allocate");
        var allocations=await Task.WhenAll(Enumerable.Range(0,6).Select(_=>Task.Run(()=>
            new RankedSessionAllocator(cs,[server],candidateClock).Allocate(current,rid,current.Fence,current.Revision))));
        var allocation=allocations[0];
        assert(allocations.All(x=>x.MatchId==allocation.MatchId&&x.State=="prepared"&&x.Seats.Count==4)&&
            allocation.Seats.Select(x=>x.AccountId).ToHashSet().SetEquals(players)&&allocation.RequiresCut&&
            allocation.RulesetVersion==Hokmnameh.Core.ClassicRules.ImmutableId,"six allocator contention attempts return one prepared ranked MatchId and exact roster");
        async Task<long> Count(string sql)
        {
            await using var q=new NpgsqlCommand(sql,c);q.Parameters.AddWithValue("candidate",allocation.CandidateId);
            q.Parameters.AddWithValue("match",allocation.MatchId);return (long)(await q.ExecuteScalarAsync())!;
        }
        assert(await Count("SELECT count(*) FROM ranked_active_allocation_claims_v1 WHERE candidate_id=@candidate")==4&&
            await Count("SELECT count(*) FROM recorded_matches WHERE id=@match")==0,
            "prepared allocation holds four DB claims without publishing a ghost match");
        assert(await restarted.ExpireAsync(rid,current.Fence,current.Revision,later+window)==null,
            "direct expiry cannot release an allocated or ambiguous roster");
        candidateClock.Advance(TimeSpan.FromSeconds(25));
        var pending=allocator.RequestQueueReturn(allocation.CandidateId,allocation.MatchId,RankedReturnReason.WorkerRejected);
        assert(pending.State=="return_pending"&&allocator.PendingQueueReturns().Any(x=>x.MatchId==allocation.MatchId),
            "new worker discovers durable return-pending allocation");
        denied=false;
        var returnReceipt=RankedQueueReturnReconciler.Receipt(pending);
        try{allocator.ConfirmQueueReturn(allocation.CandidateId,allocation.MatchId,returnReceipt);}
        catch(Hokmnameh.Core.GameRuleException){denied=true;}
        assert(denied&&await Count("SELECT count(*) FROM ranked_active_allocation_claims_v1 WHERE candidate_id=@candidate")==4,
            "premature return receipt cannot release allocation claims");
        var final=await restarted.ExpireAsync(rid,current.Fence,current.Revision,later+window);
        assert(final is {Status:RankedReadyStatus.Expired}&&final.ReadyTicketsToReturn().Count==4,
            "explicit failed pre-start handoff returns all intact tickets");
        // Simulate a worker crash after the queue transition but before its acknowledgement.
        // Four new worker instances discover/replay the exact same stable receipt.
        var completedReturns=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Task.Run(async()=>
            await new RankedQueueReturnReconciler(new RankedSessionAllocator(cs,[server],candidateClock),
                new PostgresRankedReadyStore(cs),candidateClock).ReconcileAsync(pending))));
        assert(completedReturns.All(x=>x is {State:"returned"}&&x.MatchId==allocation.MatchId)&&
            allocator.ConfirmQueueReturn(allocation.CandidateId,allocation.MatchId,returnReceipt).State=="returned"&&
            await Count("SELECT count(*) FROM ranked_active_allocation_claims_v1 WHERE candidate_id=@candidate")==0&&
            await Count("SELECT count(*) FROM recorded_matches WHERE id=@match")==0,"restarted workers acknowledge stable return once, release four claims, no actual match");
        assert(!allocator.PendingQueueReturns().Any(x=>x.MatchId==allocation.MatchId),"acknowledged return no longer pending");
        denied=false;
        try{allocator.ConfirmQueueReturn(allocation.CandidateId,allocation.MatchId,Guid.NewGuid());}
        catch(Hokmnameh.Core.GameRuleException){denied=true;}
        assert(denied,"changed receipt cannot replay a completed queue return");
        assert(allocator.Allocate(current,rid,current.Fence,current.Revision).MatchId==allocation.MatchId,
            "old exact committed Ready replay cannot create another MatchId");
        Console.WriteLine("PASS: S04-W05 durable Ready-to-allocation fence, one MatchId, fail-closed expiry and acknowledged return");
        assert(final is {Status:RankedReadyStatus.Expired}&&final.ReadyTicketsToReturn().Count==4,
            "pre-allocator worker timeout returns all four; no ghost start");
        foreach(var t in nextTickets) assert(await queue.CancelQueuedAsync(t.FirstAccountId,t.TicketId),"cleanup returned fixture queue");
        var duoTime=now.AddMinutes(1);
        var duoTickets=new List<RankedQueueTicket>();
        var duoParties=new List<(Guid Id,long Version)>();
        for(int j=0;j<2;j++)
        {
            var leader=players[j*2];var partner=players[j*2+1];var pid=Guid.NewGuid();var invitation=Guid.NewGuid();
            var party=await queue.CreatePartyAsync(pid,leader,duoTime)??throw new InvalidOperationException("Duo create");
            party=await queue.ApplyPartyAsync(pid,new(RankedPartyOperation.Invite,leader,party.PartyVersion,partner,invitation,TimeSpan.FromMinutes(1)),duoTime)
                ??throw new InvalidOperationException("Duo invite");
            party=await queue.ApplyPartyAsync(pid,new(RankedPartyOperation.Accept,partner,party.PartyVersion,InviteId:invitation),duoTime)
                ??throw new InvalidOperationException("Duo accept");
            var ticket=new RankedQueueTicket(Guid.NewGuid(),leader,partner,duoTime,true);
            assert(await queue.EnqueueAsync(leader,ticket.TicketId,pid,party.PartyVersion,[Subject(leader),Subject(partner)],
                [Sample(leader),Sample(partner)],net,region,duoTime)==RankedQueueWrite.Appended,"Duo queue");
            duoTickets.Add(ticket);duoParties.Add((pid,party.PartyVersion));
        }
        var dp=RankedCandidateSelection.Propose(duoTickets,duoTime,null,_=>0m)!;var dr=Guid.NewGuid();
        var dc=await restarted.ReserveAsync(dp,Guid.NewGuid(),dr,server,"fixture-policy",duoTime,window)
            ??throw new InvalidOperationException("Duo reservation");
        assert(await queue.ApplyPartyAsync(duoParties[0].Id,new(RankedPartyOperation.Leave,players[1],duoParties[0].Version),duoTime) is null,
            "Party membership cannot mutate during Ready");
        for(int i=0;i<2;i++)
            dc=await restarted.RespondAsync(dr,dc.Fence,dc.Revision,players[i],duoTickets[0].TicketId,Guid.NewGuid(),
                RankedReadyDecision.Ready,duoTime.AddSeconds(1))??throw new InvalidOperationException("Duo response");
        dc=await restarted.RespondAsync(dr,dc.Fence,dc.Revision,players[2],duoTickets[1].TicketId,Guid.NewGuid(),
            RankedReadyDecision.Decline,duoTime.AddSeconds(2))??throw new InvalidOperationException("Duo decline");
        assert(dc.Status==RankedReadyStatus.Declined&&dc.ReadyTicketsToReturn().Count==1&&
            dc.ReadyTicketsToReturn()[0].TicketId==duoTickets[0].TicketId,"decline returns only ready intact Duo with original wait");

    }
}
