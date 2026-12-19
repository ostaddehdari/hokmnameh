using System;
using System.Collections.Generic;
using System.Linq;
using Hokmnameh.Api;
using Hokmnameh.Core;
using Hokmnameh.Core.Arena;
using Hokmnameh.Unity;
using Microsoft.Extensions.Configuration;

// Opt-in, deterministic and entirely local. Fixtures use synthetic decks and
// an explicit authority clock. They never send requests or emit private cards.
internal static class ArenaRulesScenarios
{
    private const long Start = 1_000;
    private static readonly Guid Match = new("a1400000-0000-4000-8000-000000000001");

    internal static void Run()
    {
        VerifyIsolation();
        VerifyTacticalPrecedence();
        VerifyDeadlineAndReplay();
        VerifySeatLegalProjection();
        VerifyTimeoutLiveness();
        VerifyPresentation();
        Console.WriteLine("PASS: Arena authority isolation, precedence, deadlines, retries, ownership and terminal liveness");
    }

    private static void VerifyIsolation()
    {
        int[] deck = OrderedDeck();
        Need(ArenaRound.RulesetId != ClassicRules.ImmutableId, "ruleset identifiers are disjoint");
        Need(!ArenaRound.TryCreatePractice(ArenaRound.RulesetId, false, Match, 0, deck, Start, out _),
            "practice is disabled by default at the selection boundary");
        Need(!ArenaRound.TryCreatePractice(ClassicRules.ImmutableId, true, Match, 0, deck, Start, out _),
            "the Classic identifier cannot select Arena authority");
        Need(!ArenaRound.TryCreatePractice(ArenaRound.RulesetId, true, Match, 0, null, Start, out _),
            "missing deck is rejected");
        int[] duplicate = OrderedDeck();
        duplicate[51] = duplicate[0];
        Need(!ArenaRound.TryCreatePractice(ArenaRound.RulesetId, true, Match, 0, duplicate, Start, out _),
            "duplicate card rejects the fixture");
        Need(!ArenaRound.TryCreatePractice(ArenaRound.RulesetId, true, Match, -1, deck, Start, out _),
            "invalid hakem cannot create a round");

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Hokm:RulesetVersion"] = ArenaRound.RulesetId }).Build();
        bool refused = false;
        try { _ = new RoomDirectory(configuration); }
        catch (InvalidOperationException) { refused = true; }
        Need(refused, "live Classic room directory cannot start with the Arena ruleset");

        var round = Practice(deck);
        var opening = round.Snapshot(0, Start);
        Need(opening.Hand.SequenceEqual(Enumerable.Range(0, 5)) && opening.LegalCards.Length == 0 &&
            opening.YourCharges == ArenaRound.InitialCharges,
            "the initial snapshot contains only the recipient's five cards");
        opening.Hand[0] = 51;
        opening.AvailableActions[0] = ArenaActionKind.PlayCard;
        Array.Fill(deck, 0);
        Need(round.Snapshot(0, Start).Hand[0] == 0 &&
            round.Snapshot(0, Start).AvailableActions.Contains(ArenaActionKind.ChooseTrump),
            "changing a seat response or input deck cannot change authority state");
        ConfirmTrump(round);
        Need(Enumerable.Range(0, 4).SelectMany(seat => round.Snapshot(seat, Start).Hand)
                .OrderBy(card => card).SequenceEqual(Enumerable.Range(0, 52)),
            "the same copied deck supplies both final packets without duplicates");
    }

