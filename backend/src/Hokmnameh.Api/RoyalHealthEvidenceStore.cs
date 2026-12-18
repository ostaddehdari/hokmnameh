using Npgsql;

namespace Hokmnameh.Api;

internal abstract record RoyalHealthFact(Guid EvidenceId,DateTimeOffset ObservedAt,string SourceVersion);
internal sealed record RoyalAwardHealthFact(Guid EvidenceId,DateTimeOffset ObservedAt,string SourceVersion,
    Guid MatchId,Guid AccountId,Guid ReviewerId,bool Accurate):RoyalHealthFact(EvidenceId,ObservedAt,SourceVersion);
internal sealed record RoyalClaimHealthFact(Guid EvidenceId,DateTimeOffset ObservedAt,string SourceVersion,
    RoyalRewardKey Claim,Guid ReviewerId,bool Held):RoyalHealthFact(EvidenceId,ObservedAt,SourceVersion);
internal sealed record RoyalNoticeDeliveryFact(Guid EvidenceId,DateTimeOffset ObservedAt,string SourceVersion,
    Guid ConsentEvidenceId):RoyalHealthFact(EvidenceId,ObservedAt,SourceVersion);
internal sealed record RoyalNoticeFeedbackFact(Guid EvidenceId,DateTimeOffset ObservedAt,string SourceVersion,
    Guid DeliveryId,bool Annoyed):RoyalHealthFact(EvidenceId,ObservedAt,SourceVersion);

