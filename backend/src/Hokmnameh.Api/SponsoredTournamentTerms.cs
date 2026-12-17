using Microsoft.Extensions.Configuration;

namespace Hokmnameh.Api;

internal readonly record struct SponsorRevision(Guid Id, int Revision)
{
    internal bool Valid => Id != Guid.Empty && Revision > 0;
}

internal sealed record SponsorCampaignDraft(SponsorRevision Key, string Name, DateTimeOffset StartsAt,
    DateTimeOffset EndsAt, long BudgetMinor, string Currency)
{
    internal bool Valid => Key.Valid && SponsorTerms.NameValid(Name) && SponsorTerms.Utc(StartsAt) &&
        SponsorTerms.Utc(EndsAt) && EndsAt > StartsAt && SponsorTerms.BudgetValid(BudgetMinor) &&
        SponsorTerms.CodeValid(Currency, 3);
}

internal sealed record SponsoredTournamentDraft(SponsorRevision Key, SponsorRevision Campaign, string Name,
    string Jurisdiction, DateTimeOffset OpensAt, DateTimeOffset ClosesAt, DateTimeOffset StartsAt,
    DateTimeOffset EndsAt, int Capacity, int MinimumLevel, int MinimumFairPlayCredit, long AllocatedBudgetMinor,
    string? ProposedPrizePlanSha256)
{
    internal bool Valid => Key.Valid && Campaign.Valid && SponsorTerms.NameValid(Name) &&
        SponsorTerms.CodeValid(Jurisdiction, 2) && SponsorTerms.Utc(OpensAt) && SponsorTerms.Utc(ClosesAt) &&
        SponsorTerms.Utc(StartsAt) && SponsorTerms.Utc(EndsAt) && OpensAt < ClosesAt && ClosesAt <= StartsAt &&
        StartsAt < EndsAt && Capacity is >= 4 and <= 10000 && MinimumLevel >= 1 && MinimumFairPlayCredit >= 0 &&
        SponsorTerms.BudgetValid(AllocatedBudgetMinor) &&
        (ProposedPrizePlanSha256 is null || SponsorTerms.DigestValid(ProposedPrizePlanSha256));
}

internal sealed record TournamentJurisdictionReview(string Jurisdiction, string EvidenceSha256, bool Approved,
    DateTimeOffset ValidUntil)
{
    internal bool Valid => SponsorTerms.CodeValid(Jurisdiction, 2) &&
        SponsorTerms.DigestValid(EvidenceSha256) && SponsorTerms.Utc(ValidUntil);
}

internal sealed record TournamentEligibilityReceipt(Guid EvidenceId, Guid AccountId, string Jurisdiction,
    DateTimeOffset ExpiresAt, bool AgeEligible, bool RegionEligible)
{
    internal bool Valid => EvidenceId != Guid.Empty && AccountId != Guid.Empty &&
        SponsorTerms.CodeValid(Jurisdiction, 2) && SponsorTerms.Utc(ExpiresAt);
}

internal static class SponsorTerms
{
    internal static bool Utc(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero &&
        value.Ticks % 10 == 0; // PostgreSQL round-trip precision
    internal static bool NameValid(string? value) => value is { Length: > 0 and <= 100 } &&
        value.Trim() == value && value.All(c => !char.IsControl(c));
    internal static bool CodeValid(string? value, int width) => value is not null && value.Length == width &&
        value.All(char.IsAsciiLetterUpper);
    internal static bool DigestValid(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= 'a' and <= 'f' or >= '0' and <= '9');
    internal static bool BudgetValid(long value) => value is >= 0 and <= 1_000_000_000_000;
}

internal enum SponsorStaffRole { Operator, Reviewer, Attestor }

internal sealed class SponsorTournamentAccess
{
    private readonly Dictionary<Guid, SponsorStaffRole> roles;

    private SponsorTournamentAccess(Dictionary<Guid, SponsorStaffRole> roles) => this.roles = roles;
    internal SponsorStaffRole? Role(Guid account) => roles.TryGetValue(account, out var role) ? role : null;
    internal bool Allows(Guid account, SponsorStaffRole role) => roles.TryGetValue(account, out var actual) && actual == role;