    private static void VerifyTacticalPrecedence()
    {
        var round = Practice();
        long originalDeadline = round.TurnDeadlineMs;
        Need(Take(round, 1, 1, ArenaActionKind.DelegateTrump).Status == ArenaActionStatus.NotAllowed,
            "an opponent cannot delegate the trump selection");
        Need(Take(round, 0, 2, ArenaActionKind.DelegateTrump).Status == ArenaActionStatus.Accepted &&
            round.ActiveSeat == 2 && round.TurnDeadlineMs == originalDeadline &&
            round.Snapshot(0, Start).YourCharges == 1, "delegation pays once and never extends the window");
        Need(Take(round, 0, 3, ArenaActionKind.DelegateTrump).Status == ArenaActionStatus.NotAllowed,
            "delegation cannot loop");
        Need(Take(round, 0, 4, ArenaActionKind.ChooseTrump, 1).Status == ArenaActionStatus.NotAllowed,
            "old chooser loses its authority to propose");
        RequireAccepted(Take(round, 2, 5, ArenaActionKind.ChooseTrump, 1), "partner proposes a suit");
        Need(round.Phase == ArenaPhase.VetoWindow && round.Trump == -1 && round.ProposedTrump == 1 &&
            round.Snapshot(1, Start).Hand.Length == 5 && round.Snapshot(0, Start).AvailableActions.Length == 0,
            "only opponents get a veto window before the last two packets");
        RequireAccepted(Take(round, 1, 6, ArenaActionKind.Pass), "opponent passes");
        Need(Take(round, 1, 7, ArenaActionKind.VetoTrump).Status == ArenaActionStatus.NotAllowed,
            "passed opponent cannot subsequently veto");
        int vetoRevision = round.Revision;
        RequireAccepted(Take(round, 3, 8, ArenaActionKind.VetoTrump), "remaining opponent vetoes");
        Need(round.Submit(1, Key(9), vetoRevision, ArenaActionKind.VetoTrump, -1, Start).Status ==
            ArenaActionStatus.Stale, "competing commands against earlier public revision cannot win twice");
        Need(round.ActiveSeat == 2 && round.RejectedTrump == 1 && round.Snapshot(3, Start).YourCharges == 1 &&
            Take(round, 2, 10, ArenaActionKind.ChooseTrump, 1).Status == ArenaActionStatus.NotAllowed,
            "veto returns authority to the delegated chooser and rejects the same suit");
        RequireAccepted(Take(round, 2, 11, ArenaActionKind.ChooseTrump, 2), "chooser selects an alternative");
        Need(round.Phase == ArenaPhase.OpeningWindow && round.Trump == 2,
            "the second choice confirms without another veto opportunity");
        Need(Take(round, 2, 12, ArenaActionKind.TransferLead).Status == ArenaActionStatus.NotAllowed,
            "only Hakem can transfer the opening lead");
        RequireAccepted(Take(round, 0, 13, ArenaActionKind.TransferLead), "Hakem transfers opening lead");
        Need(round.ActiveSeat == 2 && round.Snapshot(0, Start).YourCharges == 0 &&
            Take(round, 0, 14, ArenaActionKind.TransferLead).Status == ArenaActionStatus.NotAllowed,
            "lead transfer spends remaining charge and cannot recur");
    }

    private static void VerifyDeadlineAndReplay()
    {
        var expired = Practice();
        int expiredRevision = expired.Revision;
        long expiredDeadline = expired.TurnDeadlineMs;
        Need(expired.Submit(0, Key(1), expiredRevision, ArenaActionKind.ChooseTrump, 0, expiredDeadline).Status ==
            ArenaActionStatus.Expired && expired.Revision == expiredRevision, "the deadline is exclusive");
        Need(expired.Submit(0, Key(2), expiredRevision, ArenaActionKind.ChooseTrump, 0, expiredDeadline - 1).Status ==
            ArenaActionStatus.Invalid, "a late command cannot move the host clock backward");

        var round = Practice();
        int revision = round.Revision;
        long deadline = round.TurnDeadlineMs;
        var accepted = round.Submit(0, Key(1), revision, ArenaActionKind.ChooseTrump, 0, deadline - 1);
        RequireAccepted(accepted, "the last in-window command is accepted");
        Need(round.Submit(1, Key(1), round.Revision, ArenaActionKind.ChooseTrump, 0, deadline).Status ==
            ArenaActionStatus.NotAllowed, "idempotency cannot impersonate another seat");
        long vetoDeadline = round.TurnDeadlineMs;
        Need(!round.AdvanceTime(vetoDeadline - 1) && round.AdvanceTime(vetoDeadline),
            "veto timeout fires once at its own deadline");
        Need(round.Phase == ArenaPhase.OpeningWindow &&
            round.TurnDeadlineMs == vetoDeadline + ArenaRound.OpeningMs,
            "new window is based on the preceding deadline");
        int newRevision = round.Revision;
        var retry = round.Submit(0, Key(1), revision, ArenaActionKind.ChooseTrump, 0, vetoDeadline + 1);
        Need(retry.Status == ArenaActionStatus.Replayed && retry.Revision == accepted.Revision &&
            round.Revision == newRevision, "an exact lost acknowledgement replays without mutation");
        Need(round.Submit(0, Key(1), revision, ArenaActionKind.ChooseTrump, 1, vetoDeadline + 1).Status ==
            ArenaActionStatus.Conflict, "changed payload cannot reuse a committed action ID");
        Need(round.Submit(0, Key(2), newRevision, ArenaActionKind.Pass, -1, vetoDeadline - 1).Status ==
            ArenaActionStatus.Invalid, "clock regression cannot reopen a command window");
    }

