using System.Security.Cryptography;
using Hokmnameh.Core;

namespace Hokmnameh.Api;

// Internal authority-only format. Never serialize this bundle or expose it through HTTP/WS.
internal sealed class ReplayRoundSecretV1 : IDisposable
{
    internal readonly long Round;
    internal readonly byte[] Seed;
    internal readonly byte[] Nonce;
    internal readonly string Commitment;
    internal readonly int Cut;
    internal readonly string Algorithm;

    internal ReplayRoundSecretV1(long round, byte[] seed, byte[] nonce, string commitment, int cut, string algorithm)
    { Round = round; Seed = seed; Nonce = nonce; Commitment = commitment; Cut = cut; Algorithm = algorithm; }

    public void Dispose()
    { CryptographicOperations.ZeroMemory(Seed); CryptographicOperations.ZeroMemory(Nonce); }
}

internal sealed class ReplayBundleV1 : IDisposable
{
    internal const string Format = "hokmnameh-match-replay-v1";
    internal readonly string FormatId;
    internal readonly Guid MatchId;
    internal readonly string Ruleset;
    internal readonly long AuditSequence;
    internal readonly IReadOnlyList<MatchEventV1> Events;
    internal readonly IReadOnlyList<ReplayRoundSecretV1> Rounds;

    internal ReplayBundleV1(Guid matchId, string ruleset, long sequence,
        IReadOnlyList<MatchEventV1> events, IReadOnlyList<ReplayRoundSecretV1> rounds,
        string formatId = Format)
    { MatchId = matchId; Ruleset = ruleset; AuditSequence = sequence; Events = events; Rounds = rounds; FormatId = formatId; }

    public void Dispose()
    { foreach (var round in Rounds) round.Dispose(); }
}

internal sealed record ReplayResultV1(HokmGame Game, long StateVersion, int ClosedRounds);

// A redacted authority/operator report. None of its fields carry cards, seed,
// nonce, deck order, commitment bytes, account identifiers or exception text.
internal enum AuditReplayFailureV1
{
    None, InvalidFormat, EventEnvelope, MissingProof, InvalidProof, CommitmentMismatch,
    RecordedCutMismatch, FallbackCutMismatch, UnboundLegacyCut, ShuffleMismatch,
    DealMismatch, EventMismatch, IncompleteReplay, ProofUnavailableOrUnreadable,
    FallbackTrumpMismatch
}
internal sealed record AuditReplayVerificationV1(bool Verified, AuditReplayFailureV1 Failure,
    long Sequence, int Round, int ClosedRounds, bool AllRoundsClosed);

internal static class MatchReplay
{
    // Dispatch is intentionally closed: old V1 records keep V1 semantics when newer rulesets exist.
    internal static ReplayResultV1 Rebuild(ReplayBundleV1 bundle) => Rebuild(bundle, null);

    // Seat selection is for an internal, trusted caller. No user-facing report
    // may use this until account-to-seat binding and report ACL are implemented.
    internal static IReadOnlyList<ReviewedDecisionV2> ObserveFinishedMatch(ReplayBundleV1 bundle, int seat)
    {
        if (seat is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(seat));
        var collector = new FinishedDecisionCollectorV2(seat);
        var replay = Rebuild(bundle, collector);
        if (replay.Game.Phase != GamePhase.Finished)
            throw new GameRuleException("Decision review requires a finished match");
        return collector.Finish();
    }

