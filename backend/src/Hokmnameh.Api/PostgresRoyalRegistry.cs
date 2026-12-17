using Npgsql;
using NpgsqlTypes;
namespace Hokmnameh.Api;

// No publication implied: these IDs and sizes are logical draft content.
// The three portrait sizes require explicit approval as stated in the proposal.
internal sealed record RoyalCollectionDraft(string Id,string Revision,bool ProposedSize,IReadOnlyList<string> Pieces);
internal static class RoyalCollectionDraftRegistry
{
    internal static IReadOnlyList<RoyalCollectionDraft> Get() => Array.AsReadOnly(new RoyalCollectionDraft[]
    {
        Draft("CROWN_GOLD_01",false,"band-left","band-right","band-center","arch-left","arch-right","arch-center",
            "jewel-left","jewel-right","jewel-center","crest-left","crest-right","crest-center"),
        Draft("SEA",true,"sky","horizon","sail","hull","wave-left","wave-right"),
        Draft("DESERT",true,"sky-left","sky-right","sun","dune-left","dune-right","caravan","gate","foreground"),
        Draft("FOREST",true,"canopy-left","canopy-right","trunk-left","trunk-right","path","river","stone","fern","crown","light")
    });
    private static RoyalCollectionDraft Draft(string id,bool proposal,params string[] pieces)=>
        new(id,"draft-v1",proposal,Array.AsReadOnly(pieces.Select(p=>id+"-"+p).ToArray()));
}

internal sealed record RoyalRegistryEntry(RoyalPublishedCollection Definition,RoyalCosmeticDefinition Reward,bool Paused,long AvailabilityVersion);
internal sealed record RoyalFocusReply(RoyalFocusStatus Status,RoyalFocusSelection? Current);

// Internal trusted approval, no publishing or granting HTTP route; empty DB by default.
internal sealed class PostgresRoyalRegistry(string connectionString)
{
    private static bool Key(string value)=>SponsoredSkinSnapshot.ValidSkinId(value);
    private static DateTimeOffset Now()=>DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    internal RoyalPublicationDecision Publish(RoyalPublishedCollection definition,RoyalCosmeticDefinition reward,RoyalContentApproval approval)
    {
        var k=new RoyalContentRevision(definition.Collection.CollectionId,definition.Collection.Revision);
        if(!approval.ValidFor(k,Now())||approval.ApprovedAt.Ticks%10!=0||!Key(k.Id)||!Key(k.Revision)||!Key(definition.Story.Id)||!Key(definition.Story.Revision)||
            !reward.Valid||reward.Reference!=definition.CosmeticReward||!Key(reward.Reference.Id)||!Key(reward.Reference.Revision)||
            !Key(reward.AssetKey)||definition.OrderedPieces.Count>64||definition.OrderedPieces.Any(x=>!Key(x)))
            return RoyalPublicationDecision.Conflict;
        using var c=Open();using var tx=c.BeginTransaction();
        using(var mutex=Cmd(c,tx,"SELECT pg_advisory_xact_lock(42008,8)")) mutex.ExecuteNonQuery();
        var existing=Read(c,tx,k);
        if(existing!=null)
        {
            var same=definition.CompareCommittedRevision([existing.Definition])==RoyalPublicationDecision.ExactReplay&&existing.Reward==reward;
            using var original=Cmd(c,tx,"SELECT approval_id,approved_at FROM royal_collection_registry_v1 WHERE collection_id=@id AND revision=@rev",("id",k.Id),("rev",k.Revision));
            using var row=original.ExecuteReader();
            return same&&row.Read()&&row.GetGuid(0)==approval.DecisionId&&row.GetFieldValue<DateTimeOffset>(1)==approval.ApprovedAt
                ?RoyalPublicationDecision.ExactReplay:RoyalPublicationDecision.Conflict;
        }
        using(var story=Cmd(c,tx,"SELECT EXISTS(SELECT 1 FROM royal_story_registry_v1 WHERE content_id=@id AND revision=@rev AND kind=3)",("id",definition.Story.Id),("rev",definition.Story.Revision)))
            if(story.ExecuteScalar() is not true)return RoyalPublicationDecision.Conflict;
        using(var addReward=Cmd(c,tx,"""
            INSERT INTO royal_collection_reward_defs_v1(reward_id,reward_revision,kind,asset_key)
            VALUES(@id,@rev,@kind,@asset) ON CONFLICT DO NOTHING
            """,("id",reward.Reference.Id),("rev",reward.Reference.Revision),("kind",(short)reward.Kind),("asset",reward.AssetKey)))
            addReward.ExecuteNonQuery();
        using(var guard=Cmd(c,tx,"""
            SELECT EXISTS(SELECT 1 FROM royal_collection_reward_defs_v1
                WHERE reward_id=@id AND reward_revision=@rev AND kind=@kind AND asset_key=@asset)
            """,("id",reward.Reference.Id),("rev",reward.Reference.Revision),("kind",(short)reward.Kind),("asset",reward.AssetKey)))
            if(guard.ExecuteScalar() is not true)return RoyalPublicationDecision.Conflict;
        using(var add=Cmd(c,tx,"""
            INSERT INTO royal_collection_registry_v1(collection_id,revision,pieces,story_id,story_revision,reward_id,reward_revision,approval_id,approved_at)
            VALUES(@id,@rev,@pieces,@story,@storyRev,@reward,@rewardRev,@approval,@approved) ON CONFLICT DO NOTHING
            """,("id",k.Id),("rev",k.Revision),("pieces",definition.OrderedPieces.ToArray()),("story",definition.Story.Id),("storyRev",definition.Story.Revision),
            ("reward",reward.Reference.Id),("rewardRev",reward.Reference.Revision),("approval",approval.DecisionId),("approved",approval.ApprovedAt)))
            if(add.ExecuteNonQuery()!=1)return RoyalPublicationDecision.Conflict;
        using(var availability=Cmd(c,tx,"""
            INSERT INTO royal_content_availability_v1(collection_id,collection_revision,published_at,lifecycle_version,lifecycle_status,changed_at)
            VALUES(@id,@rev,@at,1,2,@at) ON CONFLICT DO NOTHING
            """,("id",k.Id),("rev",k.Revision),("at",approval.ApprovedAt)))
            availability.ExecuteNonQuery();
        using(var guard=Cmd(c,tx,"""
            SELECT EXISTS(SELECT 1 FROM royal_content_availability_v1
                WHERE collection_id=@id AND collection_revision=@rev AND published_at=@at)
            """,("id",k.Id),("rev",k.Revision),("at",approval.ApprovedAt)))
            if(guard.ExecuteScalar() is not true)return RoyalPublicationDecision.Conflict;
        tx.Commit();return RoyalPublicationDecision.InsertRevision;
    }