    private static void VerifySeatLegalProjection()
    {
        int[] anchors = Enumerable.Repeat(-1, 52).ToArray();
        anchors[0] = 0;
        anchors[15] = 1;
        anchors[16] = 13;
        var used = new HashSet<int>(anchors.Where(x => x >= 0));
        using var remaining = Enumerable.Range(0, 52).Where(x => !used.Contains(x)).GetEnumerator();
        for (int i = 0; i < anchors.Length; i++)
        {
            if (anchors[i] >= 0) continue;
            Need(remaining.MoveNext(), "fixture deck has a complete permutation");
            anchors[i] = remaining.Current;
        }

        var round = Practice(anchors);
        ConfirmTrump(round);
        RequireAccepted(Take(round, 0, 103, ArenaActionKind.Pass), "Hakem keeps lead");
        RequireAccepted(Take(round, 0, 104, ArenaActionKind.PlayCard, 0), "Hakem leads a known card");
        var own = round.Snapshot(1, Start);
        var other = round.Snapshot(2, Start);
        Need(own.LegalCards.Contains(1) && !own.LegalCards.Contains(13) &&
            own.BreakSuitCards.Contains(13) && !own.BreakSuitCards.Contains(1) &&
            own.BreakSuitCards.All(card => Array.IndexOf(own.Hand, card) >= 0),
            "separate own-seat projection for follow and break options");
        Need(other.LegalCards.Length == 0 && other.BreakSuitCards.Length == 0 &&
            other.AvailableActions.Length == 0, "other seat cannot inspect acting seat's choices");
        Need(ArenaPresentationPolicy.TryConfirmationCard(own,1,own.Revision,ArenaActionKind.PlayCard,1,out int ordinary)&&ordinary==1&&
            ArenaPresentationPolicy.TryConfirmationCard(own,1,own.Revision,ArenaActionKind.BreakSuit,13,out int breaking)&&breaking==13&&
            !ArenaPresentationPolicy.TryConfirmationCard(own,2,own.Revision,ArenaActionKind.BreakSuit,13,out var hidden)&&hidden==-1&&
            !ArenaPresentationPolicy.TryConfirmationCard(own,1,own.Revision,ArenaActionKind.PlayCard,13,out _)&&
            !ArenaPresentationPolicy.TryConfirmationCard(own,1,own.Revision-1,ArenaActionKind.BreakSuit,13,out _),
            "confirmation preview carries only valid exact selected own card; no foreign, off-suit or stale preview");
        var breakDraft=new ArenaBreakDraft();
        Need(!breakDraft.TryArm(other,1)&&breakDraft.TryArm(own,1)&&breakDraft.Active(own,1),
            "explicit Break opt-in requires current own legal Break card");
        Need(!breakDraft.Active(round.Snapshot(1,round.TurnDeadlineMs),1)&&!breakDraft.Active(own,1),
            "expired same-revision Break mode cannot reappear on retained projection");
        Need(breakDraft.TryArm(own,1)&&!breakDraft.Active(other,1)&&!breakDraft.Active(own,1),
            "foreign seat observation consumes opt-in even when revision matches");
        Need(breakDraft.TryArm(own,1),"another explicit current opt-in is allowed");
        Need(Take(round, 1, 105, ArenaActionKind.PlayCard, 13).Status == ArenaActionStatus.NotAllowed &&
            Take(round, 1, 106, ArenaActionKind.BreakSuit, 1).Status == ArenaActionStatus.NotAllowed &&
            round.Snapshot(1, Start).YourCharges == 2, "ordinary off-suit and same-suit Break are both refused");
        RequireAccepted(Take(round, 1, 107, ArenaActionKind.BreakSuit, 13), "Break plays one own off-suit card");
        var after = round.Snapshot(1, Start);
        Need(!breakDraft.Active(after,1)&&!breakDraft.Active(own,1)&&!breakDraft.TryArm(after,1),
            "observed turn revision/charge change clears Break mode before selecting another card");
        Console.WriteLine("PASS: S14-W02-T01/T03 BreakSuit opt-in expires on revision, seat or deadline; synthetic only");
        Need(after.YourCharges == 0 && !after.Hand.Contains(13) && after.Trick.Length == 2 &&
            after.Trick[1].Seat == 1 && after.Trick[1].Card == 13 && round.ActiveSeat == 2,
            "Break spends both charges exactly once and grants no extra turn");
    }

