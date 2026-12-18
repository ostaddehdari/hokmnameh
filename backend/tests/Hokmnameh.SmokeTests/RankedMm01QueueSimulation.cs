using System.Text.Json;
using Hokmnameh.Api;

internal static partial class RankedMm01Scenarios
{
    private const int SimulationHorizonSeconds = 120;
    private const string SimulationRegion = "synthetic";

    private sealed record SimulationPlayer(int Label, int Skill, int RttMs);
    private sealed record SimulationEntry(int ArrivesAtSeconds, SimulationPlayer First,
        SimulationPlayer? Second = null, bool MayMix = true);
    private sealed record SimulationCase(string Name, SimulationEntry[] Entries);
    private sealed record SimulatedPairing(string Teams, double EstimatedFavorite, int WorstRttMs, bool Eligible);
    private sealed record SimulatedSelection(string Kind, int SelectedAtSeconds, double EstimatedFavorite,
        int WorstRttMs, int[] TicketWaitSeconds);
    private sealed record SimulatedWindow(string Scenario, int OfferedTickets, int UnmatchedAtHorizon,
        int SelectionCycles, int CandidatesEvaluated, int RejectedForFairness, int RejectedForRtt,
        SimulatedPairing[] SoloPartitions, SimulatedSelection[] Selections);

