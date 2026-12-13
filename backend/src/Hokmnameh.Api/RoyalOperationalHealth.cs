namespace Hokmnameh.Api;

internal readonly record struct RoyalHealthWindow(DateOnly StartInclusive, DateOnly EndExclusive)
{
    internal bool Valid => StartInclusive != default && EndExclusive.DayNumber - StartInclusive.DayNumber is >= 1 and <= 31;
}

internal sealed record RoyalHealthLedgerCounts(long PiecesAwarded, long PiecesCompensated, long CollectionsCompleted,
    long Claims, long ClaimsSettled);

// From a trusted, deduplicated cohort summary for the exact report window.
// Unknown inputs stay absent. This surface accepts no account or device IDs.
internal sealed record RoyalHealthReviewCounts(long ReviewedAwards, long ConfirmedAccurateAwards,
    long EvaluatedClaims, long ReviewHeldClaims);
internal sealed record RoyalHealthNotificationCounts(long ConsentedDeliveries, long FeedbackResponses, long AnnoyedResponses);
internal sealed record RoyalHealthEvidence(RoyalHealthWindow Window, RoyalHealthReviewCounts? Review,
    RoyalHealthNotificationCounts? Notifications);

internal sealed record RoyalHealthReport(RoyalHealthWindow Window, RoyalHealthLedgerCounts Counts, long ClaimsPending,
    RoyalHealthReviewCounts? Review, RoyalHealthNotificationCounts? Notifications, double? AwardAccuracy,
    double? ClaimCompletionRate, double? ReviewHoldRate, double? NotificationFeedbackCoverage,
    double? NotificationAnnoyanceRate);

internal static class RoyalOperationalHealth
{
    internal static RoyalHealthReport Summarize(RoyalHealthWindow window, RoyalHealthLedgerCounts counts,
        RoyalHealthEvidence? evidence = null)
    {
        ArgumentNullException.ThrowIfNull(counts);
        if (!window.Valid ||
            !Subset(counts.PiecesCompensated, counts.PiecesAwarded) ||
            !Subset(counts.ClaimsSettled, counts.Claims) || counts.CollectionsCompleted < 0 ||
            (evidence is not null && evidence.Window != window))
            throw new ArgumentException("The Royal report window or ledger cohort is invalid.");

        var review = evidence?.Review;
        var notifications = evidence?.Notifications;
        if (review is not null && (!Subset(review.ReviewedAwards, counts.PiecesAwarded) ||
            !Subset(review.ConfirmedAccurateAwards, review.ReviewedAwards) ||
            !Subset(review.EvaluatedClaims, counts.Claims) ||
            !Subset(review.ReviewHeldClaims, review.EvaluatedClaims)))
            throw new ArgumentException("The Royal review cohort is invalid.");
        if (notifications is not null && (!Subset(notifications.FeedbackResponses, notifications.ConsentedDeliveries) ||
            !Subset(notifications.AnnoyedResponses, notifications.FeedbackResponses)))
            throw new ArgumentException("The Royal notification cohort is invalid.");

        return new(window, counts, counts.Claims - counts.ClaimsSettled, review, notifications,
            Rate(review?.ConfirmedAccurateAwards, review?.ReviewedAwards),
            Rate(counts.ClaimsSettled, counts.Claims),
            Rate(review?.ReviewHeldClaims, review?.EvaluatedClaims),
            Rate(notifications?.FeedbackResponses, notifications?.ConsentedDeliveries),
            Rate(notifications?.AnnoyedResponses, notifications?.FeedbackResponses));
    }

    private static bool Subset(long count, long total) => count >= 0 && count <= total;
    private static double? Rate(long? count, long? total) =>
        count is long numerator && total is long denominator && denominator > 0
            ? (double)numerator / denominator
            : null;
}
