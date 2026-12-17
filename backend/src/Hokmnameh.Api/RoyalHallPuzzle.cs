namespace Hokmnameh.Api;

internal enum RoyalHallSymbol { Root, Wave, Wind }
internal enum RoyalHallRequirementRole { Crown, SeaPortrait, DesertPortrait, ForestPortrait }
internal enum RoyalHallPuzzleStatus { Conflict, NotApproved, Locked, Incorrect, Proposed, Replay }

// The policy is a versioned, owner-approved record provided by a trusted server
// adapter, not a client-supplied unlock. The provisional design does not approve
// collection sizes, character names, puzzle content or cosmetic asset choices.
internal sealed record RoyalHallRequirement(RoyalHallRequirementRole Role, RoyalContentRevision Collection);
internal sealed record RoyalHallCompletion(Guid AccountId, RoyalContentRevision Collection,
    DateTimeOffset CompletedAt);
internal sealed record RoyalHallClue(Guid AccountId, RoyalContentRevision Puzzle, RoyalHallSymbol Symbol,
    DateTimeOffset DiscoveredAt);

internal sealed class RoyalHallPuzzlePolicy
{
    private readonly RoyalHallRequirement[] _requirements;
    private readonly RoyalHallSymbol[] _approvedAnswer;
    internal RoyalContentRevision Revision { get; }
    internal bool Approved { get; }
    internal RoyalContentRevision Cosmetic { get; }
    internal RoyalContentRevision MemoryGate { get; }
    internal IReadOnlyList<RoyalHallRequirement> Requirements => Array.AsReadOnly(_requirements);
    internal IReadOnlyList<RoyalHallSymbol> ApprovedAnswer => Array.AsReadOnly(_approvedAnswer);
    internal bool Matches(IReadOnlyList<RoyalHallSymbol>? attempt) =>
        attempt is not null && attempt.Count == 3 && _approvedAnswer.SequenceEqual(attempt);

    internal RoyalHallPuzzlePolicy(RoyalContentRevision revision, bool approved,
        IEnumerable<RoyalHallRequirement> requirements, RoyalContentRevision cosmetic,
        RoyalContentRevision memoryGate, IEnumerable<RoyalHallSymbol> approvedAnswer)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        ArgumentNullException.ThrowIfNull(approvedAnswer);
        _requirements = requirements.ToArray();
        _approvedAnswer = approvedAnswer.ToArray();
        if (!RoyalStoryRegistry.ValidReference(revision) ||
            !RoyalStoryRegistry.ValidReference(cosmetic) || !RoyalStoryRegistry.ValidReference(memoryGate) ||
            revision == cosmetic || revision == memoryGate || cosmetic == memoryGate ||
            _approvedAnswer.Length != 3 || _approvedAnswer.Any(s => !Enum.IsDefined(s)) ||
            _approvedAnswer.Distinct().Count() != 3 || _requirements.Length != 4 || _requirements.Any(r => r is null ||
                !Enum.IsDefined(r.Role) || !RoyalStoryRegistry.ValidReference(r.Collection)) ||
            _requirements.Select(r => r.Role).Distinct().Count() != 4 ||
            _requirements.Select(r => r.Collection.Id).Distinct(StringComparer.Ordinal).Count() != 4 ||
            _requirements.Single(r => r.Role == RoyalHallRequirementRole.Crown).Collection.Id != "CROWN_GOLD_01")
            throw new ArgumentException("Four distinct Crown/Hall requirements and versioned content are required.");
        Revision = revision;
        Approved = approved;
        Cosmetic = cosmetic;
        MemoryGate = memoryGate;
    }
}

// Only the internal completion adapter can commit one achievement per account,
// together with the gate entitlement and a durable cosmetic-only outbox row.
// There is no money, item transfer, currency cost or public grant operation here.
internal sealed record RoyalHallUnlock(Guid AccountId, string AchievementId, RoyalContentRevision Puzzle,
    RoyalContentRevision Cosmetic, RoyalContentRevision MemoryGate, DateTimeOffset UnlockedAt)
{
    internal string GrantKey => $"royal-hall:{AccountId:N}:{AchievementId}";
}
internal readonly record struct RoyalHallPuzzlePlan(RoyalHallPuzzleStatus Status, RoyalHallUnlock? Unlock = null);

