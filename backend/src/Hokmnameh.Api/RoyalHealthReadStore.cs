using Npgsql;

namespace Hokmnameh.Api;

// All cohort denominators and numerators are calculated from one PostgreSQL
// statement snapshot. No caller-supplied counts or inferred outcomes.
internal static class RoyalHealthReadStore
{
    private const long MaxCohortRows=10_000;
    internal static async Task<RoyalHealthReport?> ReadAsync(string database,RoyalHealthWindow window,CancellationToken ct=default)
    {
        if(!window.Valid||window.EndExclusive>DateOnly.FromDateTime(DateTime.UtcNow))throw new ArgumentException("Closed UTC day window required.");
        var options=new NpgsqlConnectionStringBuilder(database)
        {Pooling=false,Timeout=5,CommandTimeout=5,ApplicationName="hokmnameh-royal-health"};
        await using var c=new NpgsqlConnection(options.ConnectionString);await c.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await using(var readOnly=new NpgsqlCommand("SET TRANSACTION READ ONLY",c,tx))await readOnly.ExecuteNonQueryAsync(ct);
        await using var cmd=new NpgsqlCommand("""
            WITH award_cohort AS MATERIALIZED (
                SELECT match_id,account_id FROM royal_piece_awards_v1
                WHERE created_at>=@start AND created_at<@end LIMIT 10001
            ), completion_cohort AS MATERIALIZED (
                SELECT 1 FROM royal_completions_v1
                WHERE completed_at>=@start AND completed_at<@end LIMIT 10001
            ), claim_cohort AS MATERIALIZED (
                SELECT account_id,collection_id,collection_revision FROM royal_grant_outbox_v1
                WHERE enqueued_at>=@start AND enqueued_at<@end LIMIT 10001
            ), notice_cohort AS MATERIALIZED (
                SELECT evidence_id FROM royal_health_notice_deliveries_v1
                WHERE observed_at>=@start AND observed_at<@end LIMIT 10001
            ), reviewed AS (
                SELECT r.accurate FROM award_cohort a
                JOIN royal_health_award_reviews_v1 r USING(match_id,account_id) WHERE r.observed_at<@end
            ), evaluated AS (
                SELECT r.held FROM claim_cohort c
                JOIN royal_health_claim_reviews_v1 r USING(account_id,collection_id,collection_revision) WHERE r.observed_at<@end
            ), feedback AS (
                SELECT f.annoyed FROM notice_cohort d
                JOIN royal_health_notice_feedback_v1 f ON f.delivery_id=d.evidence_id WHERE f.observed_at<@end
            )
            SELECT (SELECT count(*) FROM award_cohort),
                (SELECT count(*) FROM award_cohort a JOIN royal_award_compensations_v1 r USING(match_id,account_id) WHERE r.corrected_at<@end),
                (SELECT count(*) FROM completion_cohort),
                (SELECT count(*) FROM claim_cohort),
                (SELECT count(*) FROM claim_cohort c JOIN royal_grant_settlements_v1 s USING(account_id,collection_id,collection_revision) WHERE s.settled_at<@end),
                (SELECT count(*) FROM reviewed),(SELECT count(*) FROM reviewed WHERE accurate),
                (SELECT count(*) FROM evaluated),(SELECT count(*) FROM evaluated WHERE held),
                (SELECT count(*) FROM notice_cohort),(SELECT count(*) FROM feedback),(SELECT count(*) FROM feedback WHERE annoyed)
            """,c,tx);
        cmd.Parameters.AddWithValue("start",window.StartInclusive.ToDateTime(TimeOnly.MinValue,DateTimeKind.Utc));
        cmd.Parameters.AddWithValue("end",window.EndExclusive.ToDateTime(TimeOnly.MinValue,DateTimeKind.Utc));
        await using var row=await cmd.ExecuteReaderAsync(ct);if(!await row.ReadAsync(ct))return null;
        long n(int i)=>row.GetInt64(i);
        if(n(0)>MaxCohortRows||n(2)>MaxCohortRows||n(3)>MaxCohortRows||n(9)>MaxCohortRows)return null;
        RoyalHealthReviewCounts? review=n(5)==0&&n(7)==0?null:new(n(5),n(6),n(7),n(8));
        RoyalHealthNotificationCounts? notices=n(9)==0?null:new(n(9),n(10),n(11));
        return RoyalOperationalHealth.Summarize(window,new(n(0),n(1),n(2),n(3),n(4)),new(window,review,notices));
    }
}