    internal RoyalRegistryEntry? Read(RoyalContentRevision key)
    {using var c=Open();using var tx=c.BeginTransaction();return Read(c,tx,key);}

    internal static RoyalRegistryEntry? Read(NpgsqlConnection c,NpgsqlTransaction tx,RoyalContentRevision key)
    {
        using var cmd=Cmd(c,tx,"""
            SELECT r.pieces,r.story_id,r.story_revision,r.reward_id,r.reward_revision,d.kind,d.asset_key,COALESCE(a.lifecycle_status<>1,true),COALESCE(a.lifecycle_version,0)
            FROM royal_collection_registry_v1 r LEFT JOIN royal_content_availability_v1 a ON (r.collection_id,r.revision)=(a.collection_id,a.collection_revision)
            JOIN royal_collection_reward_defs_v1 d ON (d.reward_id,d.reward_revision)=(r.reward_id,r.reward_revision)
            WHERE r.collection_id=@id AND r.revision=@rev
            """,("id",key.Id),("rev",key.Revision));
        using var row=cmd.ExecuteReader();if(!row.Read())return null;
        var reference=new RoyalContentRevision(row.GetString(3),row.GetString(4));
        return new(new(key.Id,key.Revision,row.GetFieldValue<string[]>(0),new(row.GetString(1),row.GetString(2)),reference),
            new(reference,(RoyalCosmeticKind)row.GetInt16(5),row.GetString(6)),row.GetBoolean(7),row.GetInt64(8));
    }

    // Only authorized administrator evidence can activate, pause or archive.
    // The existing lifecycle ledger commits CAS, audit and notification together.
    internal RoyalContentChangePlan ChangeAvailability(RoyalContentRevision key,Guid authorizedAdmin,Guid evidence,
        string reason,long expectedVersion,RoyalContentStatus target)
    {
        var current=Read(key);
        return current is null?new(RoyalContentChangeStatus.Conflict):
            new RoyalContentLifecycleLedger(connectionString).Change(authorizedAdmin,evidence,current.Definition,reason,expectedVersion,target);
    }

