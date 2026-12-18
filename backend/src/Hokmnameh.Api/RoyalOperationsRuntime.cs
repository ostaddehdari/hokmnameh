using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Hokmnameh.Api;
internal sealed record RoyalFeedEntry(long Sequence,string CollectionId,string Revision,long Version,RoyalContentStatus Status,DateTimeOffset ChangedAt);
internal sealed record RoyalQueueDepth(long Pending,DateTimeOffset? Oldest);
internal sealed record RoyalOpsBacklog(RoyalQueueDepth Awards,RoyalQueueDepth Grants,RoyalQueueDepth Notices,long UnpublishedRegistryNotices);
internal sealed record RoyalOpsCycle(DateTimeOffset At,int AwardsAcknowledged,int GrantsSettled,int NoticesPublished,int Held,int Conflicts,int Errors);
internal sealed record RoyalOpsReport(RoyalOpsBacklog Backlog,RoyalOpsCycle? LastCycle,string AlertState,int? WarningAgeSeconds);

internal interface IRoyalOperationsAuthority
{
    Task<bool> IsAdminAsync(Guid actor,CancellationToken ct);
    // Must read committed hold evidence under the ledger's existing account lock.
    // Null is unknown and holds; this resolver must never acquire match locks.
    bool? ReadReviewHold(NpgsqlConnection c,NpgsqlTransaction tx,RoyalRewardKey key);
}

internal sealed class RoyalLifecycleFeed(string cs)
{
    internal int Publish(int limit)
    {
        if(limit is <1 or >200)throw new ArgumentOutOfRangeException(nameof(limit));
        using var c=new NpgsqlConnection(cs);c.Open();using var tx=c.BeginTransaction();
        // Serialize publication (not lifecycle writes) so a feed cursor cannot
        // skip a lower sequence committed by a slower concurrent publisher.
        using(var guard=new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('royal-lifecycle-feed-v1',0))",c,tx))
            guard.ExecuteScalar();
        using var cmd=new NpgsqlCommand("""
            INSERT INTO royal_content_feed_v1(evidence_id)
            SELECT n.evidence_id FROM royal_content_notification_outbox_v1 n
            JOIN royal_collection_registry_v1 r ON r.collection_id=n.collection_id AND r.revision=n.collection_revision
            WHERE NOT EXISTS(SELECT 1 FROM royal_content_feed_v1 f WHERE f.evidence_id=n.evidence_id)
            ORDER BY n.enqueued_at,n.evidence_id LIMIT @limit ON CONFLICT DO NOTHING
            """,c,tx);
        cmd.Parameters.AddWithValue("limit",limit);var count=cmd.ExecuteNonQuery();tx.Commit();return count;
    }
    internal IReadOnlyList<RoyalFeedEntry> Read(long after,int limit)
    {
        if(after<0||limit is <1 or >100)throw new ArgumentOutOfRangeException();
        using var c=new NpgsqlConnection(cs);c.Open();
        using var cmd=new NpgsqlCommand("""
            SELECT f.feed_sequence,n.collection_id,n.collection_revision,n.lifecycle_version,n.lifecycle_status,n.enqueued_at
            FROM royal_content_feed_v1 f JOIN royal_content_notification_outbox_v1 n USING(evidence_id)
            WHERE f.feed_sequence>@after ORDER BY f.feed_sequence LIMIT @limit
            """,c);
        cmd.Parameters.AddWithValue("after",after);cmd.Parameters.AddWithValue("limit",limit);
        using var r=cmd.ExecuteReader();var rows=new List<RoyalFeedEntry>();
        while(r.Read())rows.Add(new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetInt64(3),(RoyalContentStatus)r.GetInt16(4),
            r.GetFieldValue<DateTimeOffset>(5)));
        return rows;
    }
    internal RoyalOpsBacklog Backlog()
    {
        using var c=new NpgsqlConnection(cs);c.Open();
        using var cmd=new NpgsqlCommand("""
            WITH a AS (SELECT count(*) n,min(created_at) oldest FROM royal_award_outbox_v1 WHERE delivered_at IS NULL),
            g AS (SELECT count(*) n,min(o.enqueued_at) oldest FROM royal_grant_outbox_v1 o
                WHERE NOT EXISTS(SELECT 1 FROM royal_grant_settlements_v1 s
                    WHERE (s.account_id,s.collection_id,s.collection_revision)=(o.account_id,o.collection_id,o.collection_revision))),
            p AS (SELECT count(*) n,min(o.enqueued_at) oldest FROM royal_content_notification_outbox_v1 o
                JOIN royal_collection_registry_v1 r ON r.collection_id=o.collection_id AND r.revision=o.collection_revision
                WHERE NOT EXISTS(SELECT 1 FROM royal_content_feed_v1 f WHERE f.evidence_id=o.evidence_id)),
            invalid AS (SELECT count(*) n FROM royal_content_notification_outbox_v1 o
                WHERE NOT EXISTS(SELECT 1 FROM royal_collection_registry_v1 r WHERE r.collection_id=o.collection_id AND r.revision=o.collection_revision))
            SELECT a.n,a.oldest,g.n,g.oldest,p.n,p.oldest,invalid.n FROM a,g,p,invalid
            """,c);
        using var r=cmd.ExecuteReader();if(!r.Read())throw new InvalidOperationException("Missing operations aggregate.");
        RoyalQueueDepth Depth(int i)=>new(r.GetInt64(i),r.IsDBNull(i+1)?null:r.GetFieldValue<DateTimeOffset>(i+1));
        return new(Depth(0),Depth(2),Depth(4),r.GetInt64(6));
    }
}

