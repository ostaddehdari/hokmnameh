using System.Diagnostics;
using System.Text.Json;
using Hokmnameh.Api;

internal static partial class RankedMm01Scenarios
{
    private const int WindowsPerPolicy = 250;
    private const int AttemptsPerWindow = 10;

    private sealed record LoadPolicy(string Name, TimeSpan? MixedAfter, double MaxFavoredSide, int MaxRttMs);
    private sealed record WindowSample(double[] AdmitMs, IReadOnlyList<double> PlacementMs, int Admitted,
        int Published, int Deferred, int Mixed, int SameType, int FaultBeforeSave, int LostReply, int Requeues,
        int DuplicateClaimsRefused, int UnmatchedTickets);

    // Local measurements only. Processes no identities, endpoints or actual
    // DB calls beyond the allocator's independent roster validation method.
    internal static void RunLoad()
    {
        LoadPolicy[] policies =
        [
            new("same-type", null, 0.8, 110),
            new("mixed-30s", TimeSpan.FromSeconds(30), 0.8, 110),
            new("mixed-90s", TimeSpan.FromSeconds(90), 0.8, 110),
            new("mixed-30s-strict", TimeSpan.FromSeconds(30), 0.62, 54)
        ];
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var process = Process.GetCurrentProcess();
        var parallel = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8),
            CancellationToken = budget.Token
        };
        foreach (var policy in policies)
        {
            var windows = new WindowSample[WindowsPerPolicy];
            var claims = new FixtureClaims();
            long start = Stopwatch.GetTimestamp();
            var cpuStart = process.TotalProcessorTime;
            Parallel.For(0, windows.Length, parallel,
                index => windows[index] = ExerciseWindow(index, policy, claims, budget.Token));
            double wallMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            double cpuMs = (process.TotalProcessorTime - cpuStart).TotalMilliseconds;
            int accepted = windows.Sum(w => w.Admitted);
            int published = windows.Sum(w => w.Published);
            int denied = windows.Sum(w => w.DuplicateClaimsRefused);
            Check(accepted + windows.Sum(w => w.Deferred) == windows.Length * AttemptsPerWindow);
            Check(published == claims.Allocations && denied == published && claims.ActiveAccounts == published * 4 &&
                claims.ActiveSeats == claims.ActiveAccounts);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                format = "hokmnameh-s12-mm01-local-v1",
                policy = policy.Name,
                sample = "synthetic-process-local",
                attempts = WindowsPerPolicy * AttemptsPerWindow,
                admitted = accepted,
                admissionRefused = windows.Sum(w => w.Deferred),
                refusedRatio = (double)windows.Sum(w => w.Deferred) / (WindowsPerPolicy * AttemptsPerWindow),
                authorizedLocalAllocations = published,
                unmatchedTickets = windows.Sum(w => w.UnmatchedTickets),
                mixed = windows.Sum(w => w.Mixed),
                sameType = windows.Sum(w => w.SameType),
                requeues = windows.Sum(w => w.Requeues),
                beforeSaveFaults = windows.Sum(w => w.FaultBeforeSave),
                lostReplies = windows.Sum(w => w.LostReply),
                duplicateClaimsRefused = denied,
                admissionP95Ms = Percentile95(windows.SelectMany(w => w.AdmitMs)),
                placementP95Ms = Percentile95(windows.SelectMany(w => w.PlacementMs)),
                wallMs,
                processCpuMs = cpuMs,
                postgresWaitMs = (double?)null
            }));
        }
    }

    private static WindowSample ExerciseWindow(int windowNumber, LoadPolicy policy, FixtureClaims claims,
        CancellationToken cancellationToken)
    {
        int baseIndex = (windowNumber + 1) * 100;
        var waiting = new List<RankedBucketTicket>(AttemptsPerWindow);
        var skills = new Dictionary<Guid, RankedSkill>();
        var net = new Dictionary<Guid, int>();
        var enqueueTimes = new double[AttemptsPerWindow];
        var placement = new List<double>(AttemptsPerWindow);
        int admitted = 0, deferred = 0, published = 0, mixed = 0, sameType = 0, before = 0, after = 0, requeues = 0, refused = 0;
        const string region = "synthetic";

        for (int i = 0; i < AttemptsPerWindow; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long start = Stopwatch.GetTimestamp();
            int ordinal = baseIndex + i;
            Guid first = Key(51, ordinal), ticket = Key(52, ordinal);
            var moment = Now.AddSeconds(-20 - (i * 27 % 100));
            var s = Subject(first) with
            {
                ActiveSession = i != 9 || windowNumber % 3 != 0,
                ReputationEligible = i != 8 || windowNumber % 7 != 0,
                Skill = new RankedSkill(100 + (ordinal * 19 % 90), 2)
            };

            RankedQueueTicket? item;
            RankedAdmissionResult result;
            bool asDuo = i == 2 || (windowNumber % 2 == 0 && i == 4);
            if (asDuo)
            {
                var second = Subject(Key(53, ordinal)) with { Skill = new RankedSkill(105 + (ordinal * 13 % 90), 3) };
                var party = LoadParty(first, second.AccountId, ordinal, moment);
                result = RankedQueueAdmission.TryCreateDuo(party, party.PartyVersion, first, s, second,
                    ticket, moment, out var binding);
                item = binding?.Ticket;
                if (result == RankedAdmissionResult.Allowed)
                    AddFacts(second, ordinal + 7, skills, net);
            }
            else result = RankedQueueAdmission.TryCreateSolo(first, s, ticket, moment, out item);

            if (result == RankedAdmissionResult.Allowed)
            {
                AddFacts(s, ordinal, skills, net);
                waiting.Add(new(Need(item), region, 1));
                admitted++;
            }
            else
            {
                Check(item is null);
                deferred++;
            }
            enqueueTimes[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        var quality = new RankedSkillQuality("synthetic-profile", 90, 1);
        var evaluate = quality.CreateEvaluator(skills, policy.MaxFavoredSide,
            lineup => Seats(lineup).All(seat => net[seat.AccountId] <= policy.MaxRttMs));
        for (int i = 0; waiting.Count >= 2; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long start = Stopwatch.GetTimestamp();
            var proposal = RankedCandidateBucket.ProposeForWindow(new(region, 1, 1),
                waiting, Now, policy.MixedAfter, evaluate);
            if (proposal is null) break;
            var ready = proposal.OpenFromCommittedReservation(Key(54, baseIndex + i), Key(55, baseIndex + i),
                Key(56, windowNumber), 1, proposal.Tickets, Now, ReadyWindow);
            ready = Fill(proposal, ready, 4, baseIndex + 4 * i);
            var candidate = Need(ready.ToAllocatorCandidate(ready.ReservationId, ready.Fence, ready.Revision, Now.AddSeconds(1)));
            var fault = ((windowNumber + i) % 17) switch
            {
                0 => FixtureFault.BeforeCommit, 1 => FixtureFault.AfterCommit, _ => FixtureFault.None
            };

            Guid? match;
            try
            {
                match = claims.TryCommit(candidate, fault);
                Check(fault == FixtureFault.None);
            }
            catch (FixtureInterruption e)
            {
                Check(e.AfterCommit == (fault == FixtureFault.AfterCommit));
                if (e.AfterCommit) after++;
                else
                {
                    before++;
                    requeues += proposal.Tickets.Count;
                }
                match = claims.TryCommit(candidate, FixtureFault.None);
            }
            Check(match.HasValue && claims.TryCommit(candidate, FixtureFault.None) == match);
            // Distinct worker handoffs for these same active players cannot
            // create another reservation. Each shard also shares the claim lock.
            var contender = candidate with { CandidateId = Key(57, baseIndex + i), ReservationId = Key(58, baseIndex + i) };
            Check(claims.TryCommit(contender, FixtureFault.None) is null);
            refused++;
            published++;
            if (proposal.Lineup.Kind == RankedLineupKind.DuoVs2Solo) mixed++;
            else sameType++;
            var reserved = proposal.Tickets.Select(x => x.TicketId).ToHashSet();
            waiting.RemoveAll(item => reserved.Contains(item.Ticket.TicketId));
            placement.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }

        return new(enqueueTimes, placement, admitted, published, deferred, mixed, sameType, before, after,
            requeues, refused, waiting.Count);
    }

    private static RankedDuoParty LoadParty(Guid leader, Guid partner, int ordinal, DateTimeOffset time)
    {
        var p = RankedDuoParty.Create(Key(59, ordinal), leader, time);
        p = p.Invite(leader, p.PartyVersion, partner, Key(60, ordinal), time, ReadyWindow);
        return p.AnswerInvite(partner, p.PartyVersion, Key(60, ordinal), true, time);
    }

    private static void AddFacts(RankedAdmissionSubject subject, int ordinal,
        Dictionary<Guid, RankedSkill> skills, Dictionary<Guid, int> net)
    {
        skills.Add(subject.AccountId, subject.Skill ?? throw new InvalidOperationException("Missing fixture skill."));
        net.Add(subject.AccountId, 20 + ordinal * 29 % 90);
    }

    private static double? Percentile95(IEnumerable<double> values)
    {
        var samples = values.Order().ToArray();
        return samples.Length == 0 ? null : samples[(int)Math.Ceiling(samples.Length * 0.95) - 1];
    }

    private enum FixtureFault { None, BeforeCommit, AfterCommit }
    private sealed class FixtureInterruption(bool afterCommit) : Exception("Synthetic in-process worker interruption.")
    {
        internal bool AfterCommit { get; } = afterCommit;
    }

    // Shared in-process commit state. A fault before commit leaves the state
    // unchanged, a lost reply leaves the allocation and all claims intact.
    // PostgreSQL uniqueness/durability is separately exercised by integration.
    private sealed class FixtureClaims
    {
        private sealed record Committed(Guid MatchId, Guid Reservation, IReadOnlyList<RankedAllocatedSeat> Seats);
        private readonly object _gate = new();
        private readonly Dictionary<Guid, Committed> _candidates = new();
        private readonly HashSet<Guid> _reservations = new();
        private readonly Dictionary<Guid, Guid> _players = new();
        private readonly HashSet<(Guid, int)> _seats = new();
        internal int Allocations => _candidates.Count;
        internal int ActiveAccounts => _players.Count;
        internal int ActiveSeats => _seats.Count;

        internal Guid? TryCommit(RankedReadyCandidate candidate, FixtureFault fault)
        {
            var seats = RankedSessionAllocator.ValidateRoster(candidate);
            lock (_gate)
            {
                if (_candidates.TryGetValue(candidate.CandidateId, out var prior))
                    return prior.Reservation == candidate.ReservationId && prior.Seats.SequenceEqual(seats)
                        ? prior.MatchId : null;
                if (_reservations.Contains(candidate.ReservationId) || seats.Any(seat => _players.ContainsKey(seat.AccountId)))
                    return null;
                if (fault == FixtureFault.BeforeCommit) throw new FixtureInterruption(false);
                Guid match = Key(61, _candidates.Count);
                _candidates.Add(candidate.CandidateId, new(match, candidate.ReservationId, seats));
                _reservations.Add(candidate.ReservationId);
                foreach (var seat in seats)
                {
                    Check(_seats.Add((match, seat.Seat)));
                    _players.Add(seat.AccountId, match);
                }
                if (fault == FixtureFault.AfterCommit) throw new FixtureInterruption(true);
                return match;
            }
        }
    }
}
