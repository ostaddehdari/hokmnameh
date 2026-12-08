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

internal static class MatchReplay
{
    // Dispatch is intentionally closed: old V1 records keep V1 semantics when newer rulesets exist.
    internal static ReplayResultV1 Rebuild(ReplayBundleV1 bundle) => Rebuild(bundle, null);

    // Seat selection is for an internal, trusted caller. No user-facing report
    // may use this until account-to-seat binding and report ACL are implemented.
    internal static IReadOnlyList<ReviewedDecisionV1> ObserveFinishedMatch(ReplayBundleV1 bundle, int seat)
    {
        if (seat is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(seat));
        var collector = new FinishedDecisionCollectorV1(seat);
        var replay = Rebuild(bundle, collector);
        if (replay.Game.Phase != GamePhase.Finished)
            throw new GameRuleException("Decision review requires a finished match");
        return collector.Finish();
    }

    private static ReplayResultV1 Rebuild(ReplayBundleV1 bundle, FinishedDecisionCollectorV1? collector)
    {
        if (bundle.FormatId != ReplayBundleV1.Format || bundle.MatchId == Guid.Empty ||
            bundle.Ruleset != ClassicRules.ImmutableId || bundle.AuditSequence != bundle.Events.Count)
            throw new GameRuleException("Unsupported or incomplete replay format");
        var game = new HokmGame(bundle.MatchId);
        var roundIndex = 0;
        var closed = 0;
        int? pendingCut = null;
        int stagedProgress = 0; // 1 initial, 2 trump, 3 second, 4 final, 5 playing
        var abandoned = new bool[4];
        var controlEpoch = new int[4];
        var actions = new HashSet<Guid>();
        for (var i = 0; i < bundle.Events.Count; i++)
        {
            var e = bundle.Events[i];
            if (e.SchemaVersion != 1 || e.Sequence != i + 1 || e.StateVersion != e.Sequence ||
                e.ActionId == Guid.Empty || !actions.Add(e.ActionId) ||
                e.RulesetVersion != bundle.Ruleset || e.Timestamp == default ||
                e.Timestamp.Offset != TimeSpan.Zero || e.ActorSeat is < -1 or > 3)
                throw new GameRuleException("Invalid replay event envelope");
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
                    break;
                case "round-started":
                    if (e.ActorSeat != -1 || e.PublicValue != game.Round + 1 || roundIndex >= bundle.Rounds.Count)
                        throw new GameRuleException("Invalid round start");
                    var proof = bundle.Rounds[roundIndex++];
                    stagedProgress = pendingCut.HasValue ? 1 : 0;
                    if (proof.Round != e.PublicValue || proof.Algorithm != E04Shuffle.AlgorithmId ||
                        proof.Seed.Length != 32 || proof.Nonce.Length != 16 || proof.Cut is < 1 or > 51 ||
                        (pendingCut.HasValue && proof.Cut != pendingCut.Value))
                        throw new GameRuleException("Invalid replay proof");
                    using (var prepared = E04Shuffle.Create(bundle.MatchId, (ulong)proof.Round,
                        bundle.Ruleset, proof.Seed, proof.Nonce, proof.Cut))
                    {
                        if (prepared.CommitmentHex != proof.Commitment)
                            throw new GameRuleException("Replay commitment mismatch");
                        game.StartRound(game.Round == 0 ? 0 : game.Hakem, prepared);
                    }
                    pendingCut = null;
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
                    break;
                case "deal-initial":
                    if (stagedProgress != 1 || e.ActorSeat != -1 || e.PublicValue != E04DealPlan.Cursor(0) ||
                        game.Phase != GamePhase.ChoosingTrump || game.DealCursors.Length != 1)
                        throw new GameRuleException("Invalid initial deal cursor");
                    stagedProgress = 2;
                    break;
                case "trump-staged":
                case "trump-staged-fallback":
                    if (stagedProgress != 2 || e.ActorSeat != game.Hakem || e.PublicValue is not (>= 0 and <= 3) ||
                        (e.Kind == "trump-staged" && abandoned[e.ActorSeat]))
                        throw new GameRuleException("Invalid staged trump");
                    if (e.Kind == "trump-staged")
                        collector?.BeforeChoice(game, e, DecisionKindV1.SelectTrump);
                    game.SelectTrump(e.ActorSeat, e.PublicValue.Value);
                    stagedProgress = 3;
                    break;
                case "deal-second":
                case "deal-final":
                    if (stagedProgress != (e.Kind == "deal-second" ? 3 : 4) ||
                        e.ActorSeat != -1 || e.PublicValue != E04DealPlan.Cursor(e.Kind == "deal-second" ? 1 : 2) ||
                        game.Phase != (e.Kind == "deal-second" ? GamePhase.DealingSecond : GamePhase.DealingFinal))
                        throw new GameRuleException("Invalid staged deal cursor");
                    game.AdvanceDeal();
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
                    if (e.ActorSeat != -1 || e.PublicValue != game.Round ||
                        game.Phase is not (GamePhase.Waiting or GamePhase.Finished))
                        throw new GameRuleException("Invalid round closure");
                    closed++;
                    break;
                default:
                    throw new GameRuleException("Unsupported replay event kind");
            }
            // A scored round must be closed before the next start; a closure cannot be duplicated.
            if (game.Round - closed > 1 || (game.Round == closed && game.Phase == GamePhase.Playing) ||
                (i + 1 < bundle.Events.Count && game.Phase is (GamePhase.Waiting or GamePhase.Finished) &&
                 bundle.Events[i + 1].Kind != "round-closed" && closed < game.Round))
                throw new GameRuleException("Replay round boundary mismatch");
        }
        if (pendingCut.HasValue || stagedProgress is 1 or 3 or 4 ||
            (stagedProgress == 2 && game.Phase != GamePhase.ChoosingTrump) ||
            game.Phase is GamePhase.DealingSecond or GamePhase.DealingFinal ||
            roundIndex != bundle.Rounds.Count || game.Round != roundIndex || closed > roundIndex ||
            (game.Phase is GamePhase.Waiting or GamePhase.Finished && closed != roundIndex))
            throw new GameRuleException("Replay proof or closing event missing");
        return new ReplayResultV1(game, bundle.AuditSequence, closed);
    }
}