    private static void VerifyPresentation()
    {
        var round=Practice();
        var view=round.Snapshot(0,Start);
        Need(ArenaPresentationPolicy.CanConfirm(view,0,view.Revision,ArenaActionKind.DelegateTrump,-1)&&
            ArenaPresentationPolicy.CanConfirm(view,0,view.Revision,ArenaActionKind.ChooseTrump,0)&&
            !ArenaPresentationPolicy.CanConfirm(view,1,view.Revision,ArenaActionKind.ChooseTrump,0)&&
            !ArenaPresentationPolicy.CanConfirm(view,0,view.Revision,ArenaActionKind.ChooseTrump,4)&&
            !ArenaPresentationPolicy.CanConfirm(view,0,view.Revision,ArenaActionKind.DelegateTrump,0),
            "Arena own-seat exact tactical selection and valid value");
        Need(ArenaPresentationPolicy.SecondsRemaining(view)==12&&
            !ArenaPresentationPolicy.CanConfirm(round.Snapshot(0,round.TurnDeadlineMs),0,view.Revision,ArenaActionKind.ChooseTrump,0),
            "exclusive deadline blocks tactical confirmation");
        RequireAccepted(Take(round,0,90,ArenaActionKind.DelegateTrump),"explicit delegate move");
        var next=round.Snapshot(0,Start);
        Need(!ArenaPresentationPolicy.CanConfirm(next,0,view.Revision,ArenaActionKind.DelegateTrump,-1)&&
            ArenaPresentationPolicy.CanConfirm(round.Snapshot(2,Start),2,next.Revision,ArenaActionKind.ChooseTrump,1),
            "stale selection closed on revision and correct delegated seat");
        var cue=new ArenaPowerCue();cue.Observe(view.Revision,view.LastAction,Start);
        cue.Observe(next.Revision,next.LastAction,Start);
        var lateCue=new ArenaPowerCue();
        lateCue.Observe(next.Revision,next.LastAction,Start);
        Need(!lateCue.Highlight(next.Revision,next.LastAction,Start,true,false),"initial retained action never replays");
        foreach(int seat in Enumerable.Range(0,4))
        {
            var own=round.Snapshot(seat,Start);
            var seatCue=new ArenaPowerCue();seatCue.Observe(view.Revision,view.LastAction,Start);
            seatCue.Observe(own.Revision,own.LastAction,Start);
            Need(seatCue.Highlight(own.Revision,own.LastAction,Start,true,false)&&
                !seatCue.Highlight(own.Revision,own.LastAction,Start,false,false)&&
                !seatCue.Highlight(own.Revision,own.LastAction,Start,true,false),
                "public power effect same for four private projections, optional and reduced motion off");
        }
        var reducedCue=new ArenaPowerCue();reducedCue.Observe(view.Revision,view.LastAction,Start);
        reducedCue.Observe(next.Revision,next.LastAction,Start);
        Need(!reducedCue.Highlight(next.Revision,next.LastAction,Start,true,true)&&
            !reducedCue.Highlight(next.Revision,next.LastAction,Start,true,false),"reduced-motion receipt cannot replay on toggle");
        Console.WriteLine("PASS: S14-W02-T02 disabled and reduced-motion public power receipts never replay on re-enable");
        var identityCue=new ArenaPowerCue();
        identityCue.Observe(view.Revision,view.LastAction,Start);
        identityCue.Observe(next.Revision,next.LastAction,Start);
        var original=next.LastAction!.Value;
        var wrongActor=new ArenaActionReceipt(original.Kind,(original.Seat+1)%4,-1,original.Revision,false);
        Need(!identityCue.Highlight(next.Revision,wrongActor,Start,true,false)&&
            !identityCue.Highlight(next.Revision,next.LastAction,Start,true,false),
            "mismatched public actor cannot highlight or replay old cue");
        var missingCue=new ArenaPowerCue();
        missingCue.Observe(view.Revision,view.LastAction,Start);
        missingCue.Observe(next.Revision,next.LastAction,Start);
        missingCue.Observe(next.Revision,null,Start+1);
        Need(!missingCue.Highlight(next.Revision,next.LastAction,Start+2,true,false),
            "same revision missing public receipt permanently consumes cue");
        foreach(bool eligible in new[]{false,true})
        foreach(bool foreground in new[]{false,true})
        foreach(bool interactive in new[]{false,true})
            Need(ArenaPresentationPolicy.CanInteractLocalLesson(eligible,foreground,interactive)==(eligible&&foreground&&interactive),
                "offline Arena lesson requires eligible foreground AND touch viewport before local action and timed bot tick");
        Need(SafeAreaLayout.TryCreateInteractive(360,800,0,0,360,800,160,out _)&&
            !SafeAreaLayout.TryCreateInteractive(360,800,0,0,30,800,160,out _)&&
            !SafeAreaLayout.TryCreateInteractive(360,800,0,0,100,800,640,out _),
            "Arena shared viewport suppresses impossible touch or density-change frames");
        Console.WriteLine("PASS: S14-W02-T01/T02/T03 eligible foreground and usable touch viewport required for offline lesson");
        Console.WriteLine("PASS: S14-W02-T01/T02/T03 foreground interaction and exact public actor receipt continuity");
        Need(!cue.Highlight(next.Revision,next.LastAction,Start+500,true,false)&&
            !cue.Highlight(next.Revision,next.LastAction,Start+1,true,false),"expired cue cannot replay on clock rollback");
        // Skip over genuine public authority revisions, then observe the next
        // contiguous action: only the latter may have an animated highlight.
        RequireAccepted(Take(round,2,91,ArenaActionKind.ChooseTrump,1),"delegated proposal");
        RequireAccepted(Take(round,1,92,ArenaActionKind.VetoTrump),"opponent veto after proposal");
        var skipped=round.Snapshot(0,Start);
        lateCue.Observe(skipped.Revision,skipped.LastAction,Start);
        Need(!lateCue.Highlight(skipped.Revision,skipped.LastAction,Start,true,false),"power after skipped revision is baseline, not replay");
        RequireAccepted(Take(round,2,93,ArenaActionKind.ChooseTrump,2),"alternative trump");
        var observed=round.Snapshot(0,Start);
        lateCue.Observe(observed.Revision,observed.LastAction,Start);
        RequireAccepted(Take(round,0,94,ArenaActionKind.TransferLead),"subsequent exact lead transfer");
        var transferred=round.Snapshot(0,Start);
        lateCue.Observe(transferred.Revision,transferred.LastAction,Start);
        Need(lateCue.Highlight(transferred.Revision,transferred.LastAction,Start,true,false),"new contiguous public power appears");
        int sandboxCases=0;
        foreach(bool editor in new[]{false,true})
        foreach(bool androidDevelopment in new[]{false,true})
        foreach(bool diagnostics in new[]{false,true})
        foreach(bool staging in new[]{false,true})
        {
            Need(ArenaPresentationPolicy.CanOpenLocalLesson(editor,androidDevelopment,diagnostics,staging)==
                (editor||(androidDevelopment&&diagnostics&&staging)),"offline tutorial restricted to editor or diagnostic staging Android");
            sandboxCases++;
        }
        Need(sandboxCases==16,"all local tutorial profile combinations");
        Console.WriteLine("PASS: S14-W02-T01 offline lesson gated to editor or diagnostic staging Android, never production");
        Console.WriteLine("PASS: S14-W02-T01/T02/T03 exact private card confirmation and no replay of retained or skipped public power cues");
        Console.WriteLine("PASS: S14-W02-T01/T02/T03 tactical selection exact revision/seat/deadline, public-only optional cue and reduced motion; synthetic");
    }