// Bounded cursor sweeps wrap at end; a held or failed old row never
// permanently starves newer work. Storage adapters own idempotency and locks.
internal sealed class RoyalOperationsRuntime
{
    private readonly string _database;
    private readonly RoyalAwardCompletionConsumer _awards;
    private readonly RoyalRewardLedger _rewards;
    private readonly PostgresRoyalRegistry _registry;
    private readonly RoyalLifecycleFeed _feed;
    private readonly TimeProvider _clock;
    private readonly int? _warningAgeSeconds;
    private readonly object _gate=new();
    private RoyalAwardNotification? _awardCursor;
    private RoyalPendingGrant? _grantCursor;
    private RoyalOpsCycle? _last;
    internal RoyalOperationsRuntime(string cs,IRoyalOperationsAuthority authority,TimeProvider clock,int? warningAgeSeconds)
    {
        if(warningAgeSeconds is <=0 or >604800)throw new ArgumentOutOfRangeException(nameof(warningAgeSeconds));
        _database=cs;_clock=clock;_warningAgeSeconds=warningAgeSeconds;_registry=new(cs);_feed=new(cs);
        _rewards=new(cs,authority.ReadReviewHold,clock);
        _awards=new(cs,_rewards,(id,rev)=>_registry.Read(new(id,rev)) is { } item?new(item.Definition,item.Reward):null);
    }
    internal RoyalOpsCycle? Last=>Volatile.Read(ref _last);
    internal RoyalLifecycleFeed Feed=>_feed;
    internal PostgresRoyalRegistry Registry=>_registry;
    internal RoyalOpsCycle RunOnce(int limit,CancellationToken ct=default)
    {
        if(limit is <1 or >50)throw new ArgumentOutOfRangeException(nameof(limit));
        lock(_gate)
        {
            int awards=0,grants=0,notices=0,held=0,conflicts=0,errors=0;
            try
            {
                var rows=_awards.ReadPending(limit,_awardCursor);
                if(rows.Count==0&&_awardCursor!=null){_awardCursor=null;rows=_awards.ReadPending(limit);}
                foreach(var row in rows)
                {
                    ct.ThrowIfCancellationRequested();_awardCursor=row;
                    try{switch(_awards.Process(row)){case RoyalAwardConsumption.Acknowledged:awards++;break;
                        case RoyalAwardConsumption.Pending:held++;break;case RoyalAwardConsumption.Conflict:conflicts++;break;}}
                    catch(Exception e) when(e is NpgsqlException or InvalidOperationException or ArgumentException){errors++;}
                }
            }
            catch(NpgsqlException){errors++;}
            try
            {
                var rows=_rewards.ReadPending(limit,_grantCursor);
                if(rows.Count==0&&_grantCursor!=null){_grantCursor=null;rows=_rewards.ReadPending(limit);}
                foreach(var row in rows)
                {
                    ct.ThrowIfCancellationRequested();_grantCursor=row;
                    try
                    {
                        var binding=_registry.Read(new(row.Key.CollectionId,row.Key.CollectionRevision));
                        if(binding==null){held++;continue;}
                        switch(_rewards.Deliver(row,binding.Definition,binding.Reward))
                        {
                            case RoyalReconciliationStatus.Settled:grants++;break;
                            case RoyalReconciliationStatus.Pending:case RoyalReconciliationStatus.Held:held++;break;
                            case RoyalReconciliationStatus.Conflict:conflicts++;break;
                        }
                    }
                    catch(Exception e) when(e is NpgsqlException or InvalidOperationException or ArgumentException){errors++;}
                }
            }
            catch(NpgsqlException){errors++;}
            ct.ThrowIfCancellationRequested();
            try{notices=_feed.Publish(limit);}catch(NpgsqlException){errors++;}
            var cycle=new RoyalOpsCycle(_clock.GetUtcNow(),awards,grants,notices,held,conflicts,errors);Volatile.Write(ref _last,cycle);return cycle;
        }
    }
    internal Task<RoyalHealthReport?> HealthAsync(RoyalHealthWindow window,CancellationToken ct)=>RoyalHealthReadStore.ReadAsync(_database,window,ct);
    internal RoyalOpsReport Report()
    {
        var depth=_feed.Backlog();var last=Last;
        var oldest=new[]{depth.Awards.Oldest,depth.Grants.Oldest,depth.Notices.Oldest}
            .Where(x=>x.HasValue).Min();
        var stale=_warningAgeSeconds.HasValue&&oldest.HasValue&&(_clock.GetUtcNow()-oldest.Value).TotalSeconds>=_warningAgeSeconds;
        var alert=last is {Errors:>0}||last is {Conflicts:>0}?"worker_attention":
            depth.UnpublishedRegistryNotices>0?"unresolved_registry_notice":
            stale?"backlog_age":last==null?"not_run":_warningAgeSeconds==null?"threshold_unconfigured":"normal";
        return new(depth,last,alert,_warningAgeSeconds);
    }
}
internal sealed class RoyalOperationsHostedService(RoyalOperationsRuntime? runtime,TimeSpan interval):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if(runtime==null)return;
        using var timer=new PeriodicTimer(interval);
        do
        {
            if(stoppingToken.IsCancellationRequested)return;
            runtime.RunOnce(20,stoppingToken);
        }while(await timer.WaitForNextTickAsync(stoppingToken));
    }
}
