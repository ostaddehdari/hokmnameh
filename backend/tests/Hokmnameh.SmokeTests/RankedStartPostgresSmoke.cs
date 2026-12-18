using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Hokmnameh.Api;
using Hokmnameh.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static class RankedStartPostgresSmoke
{
    private sealed class Clock(DateTimeOffset now):TimeProvider
    {internal DateTimeOffset Current=now;public override DateTimeOffset GetUtcNow()=>Current;}
    private sealed class Authority:IRankedStartAuthority
    {
        internal Guid Actor;
        internal RankedStartPermit? Permit;
        public Task<RankedStartPermit?> ResolveAsync(Guid actor,Guid candidateId,Guid reservationId,CancellationToken ct)=>
            Task.FromResult(actor==Actor&&Permit is { } p&&p.CandidateId==candidateId&&p.ReservationId==reservationId?p:null);
    }
    private sealed class FinalAuthority(string policy):IRankedFinalAdjudicationAuthority,IRoyalParticipationAuthority
    {
        internal bool Clear;
        internal Guid Evidence=Guid.NewGuid();
        internal RoyalParticipationPolicy? Approved;
        public Task<bool> VerifyPolicyAsync(RoyalParticipationPolicy p,CancellationToken ct)=>Task.FromResult(p==Approved);
        public Task<bool> VerifyProofAsync(RoyalParticipationProof p,CancellationToken ct)=>Task.FromResult(false);
        public Task<RankedFinalPermit?> ApproveAsync(RankedTerminalFacts facts,CancellationToken ct)=>
            Task.FromResult(Clear?new RankedFinalPermit(Evidence,policy,facts.EndedAt):null);
    }
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var cfg=new NpgsqlConnectionStringBuilder(cs);
        if(cfg.Database!="hokmnameh_ci"||cfg.Host is not("localhost" or "127.0.0.1"))return;
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());var clock=new Clock(now);
        var auth=new AuthService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["ConnectionStrings:Postgres"]=cs}).Build());
        var people=await Task.WhenAll(Enumerable.Range(0,6).Select(_=>auth.CreateGuestAsync(CancellationToken.None)));
        var users=people.Take(4).Select(p=>p.AccountId).ToArray();var authority=new Authority{Actor=people[4].AccountId};
        // Published synthetic content and policy are never production approvals.
        var policy="fixture-terminal-participation-v1";var finalAuthority=new FinalAuthority(policy);
        finalAuthority.Approved=new(policy,8500,Guid.NewGuid(),now.AddSeconds(-1));
        assert(await new RoyalParticipationStore(cs,finalAuthority).PublishAsync(finalAuthority.Approved!)==RoyalPublicationDecision.InsertRevision,
            "terminal fixture participation policy published");
        var stories=new RoyalStoryRegistryStore(cs);var registry=new PostgresRoyalRegistry(cs);
        RoyalContentApproval Approval(RoyalContentRevision k)=>new(k,Guid.NewGuid(),now);
        var ch=new RoyalCharacterDefinition(new("fixture-terminal-character","1"),new("شخصیت آزمایشی","Fixture character"),new("خیالی","Fiction"),null);
        var art=new RoyalStoryAsset(new("fixture-terminal-art","1"),"fixture_art");
        var story=new RoyalStoryDefinition(new("fixture-terminal-story","1"),new("داستان آزمایشی","Fixture story"),new("متن آزمایشی","Fixture narrative"),new("خیالی","Fiction"),ch.Key,art.Key);
        assert(stories.PublishCharacter(ch,Approval(ch.Key))==RoyalPublicationDecision.InsertRevision&&
            stories.PublishArtwork(art,Approval(art.Key))==RoyalPublicationDecision.InsertRevision&&
            stories.PublishStory(story,Approval(story.Key))==RoyalPublicationDecision.InsertRevision,"synthetic terminal story");
        var keyContent=new RoyalContentRevision("CROWN_GOLD_01","fixture-terminal-1");
        var gift=new RoyalCosmeticDefinition(new("fixture-terminal-reward","1"),RoyalCosmeticKind.Frame,"fixture_frame");
        var definition=new RoyalPublishedCollection(keyContent.Id,keyContent.Revision,RoyalCollectionDraftRegistry.Get().First().Pieces,story.Key,gift.Reference);
        assert(registry.Publish(definition,gift,Approval(keyContent))==RoyalPublicationDecision.InsertRevision&&
            new PostgresRoyalSchedule(cs).Publish(new(keyContent,new("fixture-terminal-schedule","1"),RoyalCollectionPeriod.Permanent,null,null,true),
                Approval(keyContent))==RoyalPublicationDecision.InsertRevision&&
            registry.ChangeAvailability(keyContent,authority.Actor,Guid.NewGuid(),"synthetic terminal activation",1,RoyalContentStatus.Active).Status==RoyalContentChangeStatus.Proposed,
            "synthetic terminal collection active");
        foreach(var u in users)assert(registry.Select(u,0,keyContent).Status==RoyalFocusStatus.Proposed,"fixture selects published Focus");
        var raw=DateTimeOffset.UtcNow;now=new DateTimeOffset(raw.Ticks-raw.Ticks%10,TimeSpan.Zero);clock.Current=now;
        var key=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)); // disposable synthetic audit key; never logged
        var store=PostgresMatchStore.ForRankedWorker(cs,key);var starter=new RankedSessionStarter(cs,store,authority,clock);
        var queue=new PostgresRankedQueueStore(cs);
        var tickets=users.Select(a=>new RankedQueueTicket(Guid.NewGuid(),a,null,now,true)).ToArray();
        for(int i=0;i<4;i++)assert(await queue.EnqueueAsync(users[i],tickets[i].TicketId,null,null,
            [new(users[i],true,true,true,false,new RankedSkill(100,.1),RankedParticipation.None,true)],
            [new(users[i],"fixture",now,5,40,5,.01)],new("fixture-ranked-start",TimeSpan.FromMinutes(2),2,100,30,.05),"fixture",now)==RankedQueueWrite.Appended,
            "four authenticated fixture subjects enter rank queue");
        var proposal=RankedCandidateSelection.Propose(tickets,now,null,_=>0m)!;
        var cId=Guid.NewGuid();var rId=Guid.NewGuid();var server=Guid.NewGuid();var readyStore=new PostgresRankedReadyStore(cs);
        var strategy=await readyStore.ReserveAsync(proposal,cId,rId,server,"fixture-ready-policy",now,TimeSpan.FromSeconds(30))
            ??throw new Exception("fixture reservation missing");
        var permit=new RankedStartPermit(cId,rId,server,Guid.NewGuid(),"fixture-ready-policy",30);authority.Permit=permit;
        var allocator=new RankedSessionAllocator(cs,[server],clock);
        for(int i=0;i<3;i++)
            strategy=await readyStore.RespondAsync(rId,strategy.Fence,strategy.Revision,users[i],tickets[i].TicketId,Guid.NewGuid(),RankedReadyDecision.Ready,now)
                ??throw new Exception("fixture Ready response missing");
        assert(await starter.StartAsync(authority.Actor,cId,rId)==null&&await starter.ReadOwnAsync(users[0])==null,
            "three positive answers cannot expose MATCH_STARTED");
        try{allocator.Allocate(strategy,rId,strategy.Fence,strategy.Revision);assert(false,"three Ready never allocate");}
        catch(GameRuleException){assert(true,"three Ready never allocate");}
        strategy=await readyStore.RespondAsync(rId,strategy.Fence,strategy.Revision,users[3],tickets[3].TicketId,Guid.NewGuid(),RankedReadyDecision.Ready,now)
            ??throw new Exception("fourth Ready missing");
        var allocation=allocator.Allocate(strategy,rId,strategy.Fence,strategy.Revision);
        assert(allocation.State=="prepared"&&await starter.ReadOwnAsync(users[0])==null,"prepared allocation is not public match start");
        authority.Permit=permit with{ReadyWindowSeconds=31};
        assert(await starter.StartAsync(authority.Actor,cId,rId)==null,"unapproved Ready duration cannot start");
        authority.Permit=permit;
        assert(await starter.StartAsync(users[0],cId,rId)==null,"player cannot initiate worker start");
        var races=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>starter.StartAsync(authority.Actor,cId,rId)));
        var started=races[0]??throw new Exception("ranked fixture start failed");
        assert(races.All(x=>x==started)&&started.MatchId==allocation.MatchId&&started.Event=="MATCH_STARTED",
            "concurrent worker starts yield one immutable match receipt");
        await using var db=new NpgsqlConnection(cs);await db.OpenAsync();
        async Task<long> Count(string sql)
        {
            await using var cmd=new NpgsqlCommand(sql,db);cmd.Parameters.AddWithValue("m",started.MatchId);
            return (long)(await cmd.ExecuteScalarAsync())!;
        }
        assert(await Count("SELECT count(*) FROM recorded_matches WHERE id=@m AND game_mode='ranked' AND audit_sequence=0")==1&&
            await Count("SELECT count(*) FROM ranked_match_starts_v1 WHERE match_id=@m")==1&&
            await Count("SELECT count(*) FROM match_participants WHERE match_id=@m")==4&&
            await Count("SELECT count(*) FROM royal_match_focus_v1 WHERE match_id=@m")==4&&
            await Count("SELECT count(*) FROM match_room_checkpoints_v1 WHERE match_id=@m AND pending_round=1 AND requires_cut AND game_mode='ranked'")==1,
            "atomic match, four humans, frozen Focus, encrypted Cut checkpoint and one start receipt");
        try{allocator.RequestQueueReturn(cId,allocation.MatchId,RankedReturnReason.WorkerRejected);assert(false,"started match cannot return queue");}
        catch(GameRuleException){assert(true,"started match cannot return queue");}
        try{_ = new PostgresMatchStore(cs,key,"ranked");assert(false,"public store cannot create ranked");}
        catch(ArgumentException){assert(true,"public store cannot create ranked");}
        try{_ = new GameRoom(Guid.NewGuid(),"AABBCCDD","ranked",users[0],30,ClassicRules.ImmutableId);assert(false,"public room cannot create ranked");}
        catch(GameRuleException){assert(true,"public room cannot create ranked");}
        var seatOwners=allocation.Seats.OrderBy(x=>x.Seat).Select(x=>people.Single(p=>p.AccountId==x.AccountId)).ToArray();
        assert(await starter.ReadOwnAsync(people[5].AccountId,started.MatchId)==null&&
            await starter.ReadOwnAsync(seatOwners[0].AccountId)==started,"own start is authenticated-seat scoped");
        var before=store.LoadRecovery(started.MatchId)??throw new Exception("sealed Cut not recoverable");
        using(before.Bundle)using(before.Pending)
            assert(before.Pending?.CommitmentHex==started.FirstCommitment&&before.Checkpoint.Seats.All(x=>x.HasValue),
                "restart restores same sealed first-round commitment");
        var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Development"});
        b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{["ConnectionStrings:Postgres"]=cs,
            ["Hokm:AuditKeyBase64"]=key,["Hokm:Ranked:DevelopmentStartEnabled"]="true"});
        b.Services.AddSingleton<AuthService>();b.Services.AddSingleton<TimeProvider>(clock);b.Services.AddSingleton<IRankedStartAuthority>(authority);
        b.Services.ConfigureHttpJsonOptions(o=>o.SerializerOptions.IncludeFields=true);
        b.Services.AddRateLimiter(o=>o.AddFixedWindowLimiter("authenticated-command",l=>{l.PermitLimit=100;l.Window=TimeSpan.FromMinutes(1);l.QueueLimit=0;}));
        var action=Guid.NewGuid();var cut=new{cutIndex=17,actionId=action,stateVersion=0L};
        await using(var host=b.Build())
        {
            host.UseRouting();host.UseRateLimiter();assert(host.MapGroup("/hokmnameh").MapDevelopmentRankedStart(host),"explicit Development start pilot");
            await host.StartAsync();
            try
            {
                using var http=new HttpClient{BaseAddress=new Uri(host.Urls.Single())};const string root="/hokmnameh/api/v1/ranked/session/pilot";
                string room=root+"/"+started.MatchId;
                async Task<(int Code,JsonElement Data)> Send(GuestIdentity player,HttpMethod method,string path,object? data=null)
                {
                    using var req=new HttpRequestMessage(method,path);req.Headers.Authorization=new("Bearer",player.AccessToken);
                    if(data!=null)req.Content=JsonContent.Create(data);
                    using var res=await http.SendAsync(req);var body=await res.Content.ReadAsStringAsync();
                    JsonElement json=default;
                    if(!string.IsNullOrEmpty(body)&&res.Content.Headers.ContentType?.MediaType=="application/json")
                    {using var doc=JsonDocument.Parse(body);json=doc.RootElement.Clone();}
                    return((int)res.StatusCode,json);
                }
                assert((await Send(people[4],HttpMethod.Post,root+"/staff/start",new{candidateId=cId,reservationId=rId})).Code==200&&
                    (await Send(seatOwners[0],HttpMethod.Post,root+"/staff/start",new{candidateId=cId,reservationId=rId})).Code==409,
                    "staff-only exact start replay through loopback API");
                using var denied=await http.GetAsync(root+"/own");assert((int)denied.StatusCode==401,"ranked own start requires bearer");
                assert((await Send(people[5],HttpMethod.Get,room+"/state")).Code==404,"outsider cannot view ranked state");
                var own=await Send(seatOwners[3],HttpMethod.Get,root+"/own");
                assert(own.Code==200&&own.Data.GetProperty("firstCommitment").GetString()==started.FirstCommitment,"seat receives immutable E04 commitment before cut");
                var state=await Send(seatOwners[3],HttpMethod.Get,room+"/state");
                assert(state.Code==200&&state.Data.GetProperty("room").GetProperty("mode").GetString()=="ranked"&&
                    state.Data.GetProperty("room").GetProperty("playerCount").GetInt32()==4&&
                    state.Data.GetProperty("seatControls").EnumerateArray().All(x=>x.GetString()=="human")&&
                    state.Data.GetProperty("isYourCut").GetBoolean()&&state.Data.GetProperty("game").ValueKind==JsonValueKind.Null,
                    "four humans and no pre-start/practice bots or leaked hand");
                assert((await Send(seatOwners[0],HttpMethod.Post,room+"/cut",cut)).Code==403,"wrong cutter rejected");
                var initial=await Send(seatOwners[3],HttpMethod.Post,room+"/cut",cut);
                assert(initial.Code==200&&initial.Data.GetProperty("stateVersion").GetInt64()==3&&
                    initial.Data.GetProperty("game").GetProperty("hand").GetArrayLength()==5&&
                    initial.Data.GetProperty("game").GetProperty("shuffleCommitment").GetString()==started.FirstCommitment,
                    "E04 selected cut and initial five cards with committed seed");
                var trump=await Send(seatOwners[0],HttpMethod.Post,room+"/trump",new{suit=1,actionId=Guid.NewGuid(),stateVersion=3});
                assert(trump.Code==200&&trump.Data.GetProperty("stateVersion").GetInt64()==6&&
                    trump.Data.GetProperty("game").GetProperty("hand").GetArrayLength()==13,"E04 5+4+4 staged dealing");
                var leave=await Send(seatOwners[2],HttpMethod.Post,room+"/leave",new{controlEpoch=0,actionId=Guid.NewGuid()});
                assert(leave.Code==200&&leave.Data.GetProperty("yourControl").GetString()=="replacement-bot",
                    "only committed E02 departure creates replacement control after start");
                var reclaim=await Send(seatOwners[2],HttpMethod.Post,room+"/reclaim",new{controlEpoch=1,actionId=Guid.NewGuid()});
                assert(reclaim.Code==200&&reclaim.Data.GetProperty("yourControl").GetString()=="human","E02 reclaim restores original human seat");
            }
            finally{await host.StopAsync();}
        }
        var producer=new RankedTerminalProducer(cs,store,finalAuthority);
        assert(await producer.FinalizeAsync(started.MatchId)==null,"nonterminal replay cannot issue RankedMatchAdjudicated");
        var recovered=store.LoadRecovery(started.MatchId)??throw new Exception("post-deal ranked restore missing");
        using(recovered.Bundle)
        {
            var game=GameRoom.RestoreConsistent(recovered.Checkpoint,recovered.Bundle,store,30,recovered.Pending,clock);
            assert(game.Cut(seatOwners[3].AccountId,new(17,action,0)).Replayed&&
                recovered.Bundle.Events.Count==8&&recovered.Bundle.Rounds.Single().Commitment==started.FirstCommitment,
                "restart replays exact E04 cut, deal and control history without another event");
            // Drive a real complete game using only committed versioned human
            // commands (offline fixture seats). The earlier explicit leave is
            // still in immutable history even after reclaim.
            var jsonOptions=new JsonSerializerOptions(JsonSerializerDefaults.Web){IncludeFields=true};
            JsonElement State(int seat)=>JsonSerializer.SerializeToElement(game.State(seatOwners[seat].AccountId),jsonOptions);
            int steps=0;
            while(steps++<1000)
            {
                var state=State(0);var snapshot=state.GetProperty("game");
                int phase=snapshot.ValueKind==JsonValueKind.Null?(int)GamePhase.Waiting:snapshot.GetProperty("phase").GetInt32();
                if(phase==(int)GamePhase.Finished)break;
                clock.Current=clock.Current.AddTicks(10);
                long version=state.GetProperty("stateVersion").GetInt64();
                if(state.GetProperty("cutStateVersion").ValueKind!=JsonValueKind.Null)
                {
                    int seat=Enumerable.Range(0,4).Single(i=>State(i).GetProperty("isYourCut").GetBoolean());
                    game.Cut(seatOwners[seat].AccountId,new(17,Guid.NewGuid(),version));continue;
                }
                if(phase==(int)GamePhase.Waiting){assert(game.Tick(),"terminal fixture opens next sealed round");continue;}
                int actor=phase==(int)GamePhase.ChoosingTrump?snapshot.GetProperty("hakem").GetInt32():snapshot.GetProperty("turn").GetInt32();
                if(phase==(int)GamePhase.ChoosingTrump)
                    game.ChooseTrump(seatOwners[actor].AccountId,new VersionedTrumpRequest(1,Guid.NewGuid(),version));
                else
                {
                    var view=State(actor).GetProperty("game");var hand=view.GetProperty("hand").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
                    int card=ClassicRules.LegalCards(hand,view.GetProperty("ledSuit").GetInt32())[0];
                    game.Play(seatOwners[actor].AccountId,new VersionedPlayRequest(card,Guid.NewGuid(),version));
                }
            }
            assert(steps<1000&&State(0).GetProperty("game").GetProperty("phase").GetInt32()==(int)GamePhase.Finished,
                "actual committed ranked match reaches final winner");
            game.DisconnectActorSockets();
        }
        assert(await producer.FinalizeAsync(started.MatchId)==null&&
            await Count("SELECT count(*) FROM ranked_match_adjudications_v1 WHERE match_id=@m")==0,
            "completed rules replay pending independent approval cannot issue final result");
        finalAuthority.Clear=true;
        var final=await producer.FinalizeAsync(started.MatchId)??throw new Exception("terminal fixture final receipt unavailable");
        assert(final.Event=="RankedMatchAdjudicated"&&final.BotEverControlledSeat&&
            final.Result.Seats.Count(s=>s.ParticipationApproved&&!s.DeliberateLeave)==3&&
            final.Result.Seats.Single(s=>s.DeliberateLeave).AccountId==seatOwners[2].AccountId&&
            await Count("SELECT count(*) FROM royal_participation_receipts_v1 WHERE match_id=@m")==1&&
            await Count("SELECT count(*) FROM ranked_match_adjudications_v1 WHERE match_id=@m")==1,
            "actual replay binds four humans, terminal winner, participation proof and permanent explicit-leave exclusion");
        finalAuthority.Clear=false;
        assert((await producer.FinalizeAsync(started.MatchId))?.Result.ResultId==final.Result.ResultId,
            "durable terminal replay uses prior exact result without reapproval");
        // Read the real stored, audit-bound terminal receipt. It contains bot
        // takeover; shadow MMR must exclude it rather than use its cup result.
        await using(var shadowTx=await db.BeginTransactionAsync())
        {
            var shadowReceipt=RankedTerminalProducer.ReadForShadow(db,shadowTx,started.MatchId);
            var shadow=RankedSkillShadowReplay.Run(new("synthetic-terminal-shadow",100,1,20,.9,1,.1),
                final.Result.Seats.Select(s=>new RankedSkillShadowSeed(s.AccountId,new(0,10),final.Result.StartedAt)).ToArray(),
                [new(shadowReceipt!,Guid.NewGuid(),true)]);
            assert(shadowReceipt?.Result.ResultId==final.Result.ResultId&&shadow is {Applied:0,Excluded:1,BrierScore:null},
                "S07-W01-T02 actual persisted terminal bot takeover excluded from independent shadow MMR");
            assert(RankedTerminalProducer.ReadForShadow(db,shadowTx,Guid.NewGuid())==null,"no legacy or missing terminal receipt accepted");
            await shadowTx.RollbackAsync();
        }
        var season=RankedSeasonPolicy.WindowContaining(final.Result.StartedAt);
        async Task<object?> Scalar(string sql,params (string Name,object Value)[] args)
        {await using var q=new NpgsqlCommand(sql,db);foreach(var a in args)q.Parameters.AddWithValue(a.Name,a.Value);return await q.ExecuteScalarAsync();}
        const string defaultRating="synthetic-club-rating-v1",reviewPolicy="fixture-terminal-review";
        await Scalar("INSERT INTO ranked_rating_seasons_v1(season_id,starts_at,ends_before,policy_version) VALUES(@s,@at,@end,@p) ON CONFLICT DO NOTHING",
            ("s",season.Id),("at",season.StartsAt),("end",season.EndsBefore),("p",defaultRating));
        string ratingPolicy=(string)(await Scalar("SELECT policy_version FROM ranked_rating_seasons_v1 WHERE season_id=@s",("s",season.Id)))!;
        foreach(var a in users)await Scalar("INSERT INTO ranked_rating_ladders_v1(season_id,account_id,cups) VALUES(@s,@a,100) ON CONFLICT DO NOTHING",("s",season.Id),("a",a));
        var changes=new List<RankedRatingChange>();
        foreach(var seat in final.Result.Seats)
        {
            int cups=(int)(await Scalar("SELECT cups FROM ranked_rating_ladders_v1 WHERE season_id=@s AND account_id=@a",("s",season.Id),("a",seat.AccountId)))!;
            changes.Add(new(seat.AccountId,cups,cups+(seat.Team==final.Result.WinningTeam?5:-5)));
        }
        var settlement=new RankedSettlementInput(final.Result,final.BotEverControlledSeat,
            RankedRatingReceipt.FromAdjudicatedMatch(final.Result.MatchId,final.Result.ResultId,season,ratingPolicy,changes),
            "fixture-terminal-coin",2,30,reviewPolicy,final.Result.Seats.Select(s=>new RankedSettlementSeatEvidence(s.AccountId,Guid.NewGuid(),
                new(Guid.NewGuid(),final.Result.MatchId,final.Result.ResultId,s.AccountId,reviewPolicy,RoyalReviewSignal.BotSubstitution,
                    RoyalReviewDisposition.Cleared,final.Result.AdjudicatedAt))).ToArray(),ParticipationPolicy:policy);
        var coordinator=new RankedSettlementCoordinator(cs);
        assert((await coordinator.ApplyAsync(settlement with{ParticipationPolicy=null})).Status==RankedSettlementStatus.Conflict&&
            (await coordinator.ApplyAsync(settlement with{BotEverControlledSeat=false})).Status==RankedSettlementStatus.Conflict&&
            (await coordinator.ApplyAsync(settlement with{Result=final.Result with{Seats=final.Result.Seats.Select(s=>s with{DeliberateLeave=false,ParticipationApproved=true}).ToArray()}})).Status==RankedSettlementStatus.Conflict,
            "actual start requires official adjudication, exact policy, participation and bot evidence");
        int winners=final.Result.Seats.Count(s=>s.Team==final.Result.WinningTeam&&s.ParticipationApproved);
        var outcome=await coordinator.ApplyAsync(settlement);
        assert(outcome.Status==RankedSettlementStatus.Committed&&outcome.RoyalAwards==winners&&outcome.WalletPosts==0&&
            await Count("SELECT count(*) FROM royal_piece_awards_v1 WHERE match_id=@m")==winners&&
            (await coordinator.ApplyAsync(settlement)).Status==RankedSettlementStatus.Replay,
            "real ranked adjudication settles exactly one piece per eligible winner, no bot coin, replay no duplicates");
        foreach(var user in users)
        {
            assert(await queue.ReadOwnAsync(user)==null&&await starter.ReadOwnAsync(user)==null,
                "settled match no longer owns active queue or allocation claim");
            assert(await starter.ReadOwnAsync(user,started.MatchId)==started,"historical start remains own-account readable");
        }
        assert(await Scalar("SELECT count(*) FROM ranked_queue_tickets_v1 WHERE reservation_id=@r AND state='completed'",("r",rId)) is long done&&done==4,
            "consumed four solo tickets preserved as completed, not cancelled");
        async Task<RankedQueueWrite> EnterAgain(Guid account,Guid ticket)
        {
            var retryAt=now.AddSeconds(31);
            return await queue.EnqueueAsync(account,ticket,null,null,
                [new(account,true,true,true,false,new RankedSkill(100,.1),RankedParticipation.None,true)],
                [new(account,"fixture",retryAt,5,40,5,.01)],
                new("fixture-ranked-start",TimeSpan.FromMinutes(2),2,100,30,.05),"fixture",retryAt);
        }
        assert(await EnterAgain(users[0],tickets[0].TicketId)==RankedQueueWrite.Conflict,
            "completed ticket cannot be reused");
        var nextTickets=users.Select(_=>Guid.NewGuid()).ToArray();
        var reentries=await Task.WhenAll(Enumerable.Range(0,4).Select(i=>EnterAgain(users[i],nextTickets[i])));
        assert(reentries.All(x=>x==RankedQueueWrite.Appended),"same four accounts can actually reenter after terminal settlement");
        assert(await EnterAgain(users[0],Guid.NewGuid())==RankedQueueWrite.Conflict&&
            await EnterAgain(users[0],nextTickets[0])==RankedQueueWrite.AlreadyRecorded,
            "new admission is still exclusive and exact retry is idempotent");
        assert((await coordinator.ApplyAsync(settlement)).Status==RankedSettlementStatus.Replay,
            "old settlement replay after new admission is a read-only replay");
        for(int i=0;i<4;i++)
            assert((await queue.ReadOwnAsync(users[i]))?.TicketId==nextTickets[i]&&
                await starter.ReadOwnAsync(users[i],started.MatchId)==started,
                "old settlement keeps fresh claim and historical result");
        var lastQuarter=RankedSeasonPolicy.WindowContaining(now.AddMonths(-3));
        await Scalar("INSERT INTO ranked_rating_seasons_v1(season_id,starts_at,ends_before,policy_version) VALUES(@s,@at,@end,@p) ON CONFLICT DO NOTHING",
            ("s",lastQuarter.Id),("at",lastQuarter.StartsAt),("end",lastQuarter.EndsBefore),("p",defaultRating));
        await Scalar("INSERT INTO ranked_rating_ladders_v1(season_id,account_id,cups) VALUES(@s,@a,42) ON CONFLICT DO NOTHING",
            ("s",lastQuarter.Id),("a",users[0]));
        var playerStatus=new RankedPlayerStatusStore(cs);
        for(int i=0;i<4;i++)
        {
            var read=await playerStatus.ReadAsync(users[i],now.AddSeconds(31),true);
            int expectedCups=changes.Single(x=>x.AccountId==users[i]).CupsAfter;
            var won=final.Result.Seats.Single(x=>x.AccountId==users[i]).Team==final.Result.WinningTeam;
            assert(read is {CurrentSeason:{HasCups:true,SettledMatches:1} current}&&current.Cups==expectedCups&&current.Wins==(won?1:0)&&
                read.Queue.TicketId==nextTickets[i]&&read.RecentSeasons.Length==(i==0?1:0)&&
                (i!=0||read.RecentSeasons[0].Cups==42),"own current cups, official win count and private prior-season report from real settlement");
        }
        Console.WriteLine("PASS: S07-W02-T03 actual ranked settlement drives own cup and season report, no cross-account history");
        Console.WriteLine("PASS: completed ranked match retires active claims without deleting history; four actual reentries and replay isolation");
        Console.WriteLine("PASS: S08-W05-T01 authoritative terminal E04 replay, explicit approval, exact participation and real Royal settlement");
        clock.Current=now.AddSeconds(31);
        assert(await starter.StartAsync(authority.Actor,cId,rId)==started&&
            await readyStore.ExpireAsync(rId,strategy.Fence,strategy.Revision,clock.Current)==null,
            "post-deadline exact start replay and no expired queue return");
        Console.WriteLine("PASS: S04-W05-T02/T03 S07-W06-T02 committed four-Ready ranked start, durable E04 cut/deal and private E02 commands");
    }
}