    internal static SponsorTournamentAccess? Read(IConfiguration section)
    {
        var roles = new Dictionary<Guid, SponsorStaffRole>();
        foreach (var role in Enum.GetValues<SponsorStaffRole>())
        {
            foreach (var entry in section.GetSection(role + "Accounts").GetChildren())
                if (!Guid.TryParseExact(entry.Value, "D", out var account) || account == Guid.Empty ||
                    !roles.TryAdd(account, role))
                    return null;
        }
        // Per-account roles are disjoint. Require a separate operator and reviewer
        // before any route can publish, even if the feature flag is set.
        return roles.Values.Contains(SponsorStaffRole.Operator) &&
            roles.Values.Contains(SponsorStaffRole.Reviewer) &&
            roles.Values.Contains(SponsorStaffRole.Attestor) ? new(roles) : null;
    }
}

internal enum SponsorTournamentChange
{
    Unauthorized, Invalid, Missing, Conflict, ReviewRequired, CampaignUnavailable,
    OutsideCampaign, BudgetExceeded, PrizePlanReviewOnly, Applied, Replay
}

internal sealed record SponsorCampaignView(SponsorCampaignDraft Terms, bool Approved,
    long AllocatedBudgetMinor, long PublishedEvents, long RegisteredPlayers);
internal sealed record SponsoredTournamentView(Guid Id, int Revision, string Name, string SponsorName,
    DateTimeOffset OpensAt, DateTimeOffset ClosesAt, DateTimeOffset StartsAt, DateTimeOffset EndsAt,
    int Capacity, int RegisteredPlayers, int MinimumLevel, int MinimumFairPlayCredit, string Jurisdiction);
internal sealed record SponsorTournamentAdminView(SponsoredTournamentDraft Terms, bool? ReviewApproved,
    bool Published, bool Withdrawn, int RegisteredPlayers, string Currency);
internal sealed record SponsoredEntryView(string Status, Guid? RegistrationId = null, int? Revision = null);

// Evidence for a future, independently reviewed release. It can only describe a
// single exact adjudicated result and its proposed plan; it cannot move value.
internal sealed record TournamentPrizeReleaseReview(SponsorRevision Tournament, string Jurisdiction,
    string PlanSha256, string LegalEvidenceSha256, string FinalResultSha256, Guid ReviewedBy,
    DateTimeOffset ApprovedAt, DateTimeOffset ExpiresAt);
internal sealed record TournamentAdjudicatedOutcome(SponsorRevision Tournament, string ResultSha256,
    DateTimeOffset EndedAt, bool FinalAndDisputesClosed);

internal static class TournamentPrizeReleaseGate
{
    internal static bool ReviewMatches(SponsoredTournamentDraft terms, TournamentJurisdictionReview legal,
        TournamentAdjudicatedOutcome outcome, TournamentPrizeReleaseReview release, Guid organizer,
        Guid legalReviewer, DateTimeOffset now)
    {
        return terms.Valid && legal.Valid && legal.Approved && organizer != Guid.Empty &&
            legalReviewer != Guid.Empty && legalReviewer != organizer && release.ReviewedBy != Guid.Empty &&
            release.ReviewedBy != organizer && release.ReviewedBy != legalReviewer &&
            terms.ProposedPrizePlanSha256 is { } plan && plan == release.PlanSha256 &&
            release.Jurisdiction == terms.Jurisdiction && release.Jurisdiction == legal.Jurisdiction &&
            release.LegalEvidenceSha256 == legal.EvidenceSha256 && outcome.FinalAndDisputesClosed &&
            terms.Key == outcome.Tournament && terms.Key == release.Tournament &&
            SponsorTerms.DigestValid(outcome.ResultSha256) && release.FinalResultSha256 == outcome.ResultSha256 &&
            SponsorTerms.Utc(outcome.EndedAt) && SponsorTerms.Utc(release.ApprovedAt) &&
            SponsorTerms.Utc(release.ExpiresAt) && outcome.EndedAt >= terms.StartsAt &&
            outcome.EndedAt <= release.ApprovedAt && release.ApprovedAt <= now &&
            now < release.ExpiresAt && release.ExpiresAt <= legal.ValidUntil;
    }
}