    // Internal proof-only verification: reuse the exact recovery replay and
    // rules engine with stricter cut provenance and deal verification enabled.
    // Verification alone never authorizes disclosure (S02-W08-T03).
    internal static AuditReplayVerificationV1 VerifyAudit(ReplayBundleV1 bundle)
    {
        using var verification = new AuditVerificationCursor();
        try
        {
            var result = Rebuild(bundle, null, verification);
            if (result.Game.Round == 0)
                return new(false, AuditReplayFailureV1.MissingProof, 0, 0, 0, false);
            return new(true, AuditReplayFailureV1.None, result.StateVersion, result.Game.Round,
                result.ClosedRounds, result.Game.Round > 0 && result.ClosedRounds == result.Game.Round);
        }
        catch (Exception e) when (e is GameRuleException or ArgumentException or
            CryptographicException or InvalidOperationException or OverflowException)
        {
            // Never forward exception messages or exception objects from secret
            // processing. Sequence is the expected event position, not user input.
            return new(false, verification.Failure, verification.Sequence,
                verification.Round, verification.ClosedRounds, false);
        }
    }

    private static ReplayResultV1 Rebuild(ReplayBundleV1 bundle, FinishedDecisionCollectorV2? collector,
        AuditVerificationCursor? verification = null)
    {
        verification?.At(AuditReplayFailureV1.InvalidFormat, 0, 0, 0);
        if (bundle == null || bundle.FormatId != ReplayBundleV1.Format || bundle.MatchId == Guid.Empty ||
            bundle.Ruleset != ClassicRules.ImmutableId || bundle.Events == null || bundle.Rounds == null ||
            bundle.AuditSequence != bundle.Events.Count)
            throw new GameRuleException("Unsupported or incomplete replay format");
        var game = new HokmGame(bundle.MatchId);
        var roundIndex = 0;
        var closed = 0;
        int? pendingCut = null;
        bool pendingCutFallback = false;
        int stagedProgress = 0; // 1 initial, 2 trump, 3 second, 4 final, 5 playing
        var abandoned = new bool[4];
        var controlEpoch = new int[4];
        var actions = new HashSet<Guid>();
        for (var i = 0; i < bundle.Events.Count; i++)
        {
            verification?.At(AuditReplayFailureV1.EventEnvelope, i + 1L, game.Round, closed);
            var e = bundle.Events[i];
            if (e == null || e.SchemaVersion != 1 || e.Sequence != i + 1 || e.StateVersion != e.Sequence ||
                e.ActionId == Guid.Empty || !actions.Add(e.ActionId) ||
                e.RulesetVersion != bundle.Ruleset || e.Timestamp == default ||
                e.Timestamp.Offset != TimeSpan.Zero || e.ActorSeat is < -1 or > 3)
                throw new GameRuleException("Invalid replay event envelope");
            verification?.At(AuditReplayFailureV1.EventMismatch, i + 1L, game.Round, closed);
            if ((stagedProgress == 1 && e.Kind != "deal-initial") ||
                (stagedProgress == 2 && e.Kind is not ("trump-staged" or "trump-staged-fallback" or "seat-abandoned" or "seat-reclaimed")) ||
                (stagedProgress == 3 && e.Kind != "deal-second") ||
                (stagedProgress == 4 && e.Kind != "deal-final") ||
                (stagedProgress == 5 && e.Kind is "trump-selected" or "trump-fallback"))
                throw new GameRuleException("Incomplete or out-of-order staged deal");
            switch (e.Kind)
            {
                case "seat-abandoned":
                case "seat-reclaimed":
                    if (game.Phase == GamePhase.Finished || e.ActorSeat is < 0 or > 3 ||
                        e.PublicValue != controlEpoch[e.ActorSeat] + 1 ||
                        abandoned[e.ActorSeat] == (e.Kind == "seat-abandoned"))
                        throw new GameRuleException("Invalid replay seat control");
                    controlEpoch[e.ActorSeat]++;
                    abandoned[e.ActorSeat] = e.Kind == "seat-abandoned";
                    break;
                case "cut-selected":
                case "cut-fallback":
                    if (game.Phase != GamePhase.Waiting || pendingCut.HasValue ||
                        e.PublicValue is < 1 or > 51 || e.PublicValue == null ||
                        (e.Kind == "cut-selected" && (e.ActorSeat != (game.Hakem + 3) % 4 || abandoned[e.ActorSeat])) ||
                        (e.Kind == "cut-fallback" && e.ActorSeat != -1))
                        throw new GameRuleException("Invalid replay cut");
                    pendingCut = e.PublicValue;
                    pendingCutFallback = e.Kind == "cut-fallback";
                    break;
                case "round-started":
                    if (e.ActorSeat != -1 || e.PublicValue != game.Round + 1 || closed != game.Round)
                        throw new GameRuleException("Invalid round start");
                    verification?.At(AuditReplayFailureV1.MissingProof, i + 1L, game.Round + 1, closed);
                    if (roundIndex >= bundle.Rounds.Count)
                        throw new GameRuleException("Missing replay round proof");
                    var proof = bundle.Rounds[roundIndex++];
                    stagedProgress = pendingCut.HasValue ? 1 : 0;
                    verification?.At(AuditReplayFailureV1.InvalidProof, i + 1L, game.Round + 1, closed);
                    if (proof == null || proof.Round != e.PublicValue || proof.Algorithm != E04Shuffle.AlgorithmId ||
                        proof.Seed is not { Length: 32 } || proof.Nonce is not { Length: 16 } ||
                        proof.Cut is < 1 or > 51 || !CanonicalCommitment(proof.Commitment))
                        throw new GameRuleException("Invalid replay proof");
                    if (pendingCut.HasValue && proof.Cut != pendingCut.Value)
                    {
                        verification?.SetFailure(AuditReplayFailureV1.RecordedCutMismatch);
                        throw new GameRuleException("Replay recorded cut mismatch");
                    }
                    // An explicit fallback event MUST reproduce the sealed HMAC
                    // fallback, not merely repeat the proof's recorded index.
                    // The operator audit also checks no-cut-event rounds against
                    // this derivation; legacy recovery can still replay an old
                    // explicit cut whose provenance was never recorded.
                    bool deriveCut = pendingCutFallback || (verification != null && !pendingCut.HasValue);
                    verification?.SetFailure(AuditReplayFailureV1.ShuffleMismatch);
                    using (var prepared = E04Shuffle.Create(bundle.MatchId, (ulong)proof.Round,
                        bundle.Ruleset, proof.Seed, proof.Nonce, deriveCut ? null : proof.Cut))
                    {
                        verification?.SetFailure(AuditReplayFailureV1.CommitmentMismatch);
                        if (!CryptographicOperations.FixedTimeEquals(
                            Convert.FromHexString(prepared.CommitmentHex), Convert.FromHexString(proof.Commitment)))
                            throw new GameRuleException("Replay commitment mismatch");
                        if (prepared.CutIndex != proof.Cut)
                        {
                            verification?.SetFailure(pendingCutFallback
                                ? AuditReplayFailureV1.FallbackCutMismatch : AuditReplayFailureV1.UnboundLegacyCut);
                            throw new GameRuleException("Replay deterministic cut mismatch");
                        }
                        verification?.SetFailure(AuditReplayFailureV1.ShuffleMismatch);
                        verification?.CaptureDeck(prepared);
                        verification?.SetFailure(AuditReplayFailureV1.DealMismatch);
                        game.StartRound(game.Round == 0 ? 0 : game.Hakem, prepared);
                        verification?.VerifyDeal(game, 0);
                    }
                    pendingCut = null;
                    pendingCutFallback = false;
                    collector?.BeginRound();
                    break;
                case "trump-selected":
                case "trump-fallback":
                    if (stagedProgress != 0) throw new GameRuleException("Legacy trump in staged round");
                    if (e.ActorSeat != game.Hakem || e.PublicValue is not (>= 0 and <= 3) ||
                        (e.Kind == "trump-selected" && abandoned[e.ActorSeat]))
                        throw new GameRuleException("Invalid replay trump");
                    if (e.Kind == "trump-selected")
                        collector?.BeforeChoice(game, e, DecisionKindV1.SelectTrump);
                    game.ChooseTrump(e.ActorSeat, e.PublicValue.Value);
                    verification?.SetFailure(AuditReplayFailureV1.DealMismatch);
                    verification?.VerifyDeal(game, 2);
                    break;
                case "deal-initial":
                    if (stagedProgress != 1 || e.ActorSeat != -1 || e.PublicValue != E04DealPlan.Cursor(0) ||
                        game.Phase != GamePhase.ChoosingTrump || game.DealCursors.Length != 1)
                        throw new GameRuleException("Invalid initial deal cursor");
                    verification?.SetFailure(AuditReplayFailureV1.DealMismatch);
                    verification?.VerifyDeal(game, 0);
                    stagedProgress = 2;
                    break;
                case "trump-staged":
                case "trump-staged-fallback":
                    if (stagedProgress != 2 || e.ActorSeat != game.Hakem || e.PublicValue is not (>= 0 and <= 3) ||
                        (e.Kind == "trump-staged" && abandoned[e.ActorSeat]))
                        throw new GameRuleException("Invalid staged trump");
                    if (e.Kind == "trump-staged")
                        collector?.BeforeChoice(game, e, DecisionKindV1.SelectTrump);
                    else
                        verification?.VerifyFallbackTrump(game, e.PublicValue.Value);
                    game.SelectTrump(e.ActorSeat, e.PublicValue.Value);
                    stagedProgress = 3;
                    break;
                case "deal-second":
                case "deal-final":
                    if (stagedProgress != (e.Kind == "deal-second" ? 3 : 4) ||
                        e.ActorSeat != -1 || e.PublicValue != E04DealPlan.Cursor(e.Kind == "deal-second" ? 1 : 2) ||
                        game.Phase != (e.Kind == "deal-second" ? GamePhase.DealingSecond : GamePhase.DealingFinal))
                        throw new GameRuleException("Invalid staged deal cursor");
                    verification?.SetFailure(AuditReplayFailureV1.DealMismatch);
                    game.AdvanceDeal();
                    verification?.VerifyDeal(game, e.Kind == "deal-second" ? 1 : 2);
                    stagedProgress = e.Kind == "deal-second" ? 4 : 5;
                    break;
                case "card-played":
                case "card-auto-played":
                    if (e.ActorSeat != game.Turn || e.PublicValue is not (>= 0 and < 52) ||
                        (e.Kind == "card-played" && abandoned[e.ActorSeat]))
                        throw new GameRuleException("Invalid replay move");
                    if (e.Kind == "card-played")
                        collector?.BeforeChoice(game, e, DecisionKindV1.PlayCard);
                    game.Play(e.ActorSeat, e.PublicValue.Value);
                    collector?.CardRevealed(e.ActorSeat, e.PublicValue.Value);
                    break;
                case "round-closed":
                    if (e.ActorSeat != -1 || e.PublicValue != game.Round || game.Round != closed + 1 ||
                        game.Phase is not (GamePhase.Waiting or GamePhase.Finished))
                        throw new GameRuleException("Invalid round closure");
                    closed++;
                    break;
                default:
                    throw new GameRuleException("Unsupported replay event kind");
            }
            // A scored round must be closed before the next start; a closure cannot be duplicated.
            verification?.At(AuditReplayFailureV1.EventMismatch, i + 1L, game.Round, closed);
            if (game.Round - closed > 1 || (game.Round == closed && game.Phase == GamePhase.Playing) ||
                (i + 1 < bundle.Events.Count && game.Phase is (GamePhase.Waiting or GamePhase.Finished) &&
                 bundle.Events[i + 1]?.Kind != "round-closed" && closed < game.Round))
                throw new GameRuleException("Replay round boundary mismatch");
        }
        verification?.At(AuditReplayFailureV1.IncompleteReplay, bundle.AuditSequence, game.Round, closed);
        if (pendingCut.HasValue || stagedProgress is 1 or 3 or 4 ||
            (stagedProgress == 2 && game.Phase != GamePhase.ChoosingTrump) ||
            game.Phase is GamePhase.DealingSecond or GamePhase.DealingFinal ||
            roundIndex != bundle.Rounds.Count || game.Round != roundIndex || closed > roundIndex ||
            (game.Phase is GamePhase.Waiting or GamePhase.Finished && closed != roundIndex))
            throw new GameRuleException("Replay proof or closing event missing");
        return new ReplayResultV1(game, bundle.AuditSequence, closed);
    }

