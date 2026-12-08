namespace Hokmnameh.Api;

// Internal read model shaped by the durable queue adapter. Neither the
// region nor skill bucket is accepted from a player or inferred from coins.
internal sealed record RankedBucketTicket(RankedQueueTicket Ticket, string Region, int SkillBucket);

internal readonly record struct RankedBucketWindow(string Region, int MinSkillBucket, int MaxSkillBucket)
{
    internal bool Contains(RankedBucketTicket entry) =>
        string.Equals(entry.Region, Region, StringComparison.Ordinal) &&
        entry.SkillBucket >= MinSkillBucket && entry.SkillBucket <= MaxSkillBucket;
}

internal static class RankedCandidateBucket
{
    // One bounded, oldest-first storage page for an explicitly selected
    // policy window. Do not silently drop bad rows or widen to another region.
    // The full quality and network evaluator must still accept each lineup.
    internal static RankedCandidateProposal? ProposeForWindow(RankedBucketWindow window,
        IReadOnlyList<RankedBucketTicket> page, DateTimeOffset utcNow,
        TimeSpan? minimumMixedWait, Func<RankedLineup, decimal?> evaluate)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(evaluate);
        if (!ValidRegion(window.Region) || window.MinSkillBucket > window.MaxSkillBucket)
            throw new ArgumentException("Invalid ranked search window.", nameof(window));
        if (page.Count > RankedCandidateSelection.BatchLimit)
            throw new ArgumentOutOfRangeException(nameof(page), "Candidate page exceeds its bound.");

        var tickets = new List<RankedQueueTicket>(page.Count);
        foreach (var entry in page)
        {
            if (tickets.Count >= RankedCandidateSelection.BatchLimit)
                throw new ArgumentOutOfRangeException(nameof(page), "Candidate page exceeds its bound.");
            if (entry is null || entry.Ticket is not { } ticket || !window.Contains(entry))
                throw new ArgumentException("Candidate page does not match the ranked search window.", nameof(page));
            tickets.Add(ticket);
        }

        return RankedCandidateSelection.Propose(tickets, utcNow, minimumMixedWait, evaluate);
    }

    private static bool ValidRegion(string region) =>
        !string.IsNullOrEmpty(region) && region.Length <= 32 &&
        region.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
}