    private static void VerifyTimeoutLiveness()
    {
        foreach (int hakem in Enumerable.Range(0, 4))
        foreach (int offset in Enumerable.Range(0, 8))
        {
            int[] deck = Enumerable.Range(0, 52).Select(index => (index * 5 + offset) % 52).ToArray();
            long start = long.MaxValue - 2_000_000; // Exercise the monotonic clock near its upper bound.
            var round = Practice(deck, hakem, start);
            Need(round.AdvanceTime(long.MaxValue) && round.Phase == ArenaPhase.Finished,
                "deterministic timeout choices cannot deadlock");
            var terminal = round.Snapshot(hakem, long.MaxValue);
            int tricks = terminal.Team0Tricks + terminal.Team1Tricks;
            int[] cards = Enumerable.Range(0, 4)
                .SelectMany(seat => round.Snapshot(seat, long.MaxValue).Hand).ToArray();
            Need(terminal.WinnerTeam is 0 or 1 && Math.Max(terminal.Team0Tricks, terminal.Team1Tricks) == 7 &&
                tricks >= 7 && tricks <= 13 && cards.Length == 52 - 4 * tricks &&
                cards.Distinct().Count() == cards.Length, "terminal trick and card conservation");
            Need(terminal.AvailableActions.Length == 0 && terminal.RemainingMs == 0 &&
                !round.AdvanceTime(long.MaxValue), "terminal state cannot advance twice");
        }
    }

