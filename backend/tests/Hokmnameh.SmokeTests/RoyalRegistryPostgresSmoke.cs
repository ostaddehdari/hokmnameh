using Hokmnameh.Api;
using Npgsql;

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
        var players=Enumerable.Range(0,4).Select(_=>Guid.NewGuid()).ToArray();var player=players[0];
        using var c=new NpgsqlConnection(cs);c.Open();
        foreach(var a in players){using var insert=new NpgsqlCommand("INSERT INTO accounts(id) VALUES(@a)",c);insert.Parameters.AddWithValue("a",a);insert.ExecuteNonQuery();}
        var choices=await Task.WhenAll(Task.Run(()=>store.Select(player,0,k1)),Task.Run(()=>store.Select(player,0,k2)));
        assert(choices.Count(x=>x.Status==RoyalFocusStatus.Proposed)==1&&choices.Count(x=>x.Status==RoyalFocusStatus.StaleVersion)==1&&
            choices.Single(x=>x.Status==RoyalFocusStatus.StaleVersion).Current?.Version==1,"two devices compete on initial version and stale device receives sync");
        var current=choices.Single(x=>x.Status==RoyalFocusStatus.Proposed).Current!;
        var oldKey=new RoyalContentRevision(current.CollectionId,current.CollectionRevision);
        var otherKey=oldKey==k1?k2:k1;
        assert(store.SetPaused(otherKey,1,true)&&!store.SetPaused(otherKey,1,false)&&
            store.Read(otherKey) is {Paused:true,AvailabilityVersion:2}&&
            store.Select(player,1,otherKey).Status==RoyalFocusStatus.Unavailable,"pause prevents new focus without deleting old revisions");
        assert(store.SetPaused(otherKey,2,false),"resume approved revision");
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
        // Direct in-place changes must fail at the immutable storage boundary.
        using(var mutate=new NpgsqlCommand("UPDATE royal_collection_registry_v1 SET pieces=ARRAY['wrong'] WHERE collection_id=@id AND revision=@rev",c))
        {
            mutate.Parameters.AddWithValue("id",k1.Id);mutate.Parameters.AddWithValue("rev",k1.Revision);
            try{mutate.ExecuteNonQuery();assert(false,"SQL immutability");}
            catch(PostgresException e){assert(e.SqlState==PostgresErrorCodes.CheckViolation,"SQL immutable revision trigger");}
        }
    }
}
