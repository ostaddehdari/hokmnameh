using Hokmnameh.Api;

// Opt-in, deterministic domain integration across the actual Royal planners.
// All evidence and wrapped transactions here are synthetic and process-local.
internal static class RoyalAcceptanceScenarios
{
    private static readonly DateTimeOffset Start = new(2028, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = Start.AddMinutes(20);
    private static readonly Guid Player = Id(1), Partner = Id(2), Match = Id(10), Result = Id(11);
    private static readonly string[] Pieces = ["crown-base", "crown-jewel"];
    private static readonly RoyalContentRevision Story = new("synthetic-story", "1"), Reward = new("synthetic-frame", "1");
    private static readonly RoyalPublishedCollection Collection = new("CROWN_GOLD_01", "fixture-v1", Pieces, Story, Reward);
    private static readonly RoyalCosmeticDefinition Cosmetic = new(Reward, RoyalCosmeticKind.Frame, "fixture_frame");
    private static readonly RoyalRewardKey GrantKey = new(Player, Collection.Collection.CollectionId, Collection.Collection.Revision);
    private static readonly RoyalRewardState Empty = new(null, null, null, null, null, null);
    private static readonly RoyalAdjudicatedMatch Eligible = new(Match, Result, RoyalMatchMode.Ranked,
        RoyalAdjudicationStatus.Final, Start, Start.AddMinutes(15), 0,
        [new(Player, 0, true, true, false), new(Partner, 0, true, true, false),
         new(Id(3), 1, true, true, false), new(Id(4), 1, true, true, false)]);
    private const string Policy = "synthetic-approved-policy-v1";

    internal static async Task RunAsync()
    {
        Case(1, "Ranked winner earns the first piece", () =>
            Check(Plan() is { Status: RoyalAwardStatus.Proposed, Award.PieceId: "crown-base" }));
        Case(2, "Original winning teammates get separate account receipts", () =>
        {
            var one = Plan();
            var two = RoyalLegacyAwards.Plan(Partner, Eligible, Focus(Partner), Collection.Collection, [], null);
            Check(one is { Award.AccountId: var a } && two is { Status: RoyalAwardStatus.Proposed, Award.AccountId: var b } &&
                a == Player && b == Partner && a != b && one.Award!.MatchId == two.Award!.MatchId);
        });
        Case(3, "Losing team gets no piece", () =>
            Check(Plan(Eligible with { WinningTeam = 1 }).Status == RoyalAwardStatus.NotEligible));
        Case(4, "Free match gets no piece", () =>
            Check(Plan(Eligible with { Mode = RoyalMatchMode.Casual }).Status == RoyalAwardStatus.NotEligible));
        Case(5, "Practice, LAN, private and sponsored matches get no piece", () =>
        {
            foreach (var mode in new[] { RoyalMatchMode.Practice, RoyalMatchMode.Lan, RoyalMatchMode.Private, RoyalMatchMode.Sponsored })
                Check(Plan(Eligible with { Mode = mode }).Status == RoyalAwardStatus.NotEligible);
        });
        Case(6, "Result under review cannot grant", () =>
        {
            var match = Eligible with { Status = RoyalAdjudicationStatus.PendingReview };
            Check(Plan(match).Status == RoyalAwardStatus.NotEligible &&
                Review(match, Receipt()) == RoyalReviewGateStatus.AwaitingReview);
        });
        Case(7, "Voided result cannot grant", () =>
        {
            var match = Eligible with { Status = RoyalAdjudicationStatus.Voided };
            Check(Plan(match).Status == RoyalAwardStatus.NotEligible &&
                Review(match, Receipt()) == RoyalReviewGateStatus.Ineligible);
        });
        Case(8, "A bot in the original roster is ineligible", () =>
            Check(Plan(ChangeSeat(3, seat => seat with { OriginalHuman = false })).Status == RoyalAwardStatus.NotEligible));
        Case(9, "Replacement play does not erase failed human participation", () =>
        {
            var match = ChangeSeat(0, seat => seat with { ParticipationApproved = false });
            Check(Review(match, Receipt() with { Signals = RoyalReviewSignal.BotSubstitution }) == RoyalReviewGateStatus.Clear);
            Check(Plan(match).Status == RoyalAwardStatus.NotEligible);
        });
        Case(10, "A deliberate early leave stays ineligible after review", () =>
        {
            var match = ChangeSeat(0, seat => seat with { DeliberateLeave = true });
            Check(Review(match, Receipt() with { Signals = RoyalReviewSignal.EarlyForfeit }) == RoyalReviewGateStatus.Clear);
            Check(Plan(match).Status == RoyalAwardStatus.NotEligible);
        });
        Case(11, "Repeated-result signal remains pending without cleared authority", () =>
        {
            Check(Review(Eligible, null) == RoyalReviewGateStatus.AwaitingReview);
            var pending = Receipt() with
            {
                Signals = RoyalReviewSignal.RepeatedResultPattern,
                Disposition = RoyalReviewDisposition.Pending
            };
            Check(Review(Eligible, pending) == RoyalReviewGateStatus.AwaitingReview &&
                Review(Eligible, pending with { Disposition = RoyalReviewDisposition.Rejected }) == RoyalReviewGateStatus.Ineligible);
        });
        Case(12, "Review receipt binds exact account, result, policy and chronology", () =>
        {
            var approved = Receipt();
            foreach (var receipt in new[]
            {
                approved with { ResultId = Id(99) }, approved with { AccountId = Partner },
                approved with { PolicyRevision = "other-version" }, approved with { ReviewedAt = Start.AddMinutes(1) }
            })
                Check(Review(Eligible, receipt) == RoyalReviewGateStatus.ConflictingEvidence);
        });
        Case(13, "An approved final result still requires four distinct humans", () =>
        {
            var match = ChangeSeat(2, seat => seat with { AccountId = Player });
            Check(Review(match, Receipt()) == RoyalReviewGateStatus.Clear &&
                Plan(match).Status == RoyalAwardStatus.NotEligible);
        });
        Case(14, "Focus must belong to the exact match and account", () =>
        {
            foreach (var focus in new[] { null, Focus(Player) with { MatchId = Id(99) }, Focus(Partner) })
                Check(RoyalLegacyAwards.Plan(Player, Eligible, focus, Collection.Collection, [], null).Status == RoyalAwardStatus.NoFocus);
        });
        Case(15, "Current Focus never rewrites the match-start revision", CheckFrozenFocus);
        Case(16, "Pause blocks new Focus and preserves historical reads", () =>
        {
            var catalog = Catalog(paused: true);
            Check(catalog.ReadExisting(GrantKey.CollectionId, GrantKey.CollectionRevision) == Collection &&
                RoyalFocusPlanning.Select(Player, 0, GrantKey.CollectionId, GrantKey.CollectionRevision,
                    Start, null, catalog).Status == RoyalFocusStatus.Unavailable);
        });
        Case(17, "Exact replay returns original award despite newer ownership", () =>
        {
            var original = Plan().Award!;
            Check(Plan(owned: Pieces, prior: original) == new RoyalAwardDecision(RoyalAwardStatus.Replay, original));
        });
        Case(18, "A changed immutable result cannot replay a conflicting award", () =>
        {
            var original = Plan().Award!;
            Check(Plan(Eligible with { ResultId = Id(54) }, prior: original).Status == RoyalAwardStatus.Conflict &&
                Plan(prior: original with { PieceId = "other-piece" }).Status == RoyalAwardStatus.Conflict);
        });
        Case(19, "Next piece uses active ownership and full collection stops awards", () =>
        {
            Check(Plan(owned: [Pieces[0]]) is { Status: RoyalAwardStatus.Proposed, Award.PieceId: "crown-jewel" });
            Check(Plan(owned: Pieces).Status == RoyalAwardStatus.AlreadyComplete);
        });
        Case(20, "A published revision is immutable and lifecycle replay is idempotent", CheckPublication);
        Case(21, "Completion requires all active pieces and creates entitlement only", () =>
        {
            Check(RoyalRewardClaims.Complete(Player, Collection, Cosmetic, [Pieces[0]], false, Now, Empty).Status ==
                RoyalCompletionStatus.Incomplete);
            Check(RoyalRewardClaims.Complete(Player, Collection, Cosmetic, Pieces, true, Now, Empty).Status == RoyalCompletionStatus.Held);
            var state = Complete();
            Check(state is { Completion: not null, Entitlement: not null, Claim: null, Outbox: null, Inventory: null });
        });
        await CaseAsync(22, "Four concurrent claim requests use one grant key", CheckFourClaimsAsync);
        Case(23, "Lost grant commit and lost ack reconcile without double inventory", CheckSettlementRetry);
        Case(24, "A claim request cannot change collection or cosmetic", () =>
        {
            var otherKey = GrantKey with { CollectionRevision = "other" };
            var request = new RoyalClaimRequest(Player, Id(30), otherKey, Now);
            Check(Request(Complete(), Id(30), request).Status == RoyalClaimStatus.Conflict);
            Check(RoyalRewardClaims.Request(Player, Collection, Cosmetic with { Kind = (RoyalCosmeticKind)19 },
                Id(31), Pieces, false, Now, Complete(), null).Status == RoyalClaimStatus.Conflict);
        });
        Case(25, "Compensation holds pending delivery while preserving receipts", CheckCompensation);
        Case(26, "Approved seasonal window and archive policy do not change permanent scope", CheckSeason);
        Case(27, "Cosmetic sponsor placement cannot alter piece eligibility", CheckSkin);
        Case(28, "Story revision must retain fiction label and exact asset/character references", CheckStory);
        Case(29, "Hall requires trusted completion/clue snapshots and unlocks once", CheckHall);
        Case(30, "Aggregate health reports denominators and unknown review counts", CheckHealth);
    }

    private static void CheckFrozenFocus()
    {
        var catalog = Catalog();
        var roster = Eligible.Seats.Select(x => x.AccountId).ToArray();
        var selected = roster.ToDictionary(x => x, x => (RoyalFocusSelection?)null);
        selected[Player] = RoyalFocusPlanning.Select(Player, 0, GrantKey.CollectionId, GrantKey.CollectionRevision,
            Start.AddMinutes(-1), null, catalog).Selection;
        var frozen = RoyalFocusPlanning.FreezeMatch(Match, Start, roster, catalog, selected, null);
        Check(frozen is not null && frozen[Player] == Focus(Player));
        selected[Player] = null;
        var replay = RoyalFocusPlanning.FreezeMatch(Match, Start, roster, catalog, selected, frozen);
        Check(replay is not null && replay[Player] == Focus(Player));
    }

    private static void CheckPublication()
    {
        Check(Collection.CompareCommittedRevision([]) == RoyalPublicationDecision.InsertRevision);
        Check(Collection.CompareCommittedRevision([Collection]) == RoyalPublicationDecision.ExactReplay);
        var edited = new RoyalPublishedCollection(GrantKey.CollectionId, GrantKey.CollectionRevision,
            Pieces.Reverse(), Story, Reward);
        Check(edited.CompareCommittedRevision([Collection]) == RoyalPublicationDecision.Conflict);

        var key = new RoyalContentRevision(GrantKey.CollectionId, GrantKey.CollectionRevision);
        var state = new RoyalContentAvailability(key, 1, RoyalContentStatus.Active, Start);
        var change = RoyalContentLifecycle.Change(Id(42), Id(43), Collection, "fixture", 1,
            RoyalContentStatus.Paused, Now, state, null, null);
        Check(change.Status == RoyalContentChangeStatus.Proposed && change.Availability?.AcceptsNewFocus == false);
        Check(RoyalContentLifecycle.Change(Id(42), Id(43), Collection, "fixture", 1,
            RoyalContentStatus.Paused, Now, change.Availability, change.Audit, change.Notification).Status ==
            RoyalContentChangeStatus.Replay);
    }

    private static async Task CheckFourClaimsAsync()
    {
        var state = Complete();
        var bindings = new Dictionary<Guid, RoyalClaimRequest>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accountLock = new object();
        int claims = 0, outboxes = 0;
        var racers = Enumerable.Range(60, 4).Select(async i =>
        {
            await ready.Task;
            lock (accountLock)
            {
                var key = Id(i);
                var plan = Request(state, key);
                Check(plan.Status == RoyalClaimStatus.Pending && plan.RequestToInsert is not null);
                if (plan.ClaimToInsert is not null)
                {
                    claims++;
                    outboxes++;
                    Check(plan.OutboxToInsert?.GrantKey == GrantKey);
                    state = state with { Claim = plan.ClaimToInsert, Outbox = plan.OutboxToInsert };
                }
                else Check(plan.OutboxToInsert is null);
                bindings.Add(key, plan.RequestToInsert!);
            }
        }).ToArray();
        ready.SetResult();
        await Task.WhenAll(racers);
        Check(claims == 1 && outboxes == 1 && bindings.Count == 4 && RoyalRewardClaims.IsPending(state));
        foreach (var binding in bindings.Values)
            Check(Request(state, binding.RequestId, binding) is { Status: RoyalClaimStatus.Pending, RequestToInsert: null,
                ClaimToInsert: null, OutboxToInsert: null });
        Check(RoyalRewardClaims.Complete(Player, Collection, Cosmetic, Pieces, false, Now, state) is
            { Status: RoyalCompletionStatus.Replay, Entitlement: not null });
    }

    private static void CheckSettlementRetry()
    {
        var state = Pending();
        var plan = Deliver(state);
        Check(plan is { Status: RoyalReconciliationStatus.Settled, InventoryToInsert: not null, SettlementToInsert: not null });
        // No assignment represents a transaction discarded before the atomic
        // inventory + settlement commit. The existing outbox survives.
        Check(RoyalRewardClaims.IsPending(state) && Deliver(state) == plan);
        state = state with { Inventory = plan.InventoryToInsert, Settlement = plan.SettlementToInsert };
        Check(!RoyalRewardClaims.IsPending(state) &&
            Deliver(state) is { Status: RoyalReconciliationStatus.AlreadySettled, InventoryToInsert: null, SettlementToInsert: null });
        var existingInventory = Pending() with { Inventory = plan.InventoryToInsert };
        Check(Deliver(existingInventory) is { Status: RoyalReconciliationStatus.Settled, InventoryToInsert: null });
    }

    private static void CheckCompensation()
    {
        var active = new[] { Pieces[1] };
        var state = Pending();
        Check(RoyalRewardClaims.Reconcile(GrantKey, Collection, Cosmetic, active, true, Now, state) is
            { Status: RoyalReconciliationStatus.Held, SettlementToInsert: null, InventoryToInsert: null });
        Check(RoyalRewardClaims.IsPending(state) &&
            RoyalRewardClaims.Complete(Player, Collection, Cosmetic, active, false, Now, state).Status == RoyalCompletionStatus.Replay);
        var historical = Plan().Award!;
        Check(Plan(owned: active, prior: historical) == new RoyalAwardDecision(RoyalAwardStatus.Replay, historical));
        var next = Eligible with { MatchId = Id(78), ResultId = Id(79) };
        Check(RoyalLegacyAwards.Plan(Player, next, Focus(Player) with { MatchId = next.MatchId },
            Collection.Collection, active, null) is { Status: RoyalAwardStatus.Proposed, Award.PieceId: "crown-base" });
    }

    private static void CheckSeason()
    {
        var quarter = RankedSeasonPolicy.WindowContaining(Start);
        var key = new RoyalContentRevision(GrantKey.CollectionId, GrantKey.CollectionRevision);
        var schedule = new RoyalCollectionSchedule(key, new("fixture-policy", "1"), RoyalCollectionPeriod.Seasonal,
            quarter, RoyalArchivePolicy.ContinueExisting, true);
        Check(RoyalSeasonalCollections.CanPublish(schedule) && !RoyalSeasonalCollections.CanPublish(schedule with { Approved = false }) &&
            !RoyalSeasonalCollections.CanPublish(schedule with { ArchivePolicy = null }));
        Check(RoyalSeasonalCollections.AccessAt(schedule, quarter.EndsBefore.AddTicks(-1), false, false) == RoyalSeasonalAccess.Open);
        Check(RoyalSeasonalCollections.AccessAt(schedule, quarter.EndsBefore, false, false) == RoyalSeasonalAccess.Unavailable &&
            RoyalSeasonalCollections.AccessAt(schedule, quarter.EndsBefore, false, true) == RoyalSeasonalAccess.ExistingProgressMayContinue);
        var permanent = schedule with { Period = RoyalCollectionPeriod.Permanent, Season = null, ArchivePolicy = null };
        Check(RoyalSeasonalCollections.AccessAt(permanent, quarter.EndsBefore, false, false) == RoyalSeasonalAccess.Open);
    }

    private static void CheckSkin()
    {
        var before = Plan();
        var approved = new ApprovedSponsoredSkin(Id(80), "synthetic-skin");
        var snapshot = SponsoredSkinSnapshot.Capture(Match,
            Enumerable.Range(0, 4).Select(seat => new SponsoredSeatInput(seat, true, seat == 0, approved)).ToArray());
        Check(snapshot.Placements.Count == 3 && snapshot.Placements.All(x => x.Seat != 0));
        Check(Plan() == before && Complete().Entitlement?.Cosmetic == Cosmetic);
    }

    private static void CheckStory()
    {
        var fiction = new RoyalLocalizedText("داستانی", "Fiction");
        var character = new RoyalCharacterDefinition(new("synthetic-person", "1"), new("نمونه", "Example"), fiction, null);
        var art = new RoyalStoryAsset(new("synthetic-artwork", "1"), "fixture_artwork");
        var story = new RoyalStoryDefinition(Story, new("نمونه", "Example"), new("روایت", "Story"), fiction,
            character.Key, art.Key);
        var registry = new RoyalStoryRegistry([character], [art], [story]);
        Check(registry.ReadStory(Story) == story && registry.CompareStory(story) == RoyalPublicationDecision.ExactReplay);
        Check(registry.CompareStory(story with { Artwork = new("unknown-artwork", "1") }) == RoyalPublicationDecision.Conflict);
        Check(registry.CompareStory(story with { FictionLabel = new("", "") }) == RoyalPublicationDecision.Conflict);
    }

    private static void CheckHall()
    {
        var requirements = new[] { "CROWN_GOLD_01", "synthetic-sea", "synthetic-desert", "synthetic-forest" }
            .Select((name, i) => new RoyalHallRequirement((RoyalHallRequirementRole)i, new(name, "1"))).ToArray();
        RoyalHallSymbol[] answer = [RoyalHallSymbol.Wind, RoyalHallSymbol.Root, RoyalHallSymbol.Wave];
        var policy = new RoyalHallPuzzlePolicy(new("synthetic-hall", "1"), true, requirements,
            new("synthetic-hall-cosmetic", "1"), new("synthetic-memory", "1"), answer);
        var complete = requirements.Select(x => new RoyalHallCompletion(Player, x.Collection, Start)).ToArray();
        var clues = answer.Select(x => new RoyalHallClue(Player, policy.Revision, x, Start)).ToArray();
        Check(RoyalHallPuzzle.Plan(Player, policy, Now, complete, clues[..2], answer, []).Status == RoyalHallPuzzleStatus.Locked);
        Check(RoyalHallPuzzle.Plan(Player, policy, Now, complete, clues, answer.Reverse().ToArray(), []).Status == RoyalHallPuzzleStatus.Incorrect);
        var unlock = RoyalHallPuzzle.Plan(Player, policy, Now, complete, clues, answer, []);
        Check(unlock is { Status: RoyalHallPuzzleStatus.Proposed, Unlock: not null });
        var updated = new RoyalHallPuzzlePolicy(new("synthetic-hall", "2"), false, requirements,
            new("synthetic-hall-cosmetic", "2"), new("synthetic-memory", "2"), answer);
        var replay = RoyalHallPuzzle.Plan(Player, updated, Now, null, null, null, [unlock.Unlock!]);
        Check(replay.Status == RoyalHallPuzzleStatus.Replay && replay.Unlock == unlock.Unlock);
    }

    private static void CheckHealth()
    {
        var date = DateOnly.FromDateTime(Start.UtcDateTime);
        var window = new RoyalHealthWindow(date, date.AddDays(1));
        var counts = new RoyalHealthLedgerCounts(10, 1, 8, 4, 3);
        var report = RoyalOperationalHealth.Summarize(window, counts);
        Check(report.ClaimsPending == 1 && report.ClaimCompletionRate == .75 && report.AwardAccuracy is null &&
            report.ReviewHoldRate is null && report.NotificationAnnoyanceRate is null);
        var evidence = new RoyalHealthEvidence(window, new(4, 3, 4, 1), new(10, 5, 2));
        var observed = RoyalOperationalHealth.Summarize(window, counts, evidence);
        Check(observed.AwardAccuracy == .75 && observed.ReviewHoldRate == .25 &&
            observed.NotificationFeedbackCoverage == .5 && observed.NotificationAnnoyanceRate == .4);
        Check(RoyalOperationalHealth.Summarize(window, new(0, 0, 0, 0, 0)).ClaimCompletionRate is null);
    }

    private static RoyalAdjudicatedMatch ChangeSeat(int index, Func<RoyalResultSeat, RoyalResultSeat> change)
    {
        var seats = Eligible.Seats.ToArray();
        seats[index] = change(seats[index]);
        return Eligible with { Seats = seats };
    }

    private static RoyalAwardDecision Plan(RoyalAdjudicatedMatch? match = null, IReadOnlyCollection<string>? owned = null,
        RoyalPieceAward? prior = null) =>
        RoyalLegacyAwards.Plan(Player, match ?? Eligible, Focus(Player), Collection.Collection, owned ?? [], prior);

    private static RoyalFocusAtStart Focus(Guid account) =>
        new(Match, account, GrantKey.CollectionId, GrantKey.CollectionRevision, 1, Start);

    private static RoyalPublishedCollections Catalog(bool paused = false) => new([new(Collection, paused)]);
    private static RoyalAwardReviewReceipt Receipt() =>
        new(Id(40), Match, Result, Player, Policy, RoyalReviewSignal.None, RoyalReviewDisposition.Cleared, Now);
    private static RoyalReviewGateStatus Review(RoyalAdjudicatedMatch match, RoyalAwardReviewReceipt? receipt) =>
        RoyalAwardReviewGate.Evaluate(Player, match, Policy, receipt);

    private static RoyalRewardState Complete()
    {
        var completion = RoyalRewardClaims.Complete(Player, Collection, Cosmetic, Pieces, false, Now, Empty);
        Check(completion is { Status: RoyalCompletionStatus.Proposed, Completion: not null, Entitlement: not null });
        return Empty with { Completion = completion.Completion, Entitlement = completion.Entitlement };
    }

    private static RoyalClaimPlan Request(RoyalRewardState state, Guid id, RoyalClaimRequest? existing = null) =>
        RoyalRewardClaims.Request(Player, Collection, Cosmetic, id, Pieces, false, Now, state, existing);

    private static RoyalRewardState Pending()
    {
        var state = Complete();
        var pending = Request(state, Id(30));
        Check(pending is { Status: RoyalClaimStatus.Pending, ClaimToInsert: not null, OutboxToInsert: not null });
        return state with { Claim = pending.ClaimToInsert, Outbox = pending.OutboxToInsert };
    }

    private static RoyalReconciliationPlan Deliver(RoyalRewardState state) =>
        RoyalRewardClaims.Reconcile(GrantKey, Collection, Cosmetic, Pieces, false, Now, state);

    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Royal fixture invariant failed.");
    }

    private static void Case(int id, string label, Action run)
    {
        try { run(); }
        catch (Exception ex) { throw new InvalidOperationException($"RL-T{id:00} failed: {label}", ex); }
        Passed(id, label);
    }
    private static async Task CaseAsync(int id, string label, Func<Task> run)
    {
        try { await run(); }
        catch (Exception ex) { throw new InvalidOperationException($"RL-T{id:00} failed: {label}", ex); }
        Passed(id, label);
    }

    private static void Passed(int id, string label) => Console.WriteLine($"PASS: RL-T{id:00} {label}");
}