    internal static void RunQueueSimulation()
    {
        LoadPolicy[] policies =
        [
            new("same-type", null, 0.72, 100),
            new("mixed-after-30s", TimeSpan.FromSeconds(30), 0.72, 100),
            new("mixed-after-90s", TimeSpan.FromSeconds(90), 0.72, 100),
            new("mixed-after-30s-strict", TimeSpan.FromSeconds(30), 0.60, 65)
        ];
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var scenarios = QueueSimulationCases();
        foreach (var policy in policies)
        {
            var windows = scenarios.Select(scenario => SimulateQueue(scenario, policy)).ToArray();
            ValidateSimulation(windows, policy);
            var placements = windows.SelectMany(window => window.Selections).ToArray();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                format = "hokmnameh-s07-ranked-simulation-v1",
                sample = "synthetic-event-time",
                policy = policy.Name,
                candidateBatchLimit = RankedCandidateSelection.BatchLimit,
                horizonSeconds = SimulationHorizonSeconds,
                mixedAfterSeconds = policy.MixedAfter?.TotalSeconds,
                maximumFavoredSide = policy.MaxFavoredSide,
                maximumRttMs = policy.MaxRttMs,
                matchedTickets = placements.Sum(item => item.TicketWaitSeconds.Length),
                unmatchedTickets = windows.Sum(window => window.UnmatchedAtHorizon),
                soloMatches = placements.Count(item => item.Kind == nameof(RankedLineupKind.Solo4)),
                duoMatches = placements.Count(item => item.Kind == nameof(RankedLineupKind.Duo2)),
                mixedMatches = placements.Count(item => item.Kind == nameof(RankedLineupKind.DuoVs2Solo)),
                ticketWaitP95Seconds = Percentile95(placements.SelectMany(item => item.TicketWaitSeconds)
                    .Select(seconds => (double)seconds)),
                worstMatchRttP95Ms = Percentile95(placements.Select(item => (double)item.WorstRttMs)),
                favoriteEstimateP95 = Percentile95(placements.Select(item => item.EstimatedFavorite)),
                windows
            }, options));
        }
    }

    private static void ValidateSimulation(SimulatedWindow[] windows, LoadPolicy policy)
    {
        void Need(bool condition, string detail)
        {
            if (!condition) throw new InvalidOperationException("S07 queue simulation: " + policy.Name + ": " + detail);
        }
        Need(windows.Length == 7, "all scenario windows executed");
        foreach (var window in windows)
        {
            Need(window.UnmatchedAtHorizon >= 0 &&
                window.UnmatchedAtHorizon + window.Selections.Sum(selection => selection.TicketWaitSeconds.Length) == window.OfferedTickets,
                window.Scenario + " ticket accounting");
            Need(window.CandidatesEvaluated >= 0 && window.SelectionCycles >= 0 &&
                (long)window.CandidatesEvaluated <= (long)window.SelectionCycles * 3 * RankedCandidateSelection.BatchLimit *
                    RankedCandidateSelection.BatchLimit * RankedCandidateSelection.BatchLimit * RankedCandidateSelection.BatchLimit,
                window.Scenario + " bounded candidate evaluation");
            foreach (var selected in window.Selections)
            {
                Need(selected.SelectedAtSeconds >= 0 && selected.SelectedAtSeconds <= SimulationHorizonSeconds &&
                    selected.WorstRttMs <= policy.MaxRttMs && selected.EstimatedFavorite <= policy.MaxFavoredSide,
                    window.Scenario + " elapsed/RTT/fairness");
                Need(selected.TicketWaitSeconds.All(wait => wait >= 0 && wait <= selected.SelectedAtSeconds),
                    window.Scenario + " observed wait");
                if (selected.Kind == nameof(RankedLineupKind.DuoVs2Solo))
                    Need(policy.MixedAfter is { } threshold && selected.TicketWaitSeconds.Length == 3 &&
                        selected.TicketWaitSeconds.All(wait => wait >= threshold.TotalSeconds),
                        window.Scenario + " Mixed waits for every ticket");
                else
                    Need(selected.TicketWaitSeconds.Length == (selected.Kind == nameof(RankedLineupKind.Solo4) ? 4 : 2),
                        window.Scenario + " intact team format");
            }
        }
        Need(windows.Single(window => window.Scenario == "four-solo-partitions").SoloPartitions.Length == 3,
            "exactly three unique four-Solo partitions");
        Need(!windows.Single(window => window.Scenario == "mixed-consent-denied").Selections.Any(),
            "Mixed denied without unanimous consent");
        Need(!windows.Single(window => window.Scenario == "rtt-rejection").Selections.Any(),
            "RTT rejection blocks placement");
        if (!policy.MixedAfter.HasValue)
            Need(windows.All(window => window.Selections.All(selection => selection.Kind != nameof(RankedLineupKind.DuoVs2Solo))),
                "unapproved Mixed remains closed");
        var priority = windows.Single(window => window.Scenario == "same-type-priority-at-mixed-boundary");
        Need(priority.Selections.Length != 0 && priority.Selections[0].Kind == nameof(RankedLineupKind.Solo4),
            "same-format priority at mixed boundary");
    }

    private static SimulationCase[] QueueSimulationCases()
    {
        var a = new SimulationPlayer(1, 1660, 40);
        var b = new SimulationPlayer(2, 1520, 60);
        var c = new SimulationPlayer(3, 1480, 55);
        var d = new SimulationPlayer(4, 1320, 70);
        var balancedSolos = new SimulationEntry[] { new(0, a), new(0, b), new(0, c), new(0, d) };
        var duo = new SimulationEntry(0, a, d);
        var mixedSolos = new SimulationEntry[] { new(5, b), new(9, c) };
        return
        [
            new("four-solo-partitions", balancedSolos),
            new("two-intact-duos", [duo, new(11, b, c)]),
            new("mixed-after-last-ticket-waits", [duo, .. mixedSolos]),
            new("mixed-consent-denied", [duo with { MayMix = false }, .. mixedSolos]),
            new("rtt-rejection", [.. balancedSolos.Take(3), new(0, d with { RttMs = 180 })]),
            new("fairness-rejection", [duo, new(11, b with { Skill = 2200 }, c with { Skill = 2200 })]),
            new("same-type-priority-at-mixed-boundary",
                [duo, new(0, b), new(0, c), new(30, new(5, 1475, 56)), new(30, new(6, 1495, 51))])
        ];
    }

    private static SimulatedWindow SimulateQueue(SimulationCase scenario, LoadPolicy policy)
    {
        var players = new Dictionary<Guid, SimulationPlayer>();
        Guid Register(SimulationPlayer player)
        {
            Guid id = Key(62, player.Label);
            players.Add(id, player);
            return id;
        }

        var arrivals = scenario.Entries.Select((entry, index) => new RankedQueueTicket(Key(63, index),
            Register(entry.First), entry.Second is { } second ? Register(second) : null,
            Now.AddSeconds(entry.ArrivesAtSeconds), entry.MayMix)).ToArray();
        var skills = players.ToDictionary(pair => pair.Key, pair => new RankedSkill(pair.Value.Skill, 4));
        var quality = new RankedSkillQuality("synthetic-queue-v1", 180, 1);
        int Rtt(RankedLineup lineup) => Seats(lineup).Max(seat => players[seat.AccountId].RttMs);
        double Balance(RankedLineup lineup) => quality.Estimate(skills[lineup.Team0First.AccountId],
            skills[lineup.Team0Second.AccountId], skills[lineup.Team1First.AccountId],
            skills[lineup.Team1Second.AccountId])!.Value.WorstSide;
        var evaluate = quality.CreateEvaluator(skills, policy.MaxFavoredSide,
            lineup => Rtt(lineup) <= policy.MaxRttMs);
        var partitions = new Dictionary<string, SimulatedPairing>(StringComparer.Ordinal);
        var selected = new List<SimulatedSelection>();
        var consumed = new HashSet<Guid>();
        int scans = 0, evaluated = 0, unfair = 0, slow = 0;
        bool measurePartitions = arrivals.Length == 4 && arrivals.All(ticket => !ticket.IsDuo);

        decimal? ObserveCandidate(RankedLineup lineup)
        {
            double balance = Balance(lineup);
            int rtt = Rtt(lineup);
            decimal? cost = evaluate(lineup);
            evaluated++;
            if (balance > policy.MaxFavoredSide) unfair++;
            if (rtt > policy.MaxRttMs) slow++;
            if (measurePartitions)
            {
                string Label(RankedQueueSeat seat) => players[seat.AccountId].Label.ToString(
                    System.Globalization.CultureInfo.InvariantCulture);
                string teams = $"{Label(lineup.Team0First)}+{Label(lineup.Team0Second)}" +
                    $" vs {Label(lineup.Team1First)}+{Label(lineup.Team1Second)}";
                partitions.TryAdd(teams, new(teams, balance, rtt, cost.HasValue));
            }
            return cost;
        }

        // A queue can change only on arrival or as a ticket crosses its Mixed threshold.
        // Advance the virtual clock to those instants and to the final horizon.
        var moments = new SortedSet<DateTimeOffset>(arrivals.Select(ticket => ticket.EnqueuedAt));
        var windowEnd = Now.AddSeconds(SimulationHorizonSeconds);
        if (policy.MixedAfter is { } mixedAfter)
            foreach (var ticket in arrivals)
                if (ticket.MayMix && ticket.EnqueuedAt + mixedAfter <= windowEnd)
                    moments.Add(ticket.EnqueuedAt + mixedAfter);
        moments.Add(windowEnd);

        var window = new RankedBucketWindow(SimulationRegion, 1, 1);
        foreach (var moment in moments)
        {
            var waiting = arrivals.Where(ticket => ticket.EnqueuedAt <= moment && !consumed.Contains(ticket.TicketId))
                .Select(ticket => new RankedBucketTicket(ticket, SimulationRegion, 1)).ToList();
            while (waiting.Count >= 2)
            {
                scans++;
                var proposal = RankedCandidateBucket.ProposeForWindow(window, waiting, moment,
                    policy.MixedAfter, ObserveCandidate);
                if (proposal is null) break;
                foreach (var ticket in proposal.Tickets) consumed.Add(ticket.TicketId);
                waiting.RemoveAll(item => consumed.Contains(item.Ticket.TicketId));
                int[] waits = proposal.Tickets.Select(ticket => (int)(moment - ticket.EnqueuedAt).TotalSeconds).ToArray();
                selected.Add(new(proposal.Lineup.Kind.ToString(), (int)(moment - Now).TotalSeconds,
                    Balance(proposal.Lineup), Rtt(proposal.Lineup), waits));
            }
        }
        return new(scenario.Name, arrivals.Length, arrivals.Length - consumed.Count, scans, evaluated,
            unfair, slow, partitions.Values.OrderBy(partition => partition.Teams, StringComparer.Ordinal).ToArray(),
            selected.ToArray());
    }
}
