using Npgsql;
using NpgsqlTypes;
namespace Hokmnameh.Api;

// Immutable explicit schedule; no default assumption for incomplete seasonal collections.
internal sealed class PostgresRoyalSchedule(string connectionString)
{
    internal RoyalPublicationDecision Publish(RoyalCollectionSchedule schedule,RoyalContentApproval approval)
    {
        if(!RoyalSeasonalCollections.CanPublish(schedule)||!approval.ValidFor(schedule.Collection,DateTimeOffset.UtcNow)||
            approval.ApprovedAt.Ticks%10!=0||!SponsoredSkinSnapshot.ValidSkinId(schedule.Policy.Id)||
            !SponsoredSkinSnapshot.ValidSkinId(schedule.Policy.Revision))return RoyalPublicationDecision.Conflict;
        using var c=Open();using var tx=c.BeginTransaction();
        using(var mutex=Cmd(c,tx,"SELECT pg_advisory_xact_lock(42008,10)"))mutex.ExecuteNonQuery();
        var existing=Read(c,tx,schedule.Collection);
        if(existing!=null)
        {
            var same=RoyalSeasonalCollections.CompareCommitted(schedule,[existing])==RoyalPublicationDecision.ExactReplay;
            using var prior=Cmd(c,tx,"SELECT approval_id,approved_at FROM royal_collection_schedules_v1 WHERE collection_id=@id AND collection_revision=@r",
                ("id",schedule.Collection.Id),("r",schedule.Collection.Revision));
            using var row=prior.ExecuteReader();return same&&row.Read()&&row.GetGuid(0)==approval.DecisionId&&row.GetFieldValue<DateTimeOffset>(1)==approval.ApprovedAt?
                RoyalPublicationDecision.ExactReplay:RoyalPublicationDecision.Conflict;
        }
        using(var guard=Cmd(c,tx,"SELECT EXISTS(SELECT 1 FROM royal_collection_registry_v1 WHERE collection_id=@id AND revision=@r)",
            ("id",schedule.Collection.Id),("r",schedule.Collection.Revision)))if(guard.ExecuteScalar() is not true)return RoyalPublicationDecision.Conflict;
        using var insert=Cmd(c,tx,"""
            INSERT INTO royal_collection_schedules_v1(collection_id,collection_revision,policy_id,policy_revision,period,season_id,
                starts_at,ends_before,archive_policy,approval_id,approved_at)
            VALUES(@id,@r,@p,@pr,@period,@season,@start,@end,@archive,@approval,@at) ON CONFLICT DO NOTHING
            """,("id",schedule.Collection.Id),("r",schedule.Collection.Revision),("p",schedule.Policy.Id),("pr",schedule.Policy.Revision),
            ("period",(short)schedule.Period),("approval",approval.DecisionId),("at",approval.ApprovedAt));
        insert.Parameters.Add("season",NpgsqlDbType.Text).Value=(object?)schedule.Season?.Id??DBNull.Value;
        insert.Parameters.Add("start",NpgsqlDbType.TimestampTz).Value=(object?)schedule.Season?.StartsAt??DBNull.Value;
        insert.Parameters.Add("end",NpgsqlDbType.TimestampTz).Value=(object?)schedule.Season?.EndsBefore??DBNull.Value;
        insert.Parameters.Add("archive",NpgsqlDbType.Smallint).Value=schedule.ArchivePolicy.HasValue?(short)schedule.ArchivePolicy.Value:DBNull.Value;
        if(insert.ExecuteNonQuery()!=1)return RoyalPublicationDecision.Conflict;
        tx.Commit();return RoyalPublicationDecision.InsertRevision;
    }

    internal static RoyalCollectionSchedule? Read(NpgsqlConnection c,NpgsqlTransaction tx,RoyalContentRevision key,
        DateTimeOffset? effectiveAt=null)
    {
        var at=effectiveAt??DateTimeOffset.UtcNow;
        if(at==default||at.Offset!=TimeSpan.Zero)return null;
        using var cmd=Cmd(c,tx,"""
            SELECT policy_id,policy_revision,period,season_id,starts_at,ends_before,archive_policy,approval_id,approved_at
            FROM royal_collection_schedules_v1 WHERE collection_id=@id AND collection_revision=@r
            """,("id",key.Id),("r",key.Revision));
        using var row=cmd.ExecuteReader();if(!row.Read())return null;
        // A schedule's content is immutable, but its authority does not
        // travel backward in time. A match-start/read cannot use a later
        // approval or a missing/empty approval identity.
        var approval=new RoyalContentApproval(key,row.GetGuid(7),row.GetFieldValue<DateTimeOffset>(8));
        if(!approval.ValidFor(key,at))return null;
        RankedSeasonWindow? season=row.IsDBNull(3)?null:new(row.GetString(3),row.GetFieldValue<DateTimeOffset>(4),row.GetFieldValue<DateTimeOffset>(5));
        RoyalArchivePolicy? archive=row.IsDBNull(6)?null:(RoyalArchivePolicy)row.GetInt16(6);
        var schedule=new RoyalCollectionSchedule(key,new(row.GetString(0),row.GetString(1)),(RoyalCollectionPeriod)row.GetInt16(2),season,archive,true);
        return RoyalSeasonalCollections.CanPublish(schedule)?schedule:null;
    }

    // Call under account lock; no assumed access if missing approval or lifecycle.
    internal static RoyalSeasonalAccess Access(NpgsqlConnection c,NpgsqlTransaction tx,Guid account,RoyalContentRevision key,DateTimeOffset at,bool paused)
    {
        using var query=Cmd(c,tx,"""
            SELECT EXISTS(SELECT 1 FROM royal_player_pieces_v1 WHERE account_id=@a AND collection_id=@id
              AND collection_revision=@r AND compensation_id IS NULL)
            """,("a",account),("id",key.Id),("r",key.Revision));
        bool progress=query.ExecuteScalar() is true;
        var schedule=Read(c,tx,key,at);
        return schedule==null?(progress?RoyalSeasonalAccess.ExistingProgressOnly:RoyalSeasonalAccess.Unavailable):
            RoyalSeasonalCollections.AccessAt(schedule,at,paused,progress);
    }
    private NpgsqlConnection Open(){var c=new NpgsqlConnection(connectionString);c.Open();return c;}
    private static NpgsqlCommand Cmd(NpgsqlConnection c,NpgsqlTransaction tx,string sql,params (string Name,object Value)[] args)
    {var cmd=new NpgsqlCommand(sql,c,tx);foreach(var a in args)cmd.Parameters.AddWithValue(a.Name,a.Value);return cmd;}
}
