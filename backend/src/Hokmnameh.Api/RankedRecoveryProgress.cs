namespace Hokmnameh.Api;

// Evidence must already be adjudicated as an eligible completed game under
// the decision's versioned rules (including any mode and human-play rules).
// No client or transport event is accepted as evidence on its own.
internal readonly record struct RankedRecoveryCompletion(Guid AccountId, Guid MatchId,
    Guid DecisionId, string PolicyVersion, DateTimeOffset ConfirmedCompletedAt);

internal readonly record struct RankedRecoveryWindow(Guid AccountId, Guid DecisionId,
    string PolicyVersion, DateTimeOffset BeginsAt, DateTimeOffset EndsBefore, int RequiredCompletions);

internal readonly record struct RankedRecoverySummary(int ConfirmedCompletions,
    int RemainingCompletions, bool RequirementMet, bool WindowExpired);

internal static class RankedRecoveryProgress
{
    // Projects only the completion requirement for an existing, separately
    // authorized decision. It does not impose, remove or extend a restriction,
    // modify admission, or resolve an appeal. A complete consistent snapshot is
    // required; unknown history is different from zero qualifying games.
    internal static RankedRecoverySummary? FromAuthorizedSnapshot(Guid authorizedAccountId,
        RankedRecoveryWindow window, DateTimeOffset asOf,
        IReadOnlyCollection<RankedRecoveryCompletion>? committedCompletions)
    {
        if (authorizedAccountId == Guid.Empty || window.AccountId != authorizedAccountId ||
            window.DecisionId == Guid.Empty || string.IsNullOrWhiteSpace(window.PolicyVersion) ||
            window.RequiredCompletions <= 0 || window.BeginsAt == default ||
            window.EndsBefore <= window.BeginsAt || asOf < window.BeginsAt ||
            committedCompletions is null)
            return null;

        var matches = new HashSet<Guid>();
        foreach (var completion in committedCompletions)
        {
            if (completion.AccountId != authorizedAccountId || completion.DecisionId != window.DecisionId ||
                !string.Equals(completion.PolicyVersion, window.PolicyVersion, StringComparison.Ordinal) ||
                completion.MatchId == Guid.Empty || completion.ConfirmedCompletedAt <= window.BeginsAt ||
                completion.ConfirmedCompletedAt >= window.EndsBefore || completion.ConfirmedCompletedAt > asOf ||
                !matches.Add(completion.MatchId))
                return null;
        }

        int remaining = Math.Max(0, window.RequiredCompletions - matches.Count);
        return new(matches.Count, remaining, remaining == 0, asOf >= window.EndsBefore);
    }
}
