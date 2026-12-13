using Hokmnameh.Api;

internal static partial class RankedMm01Scenarios
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan ReadyWindow = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan MixedWait = TimeSpan.FromSeconds(30);
    private static readonly Func<RankedLineup, decimal?> Accept = _ => 0m;

    internal static int Run()
    {
        int count = 0;
        void Case(string title, Action verify)
        {
            verify();
            Console.WriteLine($"PASS: MM{++count:d2} {title}");
        }

        var solo = Enumerable.Range(1, 4).Select(i => Solo(i)).ToArray();
        var duo = new[] { Duo(1), Duo(2) };
        var mixed = new[] { Duo(1), Solo(1), Solo(2) };
        Case("four independent Solo seats", () =>
        {
            var p = Need(RankedCandidateSelection.Propose(solo, Now, null, Accept));
            Check(p.Lineup.Kind == RankedLineupKind.Solo4 && Seats(p.Lineup).Select(x => x.TicketId).Distinct().Count() == 4);
        });
        Case("two intact Duo teams", () =>
        {
            var p = Need(RankedCandidateSelection.Propose(duo, Now, null, Accept));
            Check(p.Lineup.Kind == RankedLineupKind.Duo2 && p.Lineup.Team0First.TicketId == p.Lineup.Team0Second.TicketId &&
                p.Lineup.Team1First.TicketId == p.Lineup.Team1Second.TicketId);
        });
        Case("same-type priority holds with an older mixed anchor", () =>
        {
            var olderDuo = Duo(8) with { EnqueuedAt = Now.AddMinutes(-10) };
            Check(RankedCandidateSelection.Choose([olderDuo, .. solo], Now, MixedWait, Accept)?.Kind == RankedLineupKind.Solo4);
        });
        Case("missing mixed policy leaves Mixed unavailable", () =>
            Check(RankedCandidateSelection.Choose(mixed, Now, null, Accept) is null));
        Case("every Mixed ticket must meet the wait", () =>
            Check(RankedCandidateSelection.Choose([mixed[0], mixed[1], mixed[2] with { EnqueuedAt = Now.AddSeconds(-29) }],
                Now, MixedWait, Accept) is null));
        Case("unanimous ticket consent for Mixed", () =>
            Check(RankedCandidateSelection.Choose([mixed[0] with { MayMix = false }, mixed[1], mixed[2]], Now,
                MixedWait, Accept) is null));
        Case("approved Mixed preserves its Duo", () =>
        {
            var p = Need(RankedCandidateSelection.Propose(mixed, Now, MixedWait, Accept));
            Check(p.Lineup.Kind == RankedLineupKind.DuoVs2Solo &&
                p.Lineup.Team0Second.AccountId == mixed[0].SecondAccountId);
        });
        Case("declined quality estimate excludes every lineup", () =>
        {
            Check(RankedCandidateSelection.Choose(solo, Now, null, _ => null) is null);
            Check(RankedCandidateSelection.Choose(solo, Now, null, _ => -1m) is null);
        });
        Case("duplicate player cannot enter a candidate snapshot", () =>
            Reject<ArgumentException>(() => RankedCandidateSelection.Choose(
                [solo[0], solo[1] with { FirstAccountId = solo[0].FirstAccountId }, solo[2], solo[3]], Now, null, Accept)));
        Case("stable pairing minimizes cost within the same anchor", () =>
        {
            var chosen = Need(RankedCandidateSelection.Choose(solo.Reverse().ToArray(), Now, null,
                lineup => lineup.Team0Second.AccountId == solo[3].FirstAccountId ? 0m : 1m));
            Check(chosen.Team0First.AccountId == solo[0].FirstAccountId && chosen.Team0Second.AccountId == solo[3].FirstAccountId);
        });
        Case("bounded regional page and independent network rule", () =>
        {
            var window = new RankedBucketWindow("fixture", 0, 5);
            var page = solo.Select(ticket => new RankedBucketTicket(ticket, "fixture", 3)).ToArray();
            Check(RankedCandidateBucket.ProposeForWindow(window, page, Now, null, Accept) is not null);
            Reject<ArgumentException>(() => RankedCandidateBucket.ProposeForWindow(window,
                [.. page.Take(3), page[3] with { Region = "different" }], Now, null, Accept));
            var skill = new RankedSkillQuality("fixture", 100, 1);
            var skills = solo.ToDictionary(ticket => ticket.FirstAccountId, _ => new RankedSkill(100, 1));
            Check(RankedCandidateSelection.Choose(solo, Now, null, skill.CreateEvaluator(skills, 0.8, _ => false)) is null);
        });
        Case("Duo requires two authenticated actors", () =>
        {
            var p = RankedDuoParty.Create(Key(20, 1), Key(21, 1), Now);
            var invited = p.Invite(p.LeaderId, p.PartyVersion, Key(21, 2), Key(22, 1), Now, MixedWait);
            Reject<InvalidOperationException>(() => invited.AnswerInvite(p.LeaderId, invited.PartyVersion, Key(22, 1), true, Now));
            Check(invited.AnswerInvite(Key(21, 2), invited.PartyVersion, Key(22, 1), true, Now).PartnerId == Key(21, 2));
        });
        Case("party version change invalidates old binding", () =>
        {
            var p = Party(Key(21, 1), Key(21, 2), 1);
            Check(RankedQueueAdmission.TryCreateDuo(p, p.PartyVersion, p.LeaderId, Subject(p.LeaderId),
                Subject(Key(21, 2)), Key(22, 1), Now, out var binding) == RankedAdmissionResult.Allowed && binding is not null);
            var changed = p.Leave(Key(21, 2), p.PartyVersion, Now);
            Check(!changed.Matches(binding!));
            Check(RankedQueueAdmission.TryCreateDuo(changed, p.PartyVersion, p.LeaderId, Subject(p.LeaderId),
                Subject(Key(21, 2)), Key(22, 2), Now, out _) == RankedAdmissionResult.PartyRevisionChanged);
        });
        Case("Duo requires both Mixed choices", () =>
        {
            var p = Party(Key(21, 1), Key(21, 2), 1);
            Check(RankedQueueAdmission.TryCreateDuo(p, p.PartyVersion, p.LeaderId, Subject(p.LeaderId),
                Subject(Key(21, 2)) with { MixedConsent = false }, Key(22, 1), Now, out var binding) == RankedAdmissionResult.Allowed);
            Check(binding is { Ticket.MayMix: false });
        });
        Case("bot and foreign seat are ineligible", () =>
        {
            var s = Subject(Key(21, 1));
            Check(Admission(s with { Human = false }) == RankedAdmissionResult.InvalidRoster);
            Check(RankedQueueAdmission.TryCreateSolo(Key(21, 2), s, Key(22, 1), Now, out _) == RankedAdmissionResult.InvalidRoster);
        });
        Case("session, moderation and estimated skill gates", () =>
        {
            var s = Subject(Key(21, 1));
            Check(Admission(s with { ActiveSession = false }) == RankedAdmissionResult.SessionUnavailable);
            Check(Admission(s with { ReputationEligible = false }) == RankedAdmissionResult.ReputationRejected);
            Check(Admission(s with { Suspended = true }) == RankedAdmissionResult.Suspended);
            Check(Admission(s with { Skill = null }) == RankedAdmissionResult.SkillUnavailable);
        });
        Case("active participation precludes duplicate admission", () =>
        {
            var s = Subject(Key(21, 1));
            foreach (var participation in new[] { RankedParticipation.Queued, RankedParticipation.Ready, RankedParticipation.InMatch })
                Check(Admission(s with { Participation = participation }) == RankedAdmissionResult.AlreadyParticipating);
        });
        Case("three Ready answers cannot allocate", () =>
        {
            var (p, check) = Open(solo);
            var current = Fill(p, check, 3);
            Check(current.ReadyCount == 3 && current.ToAllocatorCandidate(current.ReservationId, current.Fence,
                current.Revision, Now.AddSeconds(1)) is null);
        });
        Case("four separate Ready receipts preserve parity seating", () =>
        {
            var (p, check) = Open(duo);
            var current = Fill(p, check, 4);
            var candidate = Need(current.ToAllocatorCandidate(current.ReservationId, current.Fence,
                current.Revision, Now.AddSeconds(1)));
            var seats = RankedSessionAllocator.ValidateRoster(candidate);
            Check(seats.Count == 4 && seats.Select(x => x.ReadyReceiptId).Distinct().Count() == 4 &&
                seats[0].QueueTicketId == seats[2].QueueTicketId && seats[1].QueueTicketId == seats[3].QueueTicketId);
        });
        Case("deadline blocks new allocation and allows exact replay lookup", () =>
        {
            var (p, check) = Open(solo);
            var current = Fill(p, check, 4);
            Check(current.ToAllocatorCandidate(current.ReservationId, current.Fence, current.Revision, current.Deadline) is null);
            Check(current.ToAllocatorReplayCandidate(current.ReservationId, current.Fence, current.Revision, current.Deadline) is not null);
        });
        Case("declined Ready returns only intact ready ticket and timestamp", () =>
        {
            var (p, check) = Open(duo);
            var current = Fill(p, check, 2);
            var latter = p.Lineup.Team1First;
            current = current.Respond(current.ReservationId, current.Fence, current.Revision, latter.AccountId,
                latter.TicketId, Key(28, 77), RankedReadyDecision.Decline, Now.AddSeconds(1));
            var returned = current.ReadyTicketsToReturn();
            var intact = p.Tickets.Single(t => t.TicketId == p.Lineup.Team0First.TicketId);
            Check(returned.Count == 1 && returned[0] == (intact.TicketId, intact.EnqueuedAt));
        });
        Case("worker reconstructs the exact committed Ready journal", () =>
        {
            var p = Need(RankedCandidateSelection.Propose(solo, Now, null, Accept));
            var journal = Seats(p.Lineup).Select((s, i) => new RankedCommittedReadyAnswer(i + 1, s.AccountId,
                s.TicketId, Key(28, i), RankedReadyDecision.Ready, Now.AddSeconds(1))).ToArray();
            var restored = RankedReadyCheck.RestoreCommitted(Key(25, 1), Key(26, 1), Key(27, 1), 1,
                p.Lineup, p.Tickets, Now, Now + ReadyWindow, false, journal, null, 4, RankedReadyStatus.AllReady);
            Check(restored.Revision == 4 && restored.ReadyCount == 4);
            Reject<InvalidOperationException>(() => RankedReadyCheck.RestoreCommitted(Key(25, 1), Key(26, 1),
                Key(27, 1), 1, p.Lineup, p.Tickets, Now, Now + ReadyWindow, false,
                [journal[1], journal[0], journal[2], journal[3]], null, 4, RankedReadyStatus.AllReady));
        });
        Case("exact Ready retry is idempotent and stale fence is rejected", () =>
        {
            var (p, check) = Open(solo);
            var current = Fill(p, check, 1);
            var first = p.Lineup.Team0First;
            Check(ReferenceEquals(current, current.Respond(current.ReservationId, current.Fence, 0,
                first.AccountId, first.TicketId, Key(28, 0), RankedReadyDecision.Ready, Now.AddSeconds(1))));
            Reject<InvalidOperationException>(() => current.Respond(current.ReservationId, current.Fence + 1,
                current.Revision, first.AccountId, first.TicketId, Key(28, 0), RankedReadyDecision.Ready, Now.AddSeconds(1)));
        });
        Case("season UTC rollover, six leagues, and reset cannot grant cups", () =>
        {
            var policy = new RankedSeasonPolicy("fixture", [0, 100, 200, 400, 800, 1600], 5000);
            var end = new DateTimeOffset(2026, 12, 31, 23, 59, 59, TimeSpan.Zero);
            Check(RankedSeasonPolicy.WindowContaining(end).Id == "2026-Q4");
            Check(RankedSeasonPolicy.WindowContaining(end.AddSeconds(1)).Id == "2027-Q1");
            Check(new[] { 0, 100, 200, 400, 800, 1600 }.Select(policy.LeagueFor).Distinct().Count() == 6);
            Check(policy.PreviewResetCups(25, 100) == 25 && policy.PreviewResetCups(200, 100) == 150);
        });
        Case("ranked entry and queue contracts accept no commercial field", () =>
        {
            string[] input = ["AccountId", "ActiveSession", "Human", "MixedConsent", "Participation",
                "ReputationEligible", "Skill", "Suspended"];
            var properties = typeof(RankedAdmissionSubject).GetProperties().Select(x => x.Name).Order(StringComparer.Ordinal);
            Check(properties.SequenceEqual(input, StringComparer.Ordinal));
            Check(Admission(Subject(Key(21, 1))) == RankedAdmissionResult.Allowed);
        });
        VerifyReviewSignals();
        return count;
    }

    private static void VerifyReviewSignals()
    {
        var subject = Key(30, 1);
        RankedReviewMatch First(int n, int winningTeam) => new(Key(31, n), Key(32, n), Now.AddMinutes(-n),
            subject, Key(30, 2), Key(30, 3), Key(30, 4), winningTeam);
        RankedReviewDecline Decline(int n) => new(Key(33, n), new(1, subject, Key(34, n), Key(35, n),
            RankedReadyDecision.Decline, Now.AddMinutes(-n)));
        var reviewer = new RankedIntegrityReview("fixture-review", TimeSpan.FromDays(1), 2, 3, 2);
        var staged = reviewer.Evaluate(subject, Now, [First(1, 0), First(2, 0), First(3, 0)], [Decline(1), Decline(2)]);
        Check(staged.Signals.Count == 5 && staged.Signals.All(x => x.EvidenceIds.Distinct().Count() == x.EvidenceIds.Count));
        Check(reviewer.Evaluate(subject, Now, [First(1, 0), First(2, 0), First(3, 1)], []).Signals.Count == 2);
        Reject<ArgumentException>(() => reviewer.Evaluate(subject, Now, [First(1, 0), First(1, 0)], []));
        var opened = RankedIntegrityCase.Open(Key(36, 1), staged);
        Check(opened.ReadOwn(Key(30, 2)) is null);
        Reject<InvalidOperationException>(() => opened.Review(subject, 0, true));
        var reviewed = opened.Review(Key(37, 1), 0, true);
        var pending = reviewed.Appeal(subject, Key(38, 1), 1);
        Check(ReferenceEquals(pending, pending.Appeal(subject, Key(38, 1), 1)));
        Reject<InvalidOperationException>(() => pending.ResolveAppeal(Key(37, 1), 2, true));
        Check(pending.ResolveAppeal(Key(37, 2), 2, true).ReadOwn(subject) is
            { Status: RankedReviewStatus.ClosedWithoutAction, Appeal: RankedAppealStatus.Accepted });
        Console.WriteLine("PASS: MM review evidence, scoped projection, and independent appeal");
    }

    private static (RankedCandidateProposal Proposal, RankedReadyCheck Check) Open(RankedQueueTicket[] tickets)
    {
        var proposal = Need(RankedCandidateSelection.Propose(tickets, Now, MixedWait, Accept));
        return (proposal, proposal.OpenFromCommittedReservation(Key(25, 1), Key(26, 1), Key(27, 1), 1,
            proposal.Tickets, Now, ReadyWindow));
    }

    private static RankedReadyCheck Fill(RankedCandidateProposal p, RankedReadyCheck check, int count, int offset = 0)
    {
        int i = 0;
        foreach (var seat in Seats(p.Lineup).Take(count))
            check = check.Respond(check.ReservationId, check.Fence, check.Revision, seat.AccountId, seat.TicketId,
                Key(28, offset + i++), RankedReadyDecision.Ready, Now.AddSeconds(1));
        return check;
    }

    private static RankedQueueSeat[] Seats(RankedLineup l) => [l.Team0First, l.Team0Second, l.Team1First, l.Team1Second];
    private static RankedQueueTicket Solo(int i) => new(Key(1, i), Key(2, i), null, Now.AddSeconds(-120 + i), true);
    private static RankedQueueTicket Duo(int i) => new(Key(3, i), Key(4, i), Key(5, i), Now.AddSeconds(-90 + i), true);
    private static RankedAdmissionSubject Subject(Guid id) =>
        new(id, true, true, true, false, new RankedSkill(100, 2), RankedParticipation.None, true);
    private static RankedAdmissionResult Admission(RankedAdmissionSubject subject) =>
        RankedQueueAdmission.TryCreateSolo(subject.AccountId, subject, Key(22, 1), Now, out _);

    private static RankedDuoParty Party(Guid leader, Guid partner, int ordinal)
    {
        var p = RankedDuoParty.Create(Key(20, ordinal), leader, Now);
        p = p.Invite(leader, p.PartyVersion, partner, Key(22, ordinal), Now, MixedWait);
        return p.AnswerInvite(partner, p.PartyVersion, Key(22, ordinal), true, Now);
    }

    private static Guid Key(int category, int sequence) => new(sequence + 1, (short)category, 0, new byte[8]);
    private static T Need<T>(T? value) where T : class =>
        value ?? throw new InvalidOperationException("Expected a ranked fixture result.");
    private static void Check(bool passed)
    {
        if (!passed) throw new InvalidOperationException("Ranked fixture assertion failed.");
    }
    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Ranked fixture expected {typeof(T).Name}.");
    }
}