    private static bool CanonicalCommitment(string commitment) =>
        commitment is { Length: 64 } &&
        commitment.All(value => value is >= '0' and <= '9' or >= 'a' and <= 'f');

    // Only used by the operator verifier. Keep the deterministic deck during
    // the deal; check actual authoritative seat packets against its positions.
    // This does not publish or attest historical wire delivery to clients.
    private sealed class AuditVerificationCursor : IDisposable
    {
        internal AuditReplayFailureV1 Failure { get; private set; } = AuditReplayFailureV1.InvalidFormat;
        internal long Sequence { get; private set; }
        internal int Round { get; private set; }
        internal int ClosedRounds { get; private set; }
        private int[]? _deck;

        internal void At(AuditReplayFailureV1 failure, long sequence, int round, int closed)
        { Failure = failure; Sequence = sequence; Round = round; ClosedRounds = closed; }

        internal void SetFailure(AuditReplayFailureV1 failure) => Failure = failure;

        internal void CaptureDeck(E04Round prepared)
        {
            Dispose();
            if (prepared.Deck.Length != 52 || prepared.Deck.Any(card => card is < 0 or >= 52) ||
                prepared.Deck.Distinct().Count() != 52)
                throw new GameRuleException("Replay shuffled deck invariant");
            _deck = (int[])prepared.Deck.Clone();
        }