// Authority must verify the exact immutable source fact, reviewer independence
// or consent-at-delivery and response ownership. It is intentionally not
// registered by default. Publication to the lifecycle feed is NOT delivery.
internal interface IRoyalHealthEvidenceAuthority
{
    Task<bool> VerifyAsync(RoyalHealthFact fact,CancellationToken ct);
}
internal enum RoyalHealthFactWrite { Appended, Replay, Unavailable, Conflict }
internal sealed class RoyalHealthEvidenceStore(string cs,IRoyalHealthEvidenceAuthority authority,TimeProvider? clock=null)
{
    private readonly TimeProvider _clock=clock??TimeProvider.System;
    internal async Task<RoyalHealthFactWrite> RecordAsync(RoyalHealthFact fact,CancellationToken ct=default)
    {
        if(fact==null||fact.EvidenceId==Guid.Empty||fact.SourceVersion is not {Length:>0 and <=128}||
            string.IsNullOrWhiteSpace(fact.SourceVersion)||fact.ObservedAt<DateTimeOffset.UnixEpoch||
            fact.ObservedAt>_clock.GetUtcNow()||!await authority.VerifyAsync(fact,ct))return RoyalHealthFactWrite.Unavailable;
        string insert,exact;
        List<(string Name,object Value)> args=[("e",fact.EvidenceId),("time",fact.ObservedAt.ToUniversalTime()),("source",fact.SourceVersion)];
        switch(fact)
        {
            case RoyalAwardHealthFact a when a.MatchId!=Guid.Empty&&a.AccountId!=Guid.Empty&&a.ReviewerId!=Guid.Empty&&a.ReviewerId!=a.AccountId:
                args.AddRange([("m",a.MatchId),("a",a.AccountId),("r",a.ReviewerId),("accurate",a.Accurate)]);
                insert="""
                    INSERT INTO royal_health_award_reviews_v1(evidence_id,match_id,account_id,reviewer_id,accurate,observed_at,source_version)
                    SELECT @e,@m,@a,@r,@accurate,@time,@source WHERE EXISTS(
                        SELECT 1 FROM royal_piece_awards_v1 WHERE match_id=@m AND account_id=@a AND created_at<=@time)
                    ON CONFLICT DO NOTHING
                    """;
                exact="""
                    SELECT EXISTS(SELECT 1 FROM royal_health_award_reviews_v1
                    WHERE evidence_id=@e AND match_id=@m AND account_id=@a AND reviewer_id=@r
                        AND accurate=@accurate AND observed_at=@time AND source_version=@source)
                    """;
                break;
            case RoyalClaimHealthFact x when x.Claim.AccountId!=Guid.Empty&&x.ReviewerId!=Guid.Empty&&
                x.Claim.AccountId!=x.ReviewerId&&!string.IsNullOrWhiteSpace(x.Claim.CollectionId)&&
                !string.IsNullOrWhiteSpace(x.Claim.CollectionRevision):
                args.AddRange([("a",x.Claim.AccountId),("c",x.Claim.CollectionId),("v",x.Claim.CollectionRevision),
                    ("r",x.ReviewerId),("held",x.Held)]);
                insert="""
                    INSERT INTO royal_health_claim_reviews_v1(evidence_id,account_id,collection_id,collection_revision,reviewer_id,held,observed_at,source_version)
                    SELECT @e,@a,@c,@v,@r,@held,@time,@source WHERE EXISTS(
                        SELECT 1 FROM royal_grant_outbox_v1 WHERE account_id=@a AND collection_id=@c
                            AND collection_revision=@v AND enqueued_at<=@time)
                    ON CONFLICT DO NOTHING
                    """;
                exact="""
                    SELECT EXISTS(SELECT 1 FROM royal_health_claim_reviews_v1
                    WHERE evidence_id=@e AND account_id=@a AND collection_id=@c AND collection_revision=@v
                        AND reviewer_id=@r AND held=@held AND observed_at=@time AND source_version=@source)
                    """;
                break;
            case RoyalNoticeDeliveryFact d when d.ConsentEvidenceId!=Guid.Empty&&d.ConsentEvidenceId!=d.EvidenceId:
                args.Add(("consent",d.ConsentEvidenceId));
                insert="""
                    INSERT INTO royal_health_notice_deliveries_v1(evidence_id,consent_evidence_id,observed_at,source_version)
                    VALUES(@e,@consent,@time,@source) ON CONFLICT DO NOTHING
                    """;
                exact="""
                    SELECT EXISTS(SELECT 1 FROM royal_health_notice_deliveries_v1
                    WHERE evidence_id=@e AND consent_evidence_id=@consent AND observed_at=@time AND source_version=@source)
                    """;
                break;
            case RoyalNoticeFeedbackFact f when f.DeliveryId!=Guid.Empty&&f.DeliveryId!=f.EvidenceId:
                args.AddRange([("d",f.DeliveryId),("annoyed",f.Annoyed)]);
                insert="""
                    INSERT INTO royal_health_notice_feedback_v1(evidence_id,delivery_id,annoyed,observed_at,source_version)
                    SELECT @e,@d,@annoyed,@time,@source WHERE EXISTS(
                        SELECT 1 FROM royal_health_notice_deliveries_v1 WHERE evidence_id=@d AND observed_at<=@time)
                    ON CONFLICT DO NOTHING
                    """;
                exact="""
                    SELECT EXISTS(SELECT 1 FROM royal_health_notice_feedback_v1
                    WHERE evidence_id=@e AND delivery_id=@d AND annoyed=@annoyed AND observed_at=@time AND source_version=@source)
                    """;
                break;
            default:return RoyalHealthFactWrite.Unavailable;
        }
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        NpgsqlCommand Command(string sql)
        {
            var cmd=new NpgsqlCommand(sql,c,tx);
            foreach(var (name,value) in args)cmd.Parameters.AddWithValue(name,value);
            return cmd;
        }
        await using var write=Command(insert);
        if(await write.ExecuteNonQueryAsync(ct)==1){await tx.CommitAsync(ct);return RoyalHealthFactWrite.Appended;}
        // Separate READ COMMITTED statement sees the winner of a concurrent
        // insert. A different outcome, missing cohort or wrong receipt cannot
        // be accepted as an exact replay.
        await using var read=Command(exact);
        var replay=await read.ExecuteScalarAsync(ct) is true;await tx.CommitAsync(ct);
        return replay?RoyalHealthFactWrite.Replay:RoyalHealthFactWrite.Conflict;
    }
}
