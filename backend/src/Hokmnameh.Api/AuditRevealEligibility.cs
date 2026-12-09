using Hokmnameh.Core;

namespace Hokmnameh.Api;

internal enum AuditRevealReplayStatusV1 { Unknown, Invalid, VerifiedClosedRound }
internal enum AuditRevealResumeStatusV1 { Unknown, Resumable, Ended }
internal enum AuditRevealCaseStatusV1 { Unknown, Open, NoOpenCase }

internal sealed record AuditRevealScopeV1(Guid MatchId, long RoundId, Guid AuditorId);

// These are authority-side attestations, never client claims or a substitute for
// ACL resolution. The future caller must obtain the latest, independently trusted
// checkpoint and the current review/authorization/resume facts in one protected
// evidence revision and hold that boundary through any subsequent secret read.
internal sealed record AuditRevealEvidenceV1(Guid MatchId, long RoundId,
    long EvidenceRevision, long ClosureSequence, Guid ClosureActionId,
    RoundEventHashCheckpointV1 TrustedCheckpoint, AuditRevealReplayStatusV1 ReplayStatus,
    AuditRevealResumeStatusV1 ResumeStatus, AuditRevealCaseStatusV1 CaseStatus);

internal sealed record AuditRevealGrantV1(AuditRevealScopeV1 Scope, long EvidenceRevision,
    RoundEventHashCheckpointV1 TrustedCheckpoint, bool Granted);

internal static class AuditRevealEligibility
{
    // A metadata-only preliminary gate. Unknown/missing/stale/mismatched input
    // returns the same false result, with no secret, proof bundle or reason
    // returned to a caller. This does not implement auditor authentication,
    // independent anchor custody, authoritative evidence capture or secret release.
    internal static bool CanReveal(AuditRevealScopeV1? scope, AuditRevealGrantV1? grant,
        AuditRevealEvidenceV1? evidence, IReadOnlyList<RoundEventChainItemV1>? ordered,
        IReadOnlyList<RoundEventHashLinkV1>? links)
    {
        if (scope == null || scope.MatchId == Guid.Empty || scope.RoundId is < 1 or > int.MaxValue ||
            scope.AuditorId == Guid.Empty || grant == null || !grant.Granted || grant.Scope != scope ||
            evidence == null || evidence.MatchId != scope.MatchId || evidence.RoundId != scope.RoundId ||
            evidence.EvidenceRevision <= 0 || grant.EvidenceRevision != evidence.EvidenceRevision ||
            evidence.TrustedCheckpoint == null || grant.TrustedCheckpoint != evidence.TrustedCheckpoint ||
            evidence.TrustedCheckpoint.MatchId != scope.MatchId || evidence.ClosureSequence <= 0 ||
            evidence.ClosureSequence > evidence.TrustedCheckpoint.StateVersion ||
            evidence.ClosureActionId == Guid.Empty ||
            evidence.ReplayStatus != AuditRevealReplayStatusV1.VerifiedClosedRound ||
            evidence.ResumeStatus != AuditRevealResumeStatusV1.Ended ||
            evidence.CaseStatus != AuditRevealCaseStatusV1.NoOpenCase ||
            ordered == null || links == null)
            return false;

        if (!RoundEventHashChain.VerifyAgainstCheckpoint(scope.MatchId, ordered, links,
            evidence.TrustedCheckpoint))
            return false;

        // Reconcile the attested closure with the complete anchored event prefix.
        // The chain authenticates canonical metadata against the trusted anchor;
        // it is not itself a legal replay, hence the separate replay attestation.
        bool started = false, closed = false;
        var played = new HashSet<int>();
        foreach (var item in ordered)
        {
            if (item.RoundId != scope.RoundId) continue;
            var e = item.Event;
            switch (e.Kind)
            {
                case "round-started":
                    if (started || closed || e.PublicValue != scope.RoundId) return false;
                    started = true;
                    break;
                case "round-closed":
                    if (!started || closed || e.PublicValue != scope.RoundId ||
                        e.Sequence != evidence.ClosureSequence ||
                        e.ActionId != evidence.ClosureActionId ||
                        played.Count < ClassicRules.TricksToWinRound * 4 ||
                        played.Count > ClassicRules.CardsPerSeat * 4 || played.Count % 4 != 0)
                        return false;
                    closed = true;
                    break;
                case "card-played":
                case "card-auto-played":
                    if (!started || closed || e.PublicValue is not int card || !played.Add(card))
                        return false;
                    break;
                case "seat-abandoned":
                case "seat-reclaimed":
                    // Seat-control events can occur between rounds; no card play
                    // is resumed and the explicit resume attestation stays required.
                    break;
                default:
                    // No new cut, deal or trump transition in an already closed round.
                    if (closed) return false;
                    break;
            }
        }
        return closed;
    }
}