        internal void VerifyDeal(HokmGame game, int stage)
        {
            if (_deck == null) throw new GameRuleException("Replay deal proof missing");
            var cursors = game.DealCursors;
            if (cursors.Length != stage + 1 ||
                !cursors.SequenceEqual(Enumerable.Range(0, stage + 1).Select(E04DealPlan.Cursor)))
                throw new GameRuleException("Replay deal cursor mismatch");
            for (int offset = 0; offset < 4; offset++)
            {
                var own = game.CardsInHandForAuthority(E04DealPlan.Seat(game.Hakem, offset));
                try
                {
                    if (own.Length != E04DealPlan.Cursor(stage) / 4)
                        throw new GameRuleException("Replay deal count mismatch");
                    int ownIndex = 0;
                    for (int packet = 0; packet <= stage; packet++)
                    {
                        int count = E04DealPlan.PacketSize(packet);
                        int packetStart = packet == 0 ? 0 : E04DealPlan.Cursor(packet - 1);
                        int start = packetStart + offset * count;
                        for (int i = 0; i < count; i++)
                            if (own[ownIndex++] != _deck[start + i])
                                throw new GameRuleException("Replay deal packet mismatch");
                    }
                }
                finally { Array.Clear(own, 0, own.Length); }
            }
            if (stage == 2) Dispose();
        }

        internal void VerifyFallbackTrump(HokmGame game, int recordedSuit)
        {
            var view = game.Snapshot(game.Hakem);
            try
            {
                if (HokmBot.PickTrump(view) == recordedSuit) return;
                SetFailure(AuditReplayFailureV1.FallbackTrumpMismatch);
                throw new GameRuleException("Replay deterministic trump mismatch");
            }
            finally { Array.Clear(view.hand, 0, view.hand.Length); }
        }

        public void Dispose()
        {
            if (_deck == null) return;
            Array.Clear(_deck, 0, _deck.Length);
            _deck = null;
        }
    }
}