    private static ArenaRound Practice(int[]? deck = null, int hakem = 0, long start = Start)
    {
        if (!ArenaRound.TryCreatePractice(ArenaRound.RulesetId, true, Match, hakem,
                deck ?? OrderedDeck(), start, out var round) || round is null)
            throw new InvalidOperationException("Arena fixture creation failed.");
        return round;
    }

    private static void ConfirmTrump(ArenaRound round)
    {
        RequireAccepted(Take(round, 0, 100, ArenaActionKind.ChooseTrump, 2), "initial suit proposal");
        RequireAccepted(Take(round, 1, 101, ArenaActionKind.Pass), "first explicit pass");
        RequireAccepted(Take(round, 3, 102, ArenaActionKind.Pass), "second explicit pass");
    }

    private static int[] OrderedDeck() => Enumerable.Range(0, 52).ToArray();

    private static Guid Key(int id) => new Guid(id, 0, 0, new byte[8]);

    private static ArenaActionResult Take(ArenaRound round, int seat, int id, ArenaActionKind kind, int value = -1) =>
        round.Submit(seat, Key(id), round.Revision, kind, value, Start);

    private static void RequireAccepted(ArenaActionResult result, string label) =>
        Need(result.Status == ArenaActionStatus.Accepted, label);

    private static void Need(bool expected, string label)
    {
        if (!expected) throw new InvalidOperationException("Arena: " + label);
    }
}
