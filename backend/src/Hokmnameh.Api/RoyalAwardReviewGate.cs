namespace Hokmnameh.Api;

[Flags]
internal enum RoyalReviewSignal { None = 0, RepeatedResultPattern = 1, EarlyForfeit = 2, BotSubstitution = 4 }
internal enum RoyalReviewDisposition { Pending = 1, Cleared, Rejected }
internal enum RoyalReviewGateStatus { Clear, AwaitingReview, Ineligible, ConflictingEvidence }

// A trusted adjudication worker supplies the committed receipt for this
// exact result and policy. No flag is a finding, and no flag alone sanctions
// or revokes anything. Client data cannot supply policy or review evidence.
internal sealed record RoyalAwardReviewReceipt(Guid EvidenceId, Guid MatchId, Guid ResultId, Guid AccountId,
    string PolicyRevision, RoyalReviewSignal Signals, RoyalReviewDisposition Disposition, DateTimeOffset ReviewedAt);

internal static class RoyalAwardReviewGate
{
    private const RoyalReviewSignal AllowedSignals =
        RoyalReviewSignal.RepeatedResultPattern | RoyalReviewSignal.EarlyForfeit | RoyalReviewSignal.BotSubstitution;

    internal static RoyalReviewGateStatus Evaluate(Guid account, RoyalAdjudicatedMatch match,
        string approvedPolicyRevision, RoyalAwardReviewReceipt? receipt)
    {
        ArgumentNullException.ThrowIfNull(match);
        if (account == Guid.Empty || match.MatchId == Guid.Empty || match.ResultId == Guid.Empty ||
            string.IsNullOrWhiteSpace(approvedPolicyRevision) || approvedPolicyRevision.Length > 128)
            return RoyalReviewGateStatus.ConflictingEvidence;

        if (match.Mode != RoyalMatchMode.Ranked || match.Status == RoyalAdjudicationStatus.Voided)
            return RoyalReviewGateStatus.Ineligible;
        if (match.Status != RoyalAdjudicationStatus.Final || receipt is null)
            return RoyalReviewGateStatus.AwaitingReview;

        if (receipt.EvidenceId == Guid.Empty || receipt.MatchId != match.MatchId || receipt.ResultId != match.ResultId ||
            receipt.AccountId != account || receipt.PolicyRevision != approvedPolicyRevision ||
            (receipt.Signals & ~AllowedSignals) != 0 || !Enum.IsDefined(receipt.Disposition) ||
            receipt.ReviewedAt == default || receipt.ReviewedAt.Offset != TimeSpan.Zero ||
            receipt.ReviewedAt < match.AdjudicatedAt)
            return RoyalReviewGateStatus.ConflictingEvidence;

        return receipt.Disposition switch
        {
            RoyalReviewDisposition.Cleared => RoyalReviewGateStatus.Clear,
            RoyalReviewDisposition.Rejected => RoyalReviewGateStatus.Ineligible,
            _ => RoyalReviewGateStatus.AwaitingReview
        };
    }
}