    // One current selection per active authorized account; stale callers receive the authoritative row for sync.
    internal RoyalFocusReply Select(Guid account,long expectedVersion,RoyalContentRevision key)
    {
        if(account==Guid.Empty||expectedVersion<0||!Key(key.Id)||!Key(key.Revision))return new(RoyalFocusStatus.Conflict,null);
        using var c=Open();using var tx=c.BeginTransaction();
        if(!LockAccount(c,tx,account))return new(RoyalFocusStatus.Conflict,null);
        var current=ReadFocus(c,tx,account);
        if((current?.Version??0)!=expectedVersion)return new(RoyalFocusStatus.StaleVersion,current);
        if(current!=null&&current.CollectionId==key.Id&&current.CollectionRevision==key.Revision)
            return new(RoyalFocusStatus.Unchanged,current);
        using(var availability=Cmd(c,tx,"""
            SELECT lifecycle_status FROM royal_content_availability_v1 WHERE collection_id=@id AND collection_revision=@rev FOR SHARE
            """,("id",key.Id),("rev",key.Revision)))
            if(availability.ExecuteScalar() is not short state||state!=(short)RoyalContentStatus.Active)return new(RoyalFocusStatus.Unavailable,current);
        var access=PostgresRoyalSchedule.Access(c,tx,account,key,Now(),false);
        if(access is not(RoyalSeasonalAccess.Open or RoyalSeasonalAccess.ExistingProgressMayContinue))return new(RoyalFocusStatus.Unavailable,current);
        var entry=Read(c,tx,key);if(entry==null)return new(RoyalFocusStatus.Conflict,current);
        var plan=RoyalFocusPlanning.Select(account,expectedVersion,key.Id,key.Revision,Now(),current,
            new([new(entry.Definition,entry.Paused)]));
        if(plan.Status!=RoyalFocusStatus.Proposed||plan.Selection is not { } next)return new(plan.Status,current);
        using(var write=Cmd(c,tx,"""
            INSERT INTO royal_active_focus_v1(account_id,collection_id,revision,version,selected_at)
            VALUES(@a,@id,@rev,@next,@time) ON CONFLICT(account_id) DO UPDATE
            SET collection_id=excluded.collection_id,revision=excluded.revision,version=excluded.version,selected_at=excluded.selected_at
            WHERE royal_active_focus_v1.version=@expected
            """,("a",account),("id",key.Id),("rev",key.Revision),("next",next.Version),("time",next.SelectedAt),("expected",expectedVersion)))
            if(write.ExecuteNonQuery()!=1)return new(RoyalFocusStatus.Conflict,current);
        tx.Commit();return new(RoyalFocusStatus.Proposed,next);
    }

    internal RoyalFocusReply ReadOwnFocus(Guid account)
    {
        if(account==Guid.Empty)return new(RoyalFocusStatus.Conflict,null);
        using var c=Open();using var tx=c.BeginTransaction();
        if(!LockAccount(c,tx,account))return new(RoyalFocusStatus.Conflict,null);
        var current=ReadFocus(c,tx,account);tx.Commit();
        return new(RoyalFocusStatus.Unchanged,current);
    }

    private static RoyalFocusSelection? ReadFocus(NpgsqlConnection c,NpgsqlTransaction tx,Guid account)
    {
        using var cmd=Cmd(c,tx,"SELECT collection_id,revision,version,selected_at FROM royal_active_focus_v1 WHERE account_id=@a",("a",account));
        using var row=cmd.ExecuteReader();return row.Read()?new(account,row.GetString(0),row.GetString(1),row.GetInt64(2),row.GetFieldValue<DateTimeOffset>(3)):null;
    }

