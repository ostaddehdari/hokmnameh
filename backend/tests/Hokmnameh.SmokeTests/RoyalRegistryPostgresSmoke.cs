using Hokmnameh.Api;
using Npgsql;
using Microsoft.Extensions.Configuration;

internal static class RoyalRegistryPostgresSmoke
{
    internal static async Task RunAsync(string cs,Action<bool,string> assert)
    {
        var config=new NpgsqlConnectionStringBuilder(cs);
        if(config.Database!="hokmnameh_ci"||config.Host is not("localhost" or "127.0.0.1"))return;
        var drafts=RoyalCollectionDraftRegistry.Get();
        assert(drafts.Select(x=>x.Pieces.Count).SequenceEqual(new[]{12,6,8,10})&&
            drafts.Skip(1).All(x=>x.ProposedSize)&&drafts.SelectMany(x=>x.Pieces).Distinct().Count()==36,
            "logical draft pieces and proposed portrait sizes");
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var storyStore=new RoyalStoryRegistryStore(cs);var store=new PostgresRoyalRegistry(cs);
        RoyalContentApproval Approval(RoyalContentRevision key)=>new(key,Guid.NewGuid(),now);
        var ch=new RoyalCharacterDefinition(new("fixture-registry-character","1"),new("شخصیت آزمایشی","Fixture character"),new("خیالی","Fiction"),null);
        var art=new RoyalStoryAsset(new("fixture-registry-art","1"),"fixture_art");
        var story=new RoyalStoryDefinition(new("fixture-registry-story","1"),new("داستان آزمایشی","Fixture story"),new("متن آزمایشی","Fixture narrative"),new("خیالی","Fiction"),ch.Key,art.Key);
        assert(storyStore.PublishCharacter(ch,Approval(ch.Key))==RoyalPublicationDecision.InsertRevision&&
            storyStore.PublishArtwork(art,Approval(art.Key))==RoyalPublicationDecision.InsertRevision&&
            storyStore.PublishStory(story,Approval(story.Key))==RoyalPublicationDecision.InsertRevision,"approved fixture story references");
        var k1=new RoyalContentRevision("CROWN_GOLD_01","fixture-registry-1");var k2=k1 with {Revision="fixture-registry-2"};
        var reward=new RoyalCosmeticDefinition(new("fixture-registry-reward","1"),RoyalCosmeticKind.Frame,"fixture_frame");
        var reward2=reward with {Reference=new("fixture-registry-reward","2")};
        var d1=new RoyalPublishedCollection(k1.Id,k1.Revision,drafts[0].Pieces,story.Key,reward.Reference);
        var d2=new RoyalPublishedCollection(k2.Id,k2.Revision,drafts[0].Pieces,story.Key,reward2.Reference);
        var a1=Approval(k1);var a2=Approval(k2);
        assert(store.Publish(d1,reward,default)==RoyalPublicationDecision.Conflict&&store.Read(k1)==null,"no draft auto-publication");
        assert(store.Publish(d1,reward,a1)==RoyalPublicationDecision.InsertRevision&&
            store.Publish(d1,reward,a1)==RoyalPublicationDecision.ExactReplay,"exact immutable publication replay");
        var changed=new RoyalPublishedCollection(k1.Id,k1.Revision,drafts[0].Pieces.Reverse(),story.Key,reward.Reference);
        assert(store.Publish(changed,reward,a1)==RoyalPublicationDecision.Conflict&&
            store.Publish(d1,reward with {AssetKey="different"},a1)==RoyalPublicationDecision.Conflict,
            "same published revision cannot alter pieces or reward");
        assert(storyStore.PublishStory(story with {Narrative=new("تغییر","Changed")},Approval(story.Key))==RoyalPublicationDecision.Conflict,
            "same story revision cannot change");
        assert(store.Publish(d2,reward2,a2)==RoyalPublicationDecision.InsertRevision&&store.Read(k1)?.Definition.OrderedPieces.Count==12,
            "new revision keeps old definition");
        var scheduleStore=new PostgresRoyalSchedule(cs);
        var schedulePolicy=new RoyalContentRevision("fixture-schedule-policy","1");
        RoyalCollectionSchedule Permanent(RoyalContentRevision key)=>new(key,schedulePolicy,RoyalCollectionPeriod.Permanent,null,null,true);
        var s1=Approval(k1);var s2=Approval(k2);
        assert(scheduleStore.Publish(Permanent(k1),s1)==RoyalPublicationDecision.InsertRevision&&scheduleStore.Publish(Permanent(k1),s1)==RoyalPublicationDecision.ExactReplay&&
            scheduleStore.Publish(Permanent(k2),s2)==RoyalPublicationDecision.InsertRevision,"approved permanent schedules immutable");
        var admin=Guid.NewGuid();
        RoyalContentChangeStatus Change(RoyalContentRevision key,long version,RoyalContentStatus status,Guid? evidence=null)=>
            store.ChangeAvailability(key,admin,evidence??Guid.NewGuid(),"synthetic lifecycle rehearsal",version,status).Status;
        assert(store.Read(k1) is {Paused:true,AvailabilityVersion:1}&&store.Read(k2) is {Paused:true,AvailabilityVersion:1},
            "publication starts paused; approval is not activation");
        assert(Change(k1,1,RoyalContentStatus.Active)==RoyalContentChangeStatus.Proposed&&
            Change(k2,1,RoyalContentStatus.Active)==RoyalContentChangeStatus.Proposed,"explicit audited fixture activation");
        await RoyalFocusHttpSmoke.RunAsync(cs,k1,k2,assert);
        var auth=new AuthService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["ConnectionStrings:Postgres"]=cs}).Build());
        var identities=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>auth.CreateGuestAsync(CancellationToken.None)));
        var players=identities.Select(x=>x.AccountId).ToArray();var player=players[0];
        using var c=new NpgsqlConnection(cs);c.Open();
        // Read and access use the supplied authority time, not the mere
        // existence of a later published schedule. Equality is inclusive.
        using(var tx=c.BeginTransaction())
        {
            assert(PostgresRoyalSchedule.Read(c,tx,k1,s1.ApprovedAt.AddTicks(-10))==null&&
                PostgresRoyalSchedule.Access(c,tx,player,k1,s1.ApprovedAt.AddTicks(-10),false)==RoyalSeasonalAccess.Unavailable&&
                PostgresRoyalSchedule.Access(c,tx,player,k1,s1.ApprovedAt,false)==RoyalSeasonalAccess.Open,
                "no access before schedule approval; exact approval boundary allowed");
            tx.Rollback();
        }
        // A malformed persisted approval must be refused even if the
        // immutable schedule row has otherwise valid permanent shape.
        // This extra collection is unpublished for access (no schedule
        // committed); malformed test rows exist only in rolled-back CI txs.
        var malformedKey=k1 with{Revision="fixture-schedule-invalid-approval"};
        var malformedReward=reward with{Reference=new("fixture-schedule-invalid-reward","1")};
        var malformedDef=new RoyalPublishedCollection(malformedKey.Id,malformedKey.Revision,drafts[0].Pieces,story.Key,malformedReward.Reference);
        assert(store.Publish(malformedDef,malformedReward,Approval(malformedKey))==RoyalPublicationDecision.InsertRevision,
            "fixture isolated definition for uncommitted invalid schedule");
        foreach(var invalid in new[]{(Id:Guid.Empty,At:now),(Id:Guid.NewGuid(),At:now.AddDays(1))})
        {
            using var tx=c.BeginTransaction();
            using(var insert=new NpgsqlCommand("""
                INSERT INTO royal_collection_schedules_v1(collection_id,collection_revision,policy_id,policy_revision,period,
                    approval_id,approved_at) VALUES(@id,@revision,@policy,@policyRevision,0,@approval,@at)
                """,c,tx))
            {
                insert.Parameters.AddWithValue("id",malformedKey.Id);insert.Parameters.AddWithValue("revision",malformedKey.Revision);
                insert.Parameters.AddWithValue("policy",schedulePolicy.Id);insert.Parameters.AddWithValue("policyRevision",schedulePolicy.Revision);
                insert.Parameters.AddWithValue("approval",invalid.Id);insert.Parameters.AddWithValue("at",invalid.At);
                insert.ExecuteNonQuery();
            }
            assert(PostgresRoyalSchedule.Read(c,tx,malformedKey,now)==null&&
                PostgresRoyalSchedule.Access(c,tx,player,malformedKey,now,false)==RoyalSeasonalAccess.Unavailable,
                "empty or future stored schedule approval fails closed");
            tx.Rollback();
        }
        var choices=await Task.WhenAll(Task.Run(()=>store.Select(player,0,k1)),Task.Run(()=>store.Select(player,0,k2)));
        assert(choices.Count(x=>x.Status==RoyalFocusStatus.Proposed)==1&&choices.Count(x=>x.Status==RoyalFocusStatus.StaleVersion)==1&&
            choices.Single(x=>x.Status==RoyalFocusStatus.StaleVersion).Current?.Version==1,"two devices compete on initial version and stale device receives sync");
        var current=choices.Single(x=>x.Status==RoyalFocusStatus.Proposed).Current!;
        var oldKey=new RoyalContentRevision(current.CollectionId,current.CollectionRevision);
        var otherKey=oldKey==k1?k2:k1;
        var pauseEvidence=Guid.NewGuid();
        assert(Change(otherKey,2,RoyalContentStatus.Paused,pauseEvidence)==RoyalContentChangeStatus.Proposed&&
            Change(otherKey,2,RoyalContentStatus.Paused,pauseEvidence)==RoyalContentChangeStatus.Replay&&
            Change(otherKey,2,RoyalContentStatus.Active)==RoyalContentChangeStatus.StaleVersion&&
            store.Read(otherKey) is {Paused:true,AvailabilityVersion:3}&&
            store.Select(player,1,otherKey).Status==RoyalFocusStatus.Unavailable,"audited pause prevents new focus without deleting old revisions");
        assert(new RoyalContentLifecycleLedger(cs).ReadNotifications(200).Count(n=>n.EvidenceId==pauseEvidence)==1,
            "pause event enqueues one notification despite retries");
        assert(Change(otherKey,3,RoyalContentStatus.Active)==RoyalContentChangeStatus.Proposed,"resume approved revision");
        var match=Guid.NewGuid();var started=DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        using(var tx=c.BeginTransaction())
        {
            using(var insert=new NpgsqlCommand("""
                INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at)
                VALUES(@m,'iranian-hokm-classic-v1','ranked',@start)
                """,c,tx)){insert.Parameters.AddWithValue("m",match);insert.Parameters.AddWithValue("start",started);insert.ExecuteNonQuery();}
            for(short i=0;i<4;i++){using var insert=new NpgsqlCommand("INSERT INTO match_participants(match_id,account_id,seat) VALUES(@m,@a,@s)",c,tx);
                insert.Parameters.AddWithValue("m",match);insert.Parameters.AddWithValue("a",players[i]);insert.Parameters.AddWithValue("s",i);insert.ExecuteNonQuery();}
            var frozen=PostgresRoyalRegistry.FreezeInStartTransaction(c,tx,match,started);
            assert(frozen?.Count==4&&frozen[player]?.CollectionRevision==oldKey.Revision&&frozen[players[1]]==null,
                "match-start transaction freezes four accounts including explicit no-focus");
            tx.Commit();
        }
        assert(store.Select(player,1,otherKey).Current?.Version==2,"later focus change increments version");
        using(var tx=c.BeginTransaction())
        {
            var replay=PostgresRoyalRegistry.FreezeInStartTransaction(c,tx,match,started);
            assert(replay?.Count==4&&replay[player]?.CollectionRevision==oldKey.Revision&&replay[player]?.FocusVersion==1,
                "mid-match focus change cannot replace snapshot");
            tx.Commit();
        }
        assert(Change(oldKey,2,RoyalContentStatus.Archived)==RoyalContentChangeStatus.Proposed&&
            store.Read(oldKey) is {Paused:true,AvailabilityVersion:3}&&store.Select(player,2,oldKey).Status==RoyalFocusStatus.Unavailable,
            "archive protects historical revision and blocks new focus");
        // Direct in-place changes must fail at the immutable storage boundary.
        using(var mutate=new NpgsqlCommand("UPDATE royal_collection_registry_v1 SET pieces=ARRAY['wrong'] WHERE collection_id=@id AND revision=@rev",c))
        {
            mutate.Parameters.AddWithValue("id",k1.Id);mutate.Parameters.AddWithValue("rev",k1.Revision);
            try{mutate.ExecuteNonQuery();assert(false,"SQL immutability");}
            catch(PostgresException e){assert(e.SqlState==PostgresErrorCodes.CheckViolation,"SQL immutable revision trigger");}
        }
        const string victoryPolicy="fixture-victory-v1", reviewPolicy="fixture-victory-review";
        var victory=new PostgresRoyalVictoryLedger(cs);var awards=new RoyalAwardLedger(cs);
        var members=drafts.Select(d=>new RoyalContentRevision(d.Id,"fixture-victory")).ToArray();
        var defs=new List<RoyalPublishedCollection>();
        var quarter=RankedSeasonPolicy.WindowContaining(DateTimeOffset.UtcNow);
        var seasonalKey=members[1];
        foreach(var key in members)
        {
            var gift=new RoyalCosmeticDefinition(new("fixture-victory-"+key.Id,"1"),RoyalCosmeticKind.Badge,"fixture_badge");
            var role=Array.IndexOf(members,key);
            RoyalLocalizedText[] names=[new("تاج آزمایشی","Fixture Crown"),new("شاه دریا آزمایشی","Fixture Sea King"),
                new("شاه صحرا آزمایشی","Fixture Desert King"),new("شاه جنگل آزمایشی","Fixture Forest King")];
            var roleChar=new RoyalCharacterDefinition(new("fixture-showcase-character-"+role,"1"),names[role],
                new("افسانه‌ای","Fiction"),new("fixture-historical-inspiration","1"));
            var roleArt=new RoyalStoryAsset(new("fixture-showcase-art-"+role,"1"),"fixture_showcase_art_"+role);
            var roleStory=new RoyalStoryDefinition(new("fixture-showcase-story-"+role,"1"),names[role],
                new("روایت مصنوعی","Synthetic narrative"),new("افسانه‌ای","Fiction"),roleChar.Key,roleArt.Key);
            assert(storyStore.PublishCharacter(roleChar,Approval(roleChar.Key))==RoyalPublicationDecision.InsertRevision&&
                storyStore.PublishArtwork(roleArt,Approval(roleArt.Key))==RoyalPublicationDecision.InsertRevision&&
                storyStore.PublishStory(roleStory,Approval(roleStory.Key))==RoyalPublicationDecision.InsertRevision,
                "synthetic distinct fictional display content");
            var def=new RoyalPublishedCollection(key.Id,key.Revision,["fixture-piece"],roleStory.Key,gift.Reference);
            assert(store.Publish(def,gift,Approval(key))==RoyalPublicationDecision.InsertRevision,"publish isolated small victory fixture");
            var schedule=key==seasonalKey?new RoyalCollectionSchedule(key,schedulePolicy,RoyalCollectionPeriod.Seasonal,quarter,RoyalArchivePolicy.ContinueExisting,true):Permanent(key);
            var scheduleApproval=Approval(key);
            assert(scheduleStore.Publish(schedule,scheduleApproval)==RoyalPublicationDecision.InsertRevision&&
                scheduleStore.Publish(schedule,scheduleApproval)==RoyalPublicationDecision.ExactReplay,"approved fixture schedule");
            if(key==seasonalKey)assert(scheduleStore.Publish(schedule with {ArchivePolicy=RoyalArchivePolicy.ReadOnly},scheduleApproval)==RoyalPublicationDecision.Conflict,
                "archive policy cannot change without new collection revision");
            assert(Change(key,1,RoyalContentStatus.Active)==RoyalContentChangeStatus.Proposed,"explicit activation of victory fixture");
            defs.Add(def);
        }
        var policyApproval=Guid.NewGuid();
        assert(victory.PublishPolicy(victoryPolicy,policyApproval,now,members)==RoyalPublicationDecision.InsertRevision&&
            victory.PublishPolicy(victoryPolicy,policyApproval,now,members)==RoyalPublicationDecision.ExactReplay&&
            victory.PublishPolicy(victoryPolicy,policyApproval,now,members[..3])==RoyalPublicationDecision.Conflict,
            "victory policy binds exactly all four collection revisions");
        async Task<(RoyalAdjudicatedMatch Match,RoyalFocusAtStart? Focus)> Win()
        {
            var id=Guid.NewGuid();var at=DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            RoyalFocusAtStart? focus;
            using(var tx=c.BeginTransaction())
            {
                using(var ins=new NpgsqlCommand("INSERT INTO recorded_matches(id,ruleset_version,game_mode,started_at) VALUES(@m,'iranian-hokm-classic-v1','ranked',@at)",c,tx))
                {ins.Parameters.AddWithValue("m",id);ins.Parameters.AddWithValue("at",at);ins.ExecuteNonQuery();}
                for(short s=0;s<4;s++){using var ins=new NpgsqlCommand("INSERT INTO match_participants(match_id,account_id,seat) VALUES(@m,@a,@s)",c,tx);
                    ins.Parameters.AddWithValue("m",id);ins.Parameters.AddWithValue("a",players[s]);ins.Parameters.AddWithValue("s",s);ins.ExecuteNonQuery();}
                var snap=PostgresRoyalRegistry.FreezeInStartTransaction(c,tx,id,at);
                if(snap==null)throw new InvalidOperationException("Fixture start snapshot missing");
                focus=snap[player];tx.Commit();
            }
            await Task.Delay(10);
            var end=DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if(end<=at)throw new InvalidOperationException("Fixture clock failed");
            using(var update=new NpgsqlCommand("UPDATE recorded_matches SET ended_at=@end,winning_team=0,audit_checksum='synthetic-victory' WHERE id=@m",c))
            {update.Parameters.AddWithValue("m",id);update.Parameters.AddWithValue("end",end);update.ExecuteNonQuery();}
            return (new(id,Guid.NewGuid(),RoyalMatchMode.Ranked,RoyalAdjudicationStatus.Final,at,end,0,
                players.Select((a,s)=>new RoyalResultSeat(a,s%2,true,true,false)).ToArray()),focus);
        }
        RoyalAwardReviewReceipt Review(Guid a,RoyalAdjudicatedMatch m)=>new(Guid.NewGuid(),m.MatchId,m.ResultId,a,reviewPolicy,
            RoyalReviewSignal.None,RoyalReviewDisposition.Cleared,m.AdjudicatedAt);
        var early=await Win();
        assert(victory.Record(player,early.Match,reviewPolicy,Review(player,early.Match),victoryPolicy)==RoyalVictoryDecision.Incomplete,
            "incomplete collection cannot mint victory record");
        long version=2;RoyalAdjudicatedMatch? last=null;
        for(int n=0;n<defs.Count;n++)
        {
            var select=store.Select(player,version,members[n]);assert(select.Status==RoyalFocusStatus.Proposed,"select fixture victory collection");version++;
            var win=await Win();last=win.Match;
            assert(awards.ApplyCommittedReviewed(player,win.Match,reviewPolicy,Review(player,win.Match)).AwardOutcome?.NewlyCommitted==true,
                "earn each isolated fixture piece via normal award ledger");
        }
        assert(victory.Record(player,last!,reviewPolicy,Review(player,last!),victoryPolicy)==RoyalVictoryDecision.Conflict,
            "same match cannot issue both piece and victory record");
        var earned=await Win();
        var results=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Task.Run(()=>victory.Record(player,earned.Match,reviewPolicy,
            Review(player,earned.Match),victoryPolicy))));
        assert(results.Count(x=>x==RoyalVictoryDecision.Recorded)==1&&results.Count(x=>x==RoyalVictoryDecision.Replay)==3&&
            victory.ReadAuthorized(player).Count==1,"one nonspendable victory per ranked win, concurrent replay");
        assert(victory.Record(players[2],earned.Match,reviewPolicy,Review(players[2],earned.Match),victoryPolicy)==RoyalVictoryDecision.Incomplete&&
            victory.ReadAuthorized(players[2]).Count==0,"winning teammate with incomplete collections gets no victory record");
        assert(awards.ApplyReviewed(player,earned.Match,earned.Focus,defs[^1],reviewPolicy,Review(player,earned.Match)).AwardOutcome?.Status==RoyalAwardStatus.Conflict,
            "award ledger also excludes a match already used for victory");
        var next=await Win();
        assert(victory.Record(player,next.Match,reviewPolicy,Review(player,next.Match),victoryPolicy)==RoyalVictoryDecision.Recorded&&
            victory.ReadAuthorized(player).Count==2,"new qualifying match increments independent history");
        assert((await new PostgresWalletLedger(cs).ReadAuthorizedAsync(player)).Count==0,"victory count is not spendable currency");
        // The approved correction appends an immutable compensating event;
        // old ownership remains historical, and an own-account appeal is idempotent.
        var correctedMatch=last??throw new InvalidOperationException("Missing final fixture match");
        var correctedAt=DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var correction=new RoyalAwardCorrection(correctedMatch.MatchId,player,correctedMatch.ResultId,Guid.NewGuid(),Guid.NewGuid(),
            RoyalAwardCorrectionReason.VoidedResult,correctedAt);
        assert(awards.Compensate(correction)==RoyalAwardLedgerWrite.Applied&&awards.Compensate(correction)==RoyalAwardLedgerWrite.Replay&&
            awards.Compensate(correction with {DecisionId=Guid.NewGuid()})==RoyalAwardLedgerWrite.Conflict,"explicit correction appended once");
        assert(awards.RequestAppeal(players[2],correctedMatch.MatchId,correction.DecisionId,"result")==RoyalAwardLedgerWrite.Conflict&&
            awards.RequestAppeal(player,correctedMatch.MatchId,correction.DecisionId,"result")==RoyalAwardLedgerWrite.Applied&&
            awards.RequestAppeal(player,correctedMatch.MatchId,correction.DecisionId,"result")==RoyalAwardLedgerWrite.Replay,
            "only own-account appeal, exact retry");
        var afterCorrection=await Win();
        assert(victory.Record(player,afterCorrection.Match,reviewPolicy,Review(player,afterCorrection.Match),victoryPolicy)==RoyalVictoryDecision.Incomplete,
            "compensation prevents future victory while effective ownership incomplete");
        assert(awards.ApplyCommittedReviewed(player,correctedMatch,reviewPolicy,Review(player,correctedMatch)).AwardOutcome is {Status:RoyalAwardStatus.Replay,Compensated:true},
            "historical corrected match replay does not award again");
        assert(awards.ApplyCommittedReviewed(player,afterCorrection.Match,reviewPolicy,Review(player,afterCorrection.Match)).AwardOutcome?.NewlyCommitted==true,
            "new reviewed win may re-earn compensated piece");
        using(var audit=new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM royal_award_compensations_v1 WHERE account_id=@a AND match_id=@m),
                   (SELECT count(*) FROM royal_player_pieces_v1 WHERE account_id=@a AND match_id=@m AND compensation_id IS NOT NULL),
                   (SELECT count(*) FROM royal_award_outbox_v1 WHERE account_id=@a AND match_id=@m AND kind='piece-compensated'),
                   (SELECT count(*) FROM royal_award_appeals_v1 WHERE account_id=@a AND match_id=@m)
            """,c))
        {
            audit.Parameters.AddWithValue("a",player);audit.Parameters.AddWithValue("m",correctedMatch.MatchId);
            using var row=audit.ExecuteReader();assert(row.Read()&&Enumerable.Range(0,4).All(n=>row.GetInt64(n)==1),"correction keeps historical row and audit/outbox/appeal");
        }
        // Actual persisted Hall puzzle process; all content, approval, clue evidence
        // and answer below are disposable test-only, not a published production answer.
        var rewardLedger=new RoyalRewardLedger(cs,(_,_,_)=>false);
        foreach(var key in members)
        {
            var entry=store.Read(key)!;
            assert(rewardLedger.RecordCompletion(player,entry.Definition,entry.Reward)==RoyalCompletionStatus.Proposed,
                "fixture completion from effective ownership");
        }
        // Own projection uses the committed immutable definition, effective
        // pieces and independent entitlement/claim receipts.
        var ownPlayer=new RoyalPlayerSnapshotStore(cs);
        var view=ownPlayer.Read(player,DateTimeOffset.UtcNow)!;
        var peer=ownPlayer.Read(players[2],DateTimeOffset.UtcNow)!;
        var ownCrown=view.Collections.Single(x=>x.CollectionId==members[0].Id&&x.Revision==members[0].Revision);
        var peerCrown=peer.Collections.Single(x=>x.CollectionId==members[0].Id&&x.Revision==members[0].Revision);
        assert(view.FocusVersion==version&&view.Collections.Single(x=>x.Focused).CollectionId==members[^1].Id&&
            ownCrown.OwnedPieces.SequenceEqual(ownCrown.Pieces)&&ownCrown.Completed&&ownCrown.Entitled&&ownCrown.ClaimStatus=="Entitled"&&
            peer.FocusVersion==0&&peerCrown.OwnedPieces.Length==0&&!peerCrown.Completed&&peerCrown.ClaimStatus=="Unavailable",
            "Royal own read snapshot exact focus and effective ownership; teammate has none");
        var claimEntry=store.Read(members[0])!;
        var claimId=Guid.NewGuid();
        assert(rewardLedger.RequestClaim(player,claimEntry.Definition,claimEntry.Reward,claimId)==RoyalClaimStatus.Pending&&
            ownPlayer.Read(player,DateTimeOffset.UtcNow)!.Collections.Single(x=>x.CollectionId==members[0].Id&&x.Revision==members[0].Revision).ClaimStatus=="Pending",
            "Royal read exposes committed pending, not optimistic grant");
        var pending=rewardLedger.ReadPending(200).Single(x=>x.Key.AccountId==player&&x.Key.CollectionId==members[0].Id&&x.Key.CollectionRevision==members[0].Revision);
        assert(rewardLedger.Deliver(pending,claimEntry.Definition,claimEntry.Reward)==RoyalReconciliationStatus.Settled&&
            ownPlayer.Read(player,DateTimeOffset.UtcNow)!.Collections.Single(x=>x.CollectionId==members[0].Id&&x.Revision==members[0].Revision).ClaimStatus=="Claimed",
            "Royal read claimed only after committed inventory settlement");
        using(var tx=c.BeginTransaction())
        {
            assert(PostgresRoyalSchedule.Access(c,tx,player,seasonalKey,now.AddTicks(-10),false)==RoyalSeasonalAccess.ExistingProgressOnly&&
                PostgresRoyalSchedule.Access(c,tx,players[2],seasonalKey,now.AddTicks(-10),false)==RoyalSeasonalAccess.Unavailable,
                "later approval cannot retroactively enable new focus even with own effective pieces");
            tx.Rollback();
        }
        Console.WriteLine("PASS: S08-W07-T04 persisted approval identity and effective-time schedule access; isolated PostgreSQL only");
        var nextQuarter=quarter.EndsBefore.AddSeconds(1);
        var archive=ownPlayer.Read(player,nextQuarter)!.Collections.Single(x=>x.CollectionId==seasonalKey.Id&&x.Revision==seasonalKey.Revision);
        var peerAfter=ownPlayer.Read(players[2],nextQuarter)!.Collections.Single(x=>x.CollectionId==seasonalKey.Id&&x.Revision==seasonalKey.Revision);
        assert(archive.Access=="ExistingProgressMayContinue"&&archive.OwnedPieces.Length==1&&archive.SeasonId==quarter.Id&&
            peerAfter.Access=="Unavailable"&&!peerAfter.CanSelect&&ownPlayer.Read(Guid.NewGuid(),DateTimeOffset.UtcNow)==null,
            "Royal archive policy uses own progress, no assumed access or missing account");
        var lobby=await new LobbyAccountSnapshotStore(cs,true).ReadAsync(player,DateTimeOffset.UtcNow,CancellationToken.None);
        var wired=System.Text.Json.JsonSerializer.Serialize(lobby,new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var clientView=UnityEngine.JsonUtility.FromJson<Hokmnameh.Unity.LobbyAccountSample>(wired);
        assert(clientView.ValidFor(player)&&clientView.royal.Valid()&&clientView.royal.collections.Any(x=>x.focused&&x.State=="Restored"&&x.Owns(0)),
            "Royal lobby wire DTO valid and restored count comes from effective server pieces");
        Console.WriteLine("PASS: Royal own lobby progress, exact Focus, cosmetic receipt, archive and peer isolation from PostgreSQL");
        await RoyalPlayerHttpSmoke.RunAsync(cs,identities[0].AccessToken,identities[2].AccessToken,player,
            correctedMatch.MatchId,afterCorrection.Match.MatchId,members[1],assert);
        // S09-W04: actual persisted showcase state on the same synthetic
        // completed collection fixture. Only an opaque alias and chosen artwork.
        var social=new SocialProfileStore(cs);var ct=CancellationToken.None;
        var settings=await social.EnsureOwnSettingsAsync(player,ct)??throw new InvalidOperationException("fixture profile");
        var alias=settings.PublicProfileId;
        var catalog=new RoyalPublishedCollections(members.Select(key=>
            new RoyalPublishedCollections.Entry(store.Read(key)!.Definition,false)));
        var storySnapshot=storyStore.Read();bool showcaseHeld=false;
        var showcase=new RoyalProfileShowcaseStore(cs,catalog,storySnapshot,(_,_,_)=>showcaseHeld?null:false);
        var selection=members.Skip(1).ToArray();
        var ownShowcase=await showcase.ReadOwnAsync(player,ct);
        assert(ownShowcase is {Version:0,Visible:false}&&
            await showcase.ReadVisibleAsync(players[2],alias,false,ct)==null&&
            await showcase.ReplaceAsync(player,0,settings.Privacy.Version,selection,ct)==null,
            "private-default showcase cannot enable on private profile");
        var publicSettings=await social.ChangePrivacyAsync(player,settings.Privacy.Version,SocialVisibility.Public,true,false,
            SocialRegionDisclosure.None,ct)??throw new InvalidOperationException("fixture privacy");
        assert(await showcase.ReadVisibleAsync(players[2],alias,false,ct)==null,"public profile alone never opts into artwork");
        var other=await social.EnsureOwnSettingsAsync(players[2],ct)??throw new InvalidOperationException("fixture viewer");
        var otherPublic=await social.ChangePrivacyAsync(players[2],other.Privacy.Version,SocialVisibility.Public,true,false,
            SocialRegionDisclosure.None,ct)??throw new InvalidOperationException("fixture viewer privacy");
        assert(await showcase.ReplaceAsync(players[2],0,otherPublic.Privacy.Version,selection,ct)==null,
            "unowned completed artwork cannot be selected");
        assert(await showcase.ReplaceAsync(player,0,publicSettings.Privacy.Version-1,selection,ct)==null&&
            await showcase.ReplaceAsync(player,0,publicSettings.Privacy.Version,[members[1],members[1]],ct)==null,
            "stale consent and duplicate artwork rejected");
        var optIn=await showcase.ReplaceAsync(player,0,publicSettings.Privacy.Version,selection,ct);
        assert(optIn is {Version:1,Visible:true}&&optIn.Selected.SequenceEqual(selection),"explicit selective owner opt-in");
        var ownLobby=await new LobbyAccountSnapshotStore(cs,true,false,showcase).ReadAsync(player,DateTimeOffset.UtcNow,ct);
        var ownWire=System.Text.Json.JsonSerializer.Serialize(ownLobby,new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var ownClient=UnityEngine.JsonUtility.FromJson<Hokmnameh.Unity.LobbyAccountSample>(ownWire);
        var prefs=ownClient.royal.Showcase;
        assert(prefs is {visible:true,version:1}&&prefs.selected.Length==3&&
            prefs.Toggle(ownClient.royal.collections.Single(x=>x.collectionId==members[1].Id&&x.revision==members[1].Revision))?.Length==2,
            "Royal own showcase wire selection explicit opt-in and one-item removal");
        var noAuthority=await new LobbyAccountSnapshotStore(cs,true).ReadAsync(player,DateTimeOffset.UtcNow,ct);
        assert(noAuthority?.Royal?.Showcase==null,"own showcase omitted without trusted adapter");
        var en=await showcase.ReadVisibleAsync(players[2],alias,false,ct);
        var fa=await showcase.ReadVisibleAsync(players[2],alias,true,ct);
        assert(en!=null&&en.PublicProfileId==alias&&en.Artwork.Select(x=>x.Title).SequenceEqual(
            new[]{"Fixture Sea King","Fixture Desert King","Fixture Forest King"})&&
            en.Artwork.All(x=>x.Kind==RoyalShowcaseContentKind.Fiction&&x.ClassificationLabel=="Fiction")&&
            fa!=null&&fa.Artwork.Count==3&&fa.Artwork.All(x=>x.Kind==RoyalShowcaseContentKind.Fiction&&x.ClassificationLabel=="افسانه‌ای"),
            "sea, desert, forest fictional badge despite historical inspiration; only selected artworks");
        assert(await showcase.ReadVisibleAsync(players[2],player,false,ct)==null,"account ID is not public alias");
        showcaseHeld=true;assert(await showcase.ReadVisibleAsync(players[2],alias,false,ct)==null,
            "unknown/held review suppresses artwork without disclosing reason");
        showcaseHeld=false;
        assert(await social.ApplyFriendActionAsync(players[2],player,0,SocialFriendAction.Block,ct)==SocialFriendStatus.Proposed&&
            await showcase.ReadVisibleAsync(players[2],alias,false,ct)==null&&
            await showcase.ReadVisibleAsync(player,alias,false,ct)!=null,
            "viewer block overrides public visibility without hiding owner's own view");
        assert(await social.ApplyFriendActionAsync(players[2],player,1,SocialFriendAction.Unblock,ct)==SocialFriendStatus.Proposed&&
            await showcase.ReadVisibleAsync(players[2],alias,false,ct)!=null,"unblock restores already opted-in visibility");
        var friendsPrivacy=await social.ChangePrivacyAsync(player,publicSettings.Privacy.Version,SocialVisibility.FriendsOnly,true,false,
            SocialRegionDisclosure.None,ct)??throw new InvalidOperationException("fixture privacy revision");
        var restored=await social.ChangePrivacyAsync(player,friendsPrivacy.Privacy.Version,SocialVisibility.Public,true,false,
            SocialRegionDisclosure.None,ct)??throw new InvalidOperationException("fixture restored privacy");
        assert(await showcase.ReadVisibleAsync(players[2],alias,false,ct)==null,"restoring public does not restore stale consent");
        var staleLobby=await new LobbyAccountSnapshotStore(cs,true,false,showcase).ReadAsync(player,DateTimeOffset.UtcNow,ct);
        var staleWire=System.Text.Json.JsonSerializer.Serialize(staleLobby,new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var staleClient=UnityEngine.JsonUtility.FromJson<Hokmnameh.Unity.LobbyAccountSample>(staleWire);
        assert(staleClient.royal.Showcase is {visible:false,selected.Length:3}&&
            staleClient.royal.Showcase.Toggle(staleClient.royal.collections.Single(x=>x.collectionId==members[1].Id&&x.revision==members[1].Revision))==null,
            "Royal own stale consent cannot silently re-enable remaining artwork; explicit hide first");
        assert((await showcase.ReplaceAsync(player,1,restored.Privacy.Version,selection,ct)) is {Version:2,Visible:true}&&
            await showcase.HideAsync(player,ct),"fresh consent and reason-free hide");
        assert((await showcase.ReadOwnAsync(player,ct)) is {Version:3,Visible:false,Selected.Count:0}&&
            await showcase.ReadVisibleAsync(players[2],alias,false,ct)==null&&
            await showcase.ReplaceAsync(player,2,restored.Privacy.Version,selection,ct)==null,
            "hide clears selection and fences delayed enable");
        await RoyalShowcaseHttpSmoke.RunAsync(cs,showcase,identities[0],identities[2],alias,restored.Privacy.Version,selection,assert);
        var fictionalStory=defs[1].Story;
        var newHistorical=new RoyalContentRevision("fixture-independent-history","1");
        var historyArt=new RoyalStoryAsset(new("fixture-independent-history-art","1"),"fixture_history_art");
        var review=new RoyalReviewedHistoricalDisplay(newHistorical,new("تاریخی مصنوعی","Synthetic historical"),
            historyArt,Guid.NewGuid(),now);
        assert(RoyalShowcaseContent.Historical(storySnapshot,fictionalStory,review with {Key=fictionalStory},now,false)==null&&
            RoyalShowcaseContent.Historical(storySnapshot,newHistorical,null,now,false)==null&&
            RoyalShowcaseContent.Historical(storySnapshot,newHistorical,review with {ReviewDecisionId=Guid.Empty},now,false)==null&&
            RoyalShowcaseContent.Historical(storySnapshot,newHistorical,review,now,false) is
                {Kind:RoyalShowcaseContentKind.ReviewedHistorical,ClassificationLabel:"Reviewed historical content"},
            "fiction cannot be relabelled; distinct independently reviewed synthetic historical lane");
        var p3=new RoyalClubShowcaseDesignCandidate(true,true,true,true,true,true,true,true,true,true);
        assert(RoyalClubShowcaseDesignReview.Evaluate(p3)==RoyalClubShowcaseEvaluation.IndependentApprovalRequired&&
            RoyalClubShowcaseDesignReview.Evaluate(p3 with {NoOwnershipTransfer=false})==RoyalClubShowcaseEvaluation.RejectUnsafeDesign&&
            RoyalClubShowcaseDesignReview.Evaluate(p3 with {NoRankEffect=false})==RoyalClubShowcaseEvaluation.RejectUnsafeDesign&&
            RoyalClubShowcaseDesignReview.Evaluate(p3 with {NoProgressPooling=false})==RoyalClubShowcaseEvaluation.RejectUnsafeDesign,
            "P3 is a design assessment only; independent approval required, no transfer, rank or pooled progress");
        Console.WriteLine("PASS: selective Royal showcase PostgreSQL privacy, revocation, classification and P3 design gate");
        var puzzle=new RoyalContentRevision("fixture-hall","1");
        var hallGift=new RoyalCosmeticDefinition(new("fixture-hall-reward","1"),RoyalCosmeticKind.Badge,"fixture_hall_badge");
        RoyalHallSymbol[] syntheticAnswer=[RoyalHallSymbol.Root,RoyalHallSymbol.Wind,RoyalHallSymbol.Wave];
        var policy=new RoyalHallPuzzlePolicy(puzzle,true,members.Select((key,n)=>new RoyalHallRequirement((RoyalHallRequirementRole)n,key)),
            hallGift.Reference,new("fixture-memory-gate","1"),syntheticAnswer);
        var clueEvidence=Enum.GetValues<RoyalHallSymbol>().ToDictionary(symbol=>symbol,symbol=>Guid.NewGuid());
        bool released=true,reviewHeld=false;
        var hall=new RoyalHallPuzzleStore(cs,(db,tx,key)=>PostgresRoyalRegistry.Read(db,tx,key)?.Definition,
            (_,_,_)=>reviewHeld?null:false,(_,_,_)=>released,
            (_,_,a,key,symbol,evidence)=>a==player&&key==puzzle&&clueEvidence.GetValueOrDefault(symbol)==evidence);
        assert(hall.PublishPolicy(policy,hallGift,default)==RoyalPublicationDecision.Conflict,"Hall policy needs authorized publication");
        var puzzleApproval=Approval(puzzle);
        assert(hall.PublishPolicy(policy,hallGift,puzzleApproval)==RoyalPublicationDecision.InsertRevision&&
            hall.PublishPolicy(policy,hallGift,puzzleApproval)==RoyalPublicationDecision.ExactReplay,"unique approved puzzle");
        var playerAuthority=new RoyalHallPlayerHttpSmoke.Authority(new(puzzle,puzzleApproval.DecisionId,
            "هر سه نماد را یک بار انتخاب کنید.", "Use each recovered symbol once."));
        var lockedHall=hall.ReadPlayer(player,playerAuthority);
        assert(lockedHall is {Status:"Locked",Completed:4,Clues:0,HintEn:null,Symbols.Length:0},"own Hall locked until trusted clues committed");
        assert(hall.Submit(player,puzzle,syntheticAnswer).Status==RoyalHallPuzzleStatus.Locked&&
            hall.Submit(players[2],puzzle,syntheticAnswer).Status==RoyalHallPuzzleStatus.Locked,"Hall requires own completions AND clues");
        assert(hall.RecordClue(player,puzzle,RoyalHallSymbol.Root,Guid.NewGuid())==RoyalHallClueWrite.Unavailable,"untrusted clue evidence refused");
        foreach(var (symbol,evidence) in clueEvidence)
            assert(hall.RecordClue(player,puzzle,symbol,evidence)==RoyalHallClueWrite.Recorded&&
                hall.RecordClue(player,puzzle,symbol,evidence)==RoyalHallClueWrite.Replay,"clue recorded once");
        assert(hall.RecordClue(player,puzzle,RoyalHallSymbol.Wave,clueEvidence[RoyalHallSymbol.Root])==RoyalHallClueWrite.Conflict,
            "one evidence cannot masquerade as another clue");
        assert(hall.Submit(player,puzzle,syntheticAnswer.Reverse().ToArray()).Status==RoyalHallPuzzleStatus.Incorrect&&
            hall.ReadPending(200).All(x=>x.AccountId!=player),"wrong answer does not create reward");
        await RoyalHallPlayerHttpSmoke.RunAsync(cs,hall,playerAuthority,identities[0].AccessToken,identities[2].AccessToken,player,puzzle,syntheticAnswer,assert);
        var unlocks=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Task.Run(()=>hall.Submit(player,puzzle,syntheticAnswer))));
        assert(unlocks.All(x=>x.Status==RoyalHallPuzzleStatus.Replay),"HTTP simultaneous correct submissions already created one achievement and gate");
        var pendingHall=hall.ReadPending(200).Single(x=>x.AccountId==player);
        reviewHeld=true;assert(hall.Settle(pendingHall)==RoyalHallSettlement.Held,"review hold preserves pending Hall grant");
        reviewHeld=false;released=false;assert(hall.Settle(pendingHall)==RoyalHallSettlement.Held,"paused release preserves pending Hall grant");
        released=true;
        var settlements=await Task.WhenAll(Task.Run(()=>hall.Settle(pendingHall)),Task.Run(()=>hall.Settle(pendingHall)));
        assert(settlements.Count(x=>x==RoyalHallSettlement.Settled)==1&&settlements.Count(x=>x==RoyalHallSettlement.AlreadySettled)==1,
            "Hall inventory and settlement exactly once");
        assert(hall.ReadPlayer(player,playerAuthority) is {Status:"Solved",RewardStatus:"Claimed",HintEn:null},
            "Hall player claimed state only after durable settlement");
        var revision2=puzzle with {Revision="2"};
        var secondPolicy=new RoyalHallPuzzlePolicy(revision2,true,policy.Requirements,hallGift.Reference,policy.MemoryGate,syntheticAnswer);
        assert(hall.PublishPolicy(secondPolicy,hallGift,Approval(revision2))==RoyalPublicationDecision.InsertRevision&&
            hall.Submit(player,revision2,syntheticAnswer).Status==RoyalHallPuzzleStatus.Replay,"republished puzzle cannot grant again");
        using(var hallAudit=new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM royal_hall_unlocks_v1 WHERE account_id=@a),
                   (SELECT count(*) FROM royal_hall_gate_entitlements_v1 WHERE account_id=@a),
                   (SELECT count(*) FROM royal_hall_cosmetic_settlements_v1 WHERE account_id=@a),
                   (SELECT count(*) FROM royal_cosmetic_inventory_v1 WHERE account_id=@a AND reward_id=@r)
            """,c))
        {
            hallAudit.Parameters.AddWithValue("a",player);hallAudit.Parameters.AddWithValue("r",hallGift.Reference.Id);
            using var row=hallAudit.ExecuteReader();assert(row.Read()&&Enumerable.Range(0,4).All(n=>row.GetInt64(n)==1),
                "one durable achievement, gate, settlement and cosmetic");
        }
        assert((await new PostgresWalletLedger(cs).ReadAuthorizedAsync(player)).Count==0,"wrong or correct puzzle does not debit or mint currency");
        // Historical quarter boundary: same approved revision, existing progress
        // versus new account. No season rollover mutates ownership or publication.
        using(var tx=c.BeginTransaction())
        {
            assert(PostgresRoyalSchedule.Access(c,tx,player,seasonalKey,quarter.EndsBefore,false)==RoyalSeasonalAccess.ExistingProgressMayContinue&&
                PostgresRoyalSchedule.Access(c,tx,players[2],seasonalKey,quarter.EndsBefore,false)==RoyalSeasonalAccess.Unavailable&&
                PostgresRoyalSchedule.Access(c,tx,player,seasonalKey,quarter.EndsBefore,true)==RoyalSeasonalAccess.ExistingProgressOnly,
                "approved quarterly archive continues existing players only; pause keeps read-only history");
            assert(PostgresRoyalSchedule.Access(c,tx,players[2],members[0],quarter.EndsBefore,false)==RoyalSeasonalAccess.Open,
                "permanent revision survives quarter rollover");
            tx.Commit();
        }
        await RoyalEquipmentPostgresSmoke.RunAsync(cs,identities,hallGift,assert);
        await RankedSettlementPostgresSmoke.RunAsync(cs,members[0],assert);
        await RankedVictorySettlementPostgresSmoke.RunAsync(cs,identities,victoryPolicy,assert);
        await RoyalOperationsPostgresSmoke.RunAsync(cs,story.Key,assert);
    }
}
