namespace Hokmnameh.Api;

internal enum RoyalCollectionPeriod { Permanent, Seasonal }
internal enum RoyalArchivePolicy { ContinueExisting, ReadOnly }
internal enum RoyalSeasonalAccess { Unavailable, ExistingProgressOnly, ExistingProgressMayContinue, Open }

// These facts must come from an already authorized publication decision.
// A season is the same UTC calendar quarter as Ranked, not 90 arbitrary days.
internal sealed record RoyalCollectionSchedule(RoyalContentRevision Collection, RoyalContentRevision Policy,
    RoyalCollectionPeriod Period, RankedSeasonWindow? Season, RoyalArchivePolicy? ArchivePolicy,
    bool Approved);

internal static class RoyalSeasonalCollections
{
    // Approval is explicit for the exact immutable version. In particular no
    // default decision about incomplete progress after a season is imposed.
    internal static bool CanPublish(RoyalCollectionSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (!RoyalStoryRegistry.ValidReference(schedule.Collection) ||
            !RoyalStoryRegistry.ValidReference(schedule.Policy) || !schedule.Approved)
            return false;
        if (schedule.Period == RoyalCollectionPeriod.Permanent)
            return schedule.Season is null && schedule.ArchivePolicy is null;
        if (schedule.Period != RoyalCollectionPeriod.Seasonal ||
            schedule.Season is not { } season || schedule.ArchivePolicy is not { } archive ||
            !Enum.IsDefined(archive) || season.StartsAt == default ||
            season.StartsAt.Offset != TimeSpan.Zero || season.EndsBefore.Offset != TimeSpan.Zero ||
            season.StartsAt >= season.EndsBefore)
            return false;
        try { return RankedSeasonPolicy.WindowContaining(season.StartsAt) == season; }
        catch (ArgumentOutOfRangeException) { return false; }
    }

    // Compare only the locked, exact collection revision. Changing the policy
    // for already-published content requires a new revision; never mutate old
    // progress to another season or replace the permanent collection.
    internal static RoyalPublicationDecision CompareCommitted(RoyalCollectionSchedule proposed,
        IReadOnlyCollection<RoyalCollectionSchedule>? committed)
    {
        if (!CanPublish(proposed) || committed is null || committed.Count > 1)
            return RoyalPublicationDecision.Conflict;
        if (committed.Count == 0) return RoyalPublicationDecision.InsertRevision;
        return committed.Single() == proposed ? RoyalPublicationDecision.ExactReplay : RoyalPublicationDecision.Conflict;
    }

    // `hasCommittedProgress` must be read for this account and exact revision
    // by the caller under its account lock. Pause affects future actions only;
    // historical ownership remains readable and no change is planned here.
    internal static RoyalSeasonalAccess AccessAt(RoyalCollectionSchedule schedule,
        DateTimeOffset now, bool paused, bool hasCommittedProgress)
    {
        var existingOnly = hasCommittedProgress ? RoyalSeasonalAccess.ExistingProgressOnly : RoyalSeasonalAccess.Unavailable;
        if (now == default || now.Offset != TimeSpan.Zero || !CanPublish(schedule) || paused)
            return existingOnly;
        if (schedule.Period == RoyalCollectionPeriod.Permanent) return RoyalSeasonalAccess.Open;
        var season = schedule.Season!.Value;
        if (now < season.StartsAt) return existingOnly;
        if (now < season.EndsBefore) return RoyalSeasonalAccess.Open;
        if (hasCommittedProgress && schedule.ArchivePolicy == RoyalArchivePolicy.ContinueExisting)
            return RoyalSeasonalAccess.ExistingProgressMayContinue;
        return existingOnly;
    }
}