    // Only call inside the trusted MATCH CREATION transaction immediately after writing the ranked match & roster.
    // There is no public freeze endpoint. A replay always returns the same four committed rows, including no-focus.
    internal static IReadOnlyDictionary<Guid,RoyalFocusAtStart?>? FreezeInStartTransaction(NpgsqlConnection c,NpgsqlTransaction tx,Guid match,
        DateTimeOffset started)
    {
        if(match==Guid.Empty||started==default||started.Offset!=TimeSpan.Zero||started.Ticks%10!=0)return null;
        bool ended, createdHere;
        using(var guard=Cmd(c,tx,"SELECT started_at,ended_at,xmin::text=(pg_current_xact_id()::xid)::text FROM recorded_matches WHERE id=@m AND game_mode='ranked' FOR UPDATE",("m",match)))
        {using var row=guard.ExecuteReader();if(!row.Read()||row.GetFieldValue<DateTimeOffset>(0)!=started)return null;ended=!row.IsDBNull(1);createdHere=row.GetBoolean(2);}
        var accounts=new List<Guid>();
        using(var cmd=Cmd(c,tx,"SELECT account_id FROM match_participants WHERE match_id=@m ORDER BY account_id FOR SHARE",("m",match)))
        {using var row=cmd.ExecuteReader();while(row.Read()){if(row.IsDBNull(0))return null;accounts.Add(row.GetGuid(0));}}
        if(accounts.Count!=4||accounts.Distinct().Count()!=4)return null;
        var existing=new Dictionary<Guid,RoyalFocusAtStart?>();
        using(var cmd=Cmd(c,tx,"SELECT account_id,collection_id,revision,focus_version,locked_at FROM royal_match_focus_v1 WHERE match_id=@m",("m",match)))
        {using var row=cmd.ExecuteReader();while(row.Read()){
            var a=row.GetGuid(0);if(row.GetFieldValue<DateTimeOffset>(4)!=started||!accounts.Contains(a))return null;
            existing.Add(a,row.IsDBNull(1)?null:new(match,a,row.GetString(1),row.GetString(2),row.GetInt64(3),started));
        }}
        if(existing.Count>0)return existing.Count==4?existing:null;
        if(ended||!createdHere)return null;
        // Caller must establish the match immediately; delayed invocation cannot reconstruct history.
        foreach(var a in accounts)if(!LockAccount(c,tx,a))return null;
        var selections=new Dictionary<Guid,RoyalFocusAtStart?>();
        foreach(var a in accounts)
        {
            var current=ReadFocus(c,tx,a);
            if(current!=null&&current.SelectedAt>started)return null;
            bool mayFreeze=false;
            if(current!=null)
            {
                var key=new RoyalContentRevision(current.CollectionId,current.CollectionRevision);
                using(var availability=Cmd(c,tx,"""
                    SELECT lifecycle_status FROM royal_content_availability_v1 WHERE collection_id=@id AND collection_revision=@rev FOR SHARE
                    """,("id",key.Id),("rev",key.Revision)))
                    mayFreeze=availability.ExecuteScalar() is short state&&state==(short)RoyalContentStatus.Active;
                var access=PostgresRoyalSchedule.Access(c,tx,a,key,started,!mayFreeze);
                mayFreeze=access is RoyalSeasonalAccess.Open or RoyalSeasonalAccess.ExistingProgressMayContinue;
            }
            selections.Add(a,current==null||!mayFreeze?null:new(match,a,current.CollectionId,current.CollectionRevision,current.Version,started));
        }
        foreach(var (a,focus) in selections)
        {
            using var add=Cmd(c,tx,"""
                INSERT INTO royal_match_focus_v1(match_id,account_id,collection_id,revision,focus_version,locked_at)
                VALUES(@m,@a,@id,@rev,@version,@at)
                """,("m",match),("a",a),("at",started));
            add.Parameters.Add("id",NpgsqlDbType.Text).Value=(object?)focus?.CollectionId??DBNull.Value;
            add.Parameters.Add("rev",NpgsqlDbType.Text).Value=(object?)focus?.CollectionRevision??DBNull.Value;
            add.Parameters.Add("version",NpgsqlDbType.Bigint).Value=(object?)focus?.FocusVersion??DBNull.Value;
            if(add.ExecuteNonQuery()!=1)throw new InvalidOperationException("Incomplete focus snapshot; rollback match creation.");
        }
        return selections;
    }

    private static bool LockAccount(NpgsqlConnection c,NpgsqlTransaction tx,Guid account)
    {using var cmd=Cmd(c,tx,"SELECT id FROM accounts WHERE id=@a AND status='active' FOR UPDATE",("a",account));return cmd.ExecuteScalar() is Guid;}
    private NpgsqlConnection Open(){var c=new NpgsqlConnection(connectionString);c.Open();return c;}
    private static NpgsqlCommand Cmd(NpgsqlConnection c,NpgsqlTransaction tx,string sql,params (string Name,object Value)[] p)
    {var cmd=new NpgsqlCommand(sql,c,tx);foreach(var x in p)cmd.Parameters.AddWithValue(x.Name,x.Value);return cmd;}
}
