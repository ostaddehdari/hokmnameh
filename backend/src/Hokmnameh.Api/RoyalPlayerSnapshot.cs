using System.Data;
using Npgsql;

namespace Hokmnameh.Api;

// Own-account read model. No draft seeding, reward grant, hidden proof, account
// identifiers of peers or inferred ownership. A bounded result fails closed
// instead of silently truncating a collection or its pieces.
internal sealed record RoyalPlayerCollection(string CollectionId,string Revision,string TitleFa,string TitleEn,
    string ClassificationFa,string ClassificationEn,string ArtworkKey,string RewardKind,string RewardAsset,
    string Lifecycle,string Period,string? SeasonId,string Access,string[] Pieces,string[] OwnedPieces,
    bool Completed,bool Entitled,string ClaimStatus,bool Focused,bool CanSelect);
internal sealed record RoyalPlayerSnapshot(int SchemaVersion,long FocusVersion,RoyalPlayerCollection[] Collections,bool ClaimCommandEnabled,RoyalOwnShowcase? Showcase=null,RoyalHallPlayerView? Hall=null);
internal sealed class RoyalPlayerSnapshotStore(string cs,bool claimCommandEnabled=false)
{
    internal RoyalPlayerSnapshot? Read(Guid actor,DateTimeOffset now)
    {
        if(actor==Guid.Empty||now.Offset!=TimeSpan.Zero)return null;
        using var c=new NpgsqlConnection(cs);c.Open();
        using var tx=c.BeginTransaction(IsolationLevel.RepeatableRead);
        using(var readOnly=new NpgsqlCommand("SET TRANSACTION READ ONLY",c,tx))readOnly.ExecuteNonQuery();
        using(var account=new NpgsqlCommand("SELECT 1 FROM accounts WHERE id=@a AND status='active'",c,tx))
        {account.Parameters.AddWithValue("a",actor);if(account.ExecuteScalar() is null)return null;}
        long version=0;RoyalContentRevision? focus=null;
        using(var q=new NpgsqlCommand("SELECT collection_id,revision,version FROM royal_active_focus_v1 WHERE account_id=@a",c,tx))
        {
            q.Parameters.AddWithValue("a",actor);using var row=q.ExecuteReader();
            if(row.Read()){focus=new(row.GetString(0),row.GetString(1));version=row.GetInt64(2);}
        }
        // Only committed publication rows with canonical lifecycle and schedule.
        var keys=new List<(RoyalContentRevision Key,RoyalContentStatus Status)>();
        using(var q=new NpgsqlCommand("""
            SELECT r.collection_id,r.revision,a.lifecycle_status
            FROM royal_collection_registry_v1 r
            JOIN royal_content_availability_v1 a ON (a.collection_id,a.collection_revision)=(r.collection_id,r.revision)
            JOIN royal_collection_schedules_v1 s ON (s.collection_id,s.collection_revision)=(r.collection_id,r.revision)
            ORDER BY r.collection_id,r.revision LIMIT 65
            """,c,tx))
        {
            using var r=q.ExecuteReader();
            while(r.Read())keys.Add((new(r.GetString(0),r.GetString(1)),(RoyalContentStatus)r.GetInt16(2)));
        }
        if(keys.Count>64)return null;
        var stories=RoyalStoryRegistryStore.ReadRegistry(c,tx);
        var entries=new List<RoyalPlayerCollection>();
        foreach(var (key,lifecycle) in keys)
        {
            var entry=PostgresRoyalRegistry.Read(c,tx,key);
            var schedule=PostgresRoyalSchedule.Read(c,tx,key,now);
            if(entry is null||schedule is null||!Enum.IsDefined(lifecycle))return null;
            var def=entry.Definition;
            var fa=RoyalShowcaseContent.Fiction(stories,def.Story,true);
            var en=RoyalShowcaseContent.Fiction(stories,def.Story,false);
            if(fa is null||en is null)return null;
            string[] owned;
            bool completed,entitled,claimed,settled;
            using(var q=new NpgsqlCommand("""
                SELECT ARRAY(SELECT piece_id FROM royal_player_pieces_v1
                    WHERE account_id=@a AND collection_id=@id AND collection_revision=@rev AND compensation_id IS NULL),
                    EXISTS(SELECT 1 FROM royal_completions_v1 WHERE account_id=@a AND collection_id=@id AND collection_revision=@rev),
                    EXISTS(SELECT 1 FROM royal_entitlements_v1 WHERE account_id=@a AND collection_id=@id AND collection_revision=@rev),
                    EXISTS(SELECT 1 FROM royal_claims_v1 WHERE account_id=@a AND collection_id=@id AND collection_revision=@rev),
                    EXISTS(SELECT 1 FROM royal_grant_settlements_v1 WHERE account_id=@a AND collection_id=@id AND collection_revision=@rev)
                """,c,tx))
            {
                q.Parameters.AddWithValue("a",actor);q.Parameters.AddWithValue("id",key.Id);q.Parameters.AddWithValue("rev",key.Revision);
                using var r=q.ExecuteReader();if(!r.Read())return null;
                owned=r.GetFieldValue<string[]>(0);completed=r.GetBoolean(1);entitled=r.GetBoolean(2);
                claimed=r.GetBoolean(3);settled=r.GetBoolean(4);
            }
            if(owned.Distinct().Count()!=owned.Length||owned.Any(x=>!def.OrderedPieces.Contains(x))||
                completed!=entitled||claimed&&!entitled||settled&&!claimed)return null;
            var access=RoyalSeasonalCollections.AccessAt(schedule,now,entry.Paused,owned.Length>0);
            // Archived/paused non-owned entries stay omitted except a retained
            // Focus or historical completion, which are displayed read-only.
            if(access==RoyalSeasonalAccess.Unavailable&&focus!=key&&!completed&&lifecycle!=RoyalContentStatus.Active)continue;
            bool selectable=lifecycle==RoyalContentStatus.Active&&
                access is RoyalSeasonalAccess.Open or RoyalSeasonalAccess.ExistingProgressMayContinue;
            entries.Add(new(key.Id,key.Revision,fa.Title,en.Title,fa.ClassificationLabel,en.ClassificationLabel,
                fa.ArtworkKey,entry.Reward.Kind.ToString(),entry.Reward.AssetKey,lifecycle.ToString(),
                schedule.Period.ToString(),schedule.Season?.Id,access.ToString(),def.OrderedPieces.ToArray(),
                def.OrderedPieces.Where(owned.Contains).ToArray(),completed,entitled,
                settled?"Claimed":claimed?"Pending":entitled?"Entitled":"Unavailable",focus==key,selectable));
        }
        tx.Commit();return new(1,version,entries.ToArray(),claimCommandEnabled);
    }
}