internal static class RoyalHallPuzzle
{
    // Deliberately stable across content revisions: replay of the Hall secret
    // must not grant another cosmetic just because the puzzle was republished.
    internal const string Achievement = "hall-secret-keeper";

    internal static RoyalHallPuzzlePlan Plan(Guid authorizedAccount, RoyalHallPuzzlePolicy policy,
        DateTimeOffset now, IReadOnlyCollection<RoyalHallCompletion>? committedCompletions,
        IReadOnlyCollection<RoyalHallClue>? committedClues, IReadOnlyList<RoyalHallSymbol>? answer,
        IReadOnlyCollection<RoyalHallUnlock>? committedUnlocks)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (authorizedAccount == Guid.Empty || now == default || now.Offset != TimeSpan.Zero ||
            committedUnlocks is null || committedUnlocks.Count > 1)
            return new(RoyalHallPuzzleStatus.Conflict);

        // A committed result is historical and must stay readable even after a
        // puzzle is paused or republished. Never rewrite content references or
        // update its original timestamp; replay is not a new grant authorization.
        if (committedUnlocks.Count == 1)
        {
            var prior = committedUnlocks.Single();
            if (prior is null || prior.AccountId != authorizedAccount || prior.AchievementId != Achievement ||
                prior.UnlockedAt == default || prior.UnlockedAt.Offset != TimeSpan.Zero || prior.UnlockedAt > now ||
                !RoyalStoryRegistry.ValidReference(prior.Puzzle) || !RoyalStoryRegistry.ValidReference(prior.Cosmetic) ||
                !RoyalStoryRegistry.ValidReference(prior.MemoryGate) || prior.Puzzle.Id != policy.Revision.Id ||
                (prior.Puzzle == policy.Revision &&
                    (prior.Cosmetic != policy.Cosmetic || prior.MemoryGate != policy.MemoryGate)))
                return new(RoyalHallPuzzleStatus.Conflict);
            return new(RoyalHallPuzzleStatus.Replay, prior);
        }

        if (!policy.Approved) return new(RoyalHallPuzzleStatus.NotApproved);
        if (committedCompletions is null || committedClues is null)
            return new(RoyalHallPuzzleStatus.Conflict);
        var required = policy.Requirements.Select(r => r.Collection).ToHashSet();
        var completed = new HashSet<RoyalContentRevision>();
        foreach (var completion in committedCompletions)
        {
            // Caller passes the complete snapshot scoped to exact required
            // revisions. A missing read is not the same as zero completions.
            if (completion is null || completion.AccountId != authorizedAccount ||
                !required.Contains(completion.Collection) ||
                !ValidTime(completion.CompletedAt, now) || !completed.Add(completion.Collection))
                return new(RoyalHallPuzzleStatus.Conflict);
        }
        var clues = new HashSet<RoyalHallSymbol>();
        foreach (var clue in committedClues)
        {
            if (clue is null || clue.AccountId != authorizedAccount || clue.Puzzle != policy.Revision ||
                !Enum.IsDefined(clue.Symbol) || !ValidTime(clue.DiscoveredAt, now) || !clues.Add(clue.Symbol))
                return new(RoyalHallPuzzleStatus.Conflict);
        }
        if (completed.Count != required.Count || clues.Count != 3)
            return new(RoyalHallPuzzleStatus.Locked);
        if (!policy.Matches(answer))
            return new(RoyalHallPuzzleStatus.Incorrect);

        return new(RoyalHallPuzzleStatus.Proposed,
            new RoyalHallUnlock(authorizedAccount, Achievement, policy.Revision, policy.Cosmetic, policy.MemoryGate, now));
    }

    private static bool ValidTime(DateTimeOffset value, DateTimeOffset now) => value != default &&
        value.Offset == TimeSpan.Zero && value <= now;
}
