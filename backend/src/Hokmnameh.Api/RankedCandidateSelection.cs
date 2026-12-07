namespace Hokmnameh.Api;

// Trusted queue snapshot only, not a public DTO. The queue adapter still needs
// authenticated eligibility and consent before constructing these records.
internal sealed record RankedQueueTicket(Guid TicketId, Guid FirstAccountId, Guid? SecondAccountId,
    DateTimeOffset EnqueuedAt, bool MayMix)
{
    public bool IsDuo => SecondAccountId.HasValue;
}

internal enum RankedLineupKind { Solo4, Duo2, DuoVs2Solo }
internal readonly record struct RankedQueueSeat(Guid TicketId, Guid AccountId, int Team);
internal sealed record RankedLineup(RankedLineupKind Kind, RankedQueueSeat Team0First,
    RankedQueueSeat Team0Second, RankedQueueSeat Team1First, RankedQueueSeat Team1Second);

// A frozen selector result for the trusted queue adapter. This is not a reservation.
// The adapter must claim all chosen tickets in one durable operation and return the
// committed snapshot before the proposal can be used to open Ready.
internal sealed class RankedCandidateProposal
{
    private readonly RankedQueueTicket[] _tickets;
    public RankedLineup Lineup { get; }
    public IReadOnlyList<RankedQueueTicket> Tickets { get; }
    public DateTimeOffset SelectedAt { get; }

    internal RankedCandidateProposal(RankedLineup lineup, RankedQueueTicket[] chosen, DateTimeOffset selectedAt)
    {
        Lineup = lineup;
        _tickets = (RankedQueueTicket[])chosen.Clone();
        Tickets = Array.AsReadOnly(_tickets);
        SelectedAt = selectedAt;
    }

    public RankedReadyCheck OpenFromCommittedReservation(Guid candidateId, Guid reservationId, Guid serverId,
        long fence, IReadOnlyList<RankedQueueTicket> committedTickets, DateTimeOffset utcNow, TimeSpan readyWindow)
    {
        ArgumentNullException.ThrowIfNull(committedTickets);
        if (utcNow < SelectedAt || committedTickets.Count != _tickets.Length)
            throw new InvalidOperationException("Reservation must match the selected queue snapshot.");

        // Detect a changed party roster, queue age, consent, missing ticket, or duplicate.
        // Compare fields, not just ticket IDs, and do not depend on database row ordering.
        var committed = committedTickets.ToArray();
        if (committed.Length != _tickets.Length || !_tickets.All(ticket => committed.Contains(ticket)))
            throw new InvalidOperationException("Reservation tickets changed after selection.");

        return RankedReadyCheck.Open(candidateId, reservationId, serverId, fence, Lineup,
            committed, utcNow, readyWindow, mixedApproved: Lineup.Kind == RankedLineupKind.DuoVs2Solo);
    }
}

internal static class RankedCandidateSelection
{
    // Do not truncate silently: the caller must page candidate buckets by age/region.
    public const int BatchLimit = 20;

    public static RankedCandidateProposal? Propose(IReadOnlyList<RankedQueueTicket> snapshot, DateTimeOffset utcNow,
        TimeSpan? minimumMixedWait, Func<RankedLineup, decimal?> evaluate)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Count > BatchLimit)
            throw new ArgumentOutOfRangeException(nameof(snapshot), "Candidate batch exceeds its bound.");

        var frozen = snapshot.ToArray();
        var lineup = Choose(frozen, utcNow, minimumMixedWait, evaluate);
        if (lineup is null) return null;
        var ids = new HashSet<Guid>
        {
            lineup.Team0First.TicketId, lineup.Team0Second.TicketId,
            lineup.Team1First.TicketId, lineup.Team1Second.TicketId
        };
        var chosen = frozen.Where(t => ids.Contains(t.TicketId))
            .OrderBy(t => t.EnqueuedAt).ThenBy(t => t.TicketId).ToArray();
        return new RankedCandidateProposal(lineup, chosen, utcNow);
    }

    // Quality evaluator is mandatory, including for same-type matches. A null result
    // excludes a lineup; a non-negative result is the cost, with lower being better.
    public static RankedLineup? Choose(IReadOnlyList<RankedQueueTicket> snapshot, DateTimeOffset utcNow,
        TimeSpan? minimumMixedWait, Func<RankedLineup, decimal?> evaluate)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(evaluate);
        if (utcNow == default || utcNow.Offset != TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(utcNow));
        if (minimumMixedWait is { } wait && wait <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(minimumMixedWait));
        if (snapshot.Count > BatchLimit)
            throw new ArgumentOutOfRangeException(nameof(snapshot), "Candidate batch exceeds its bound.");

        var tickets = snapshot.ToArray();
        if (tickets.Length > BatchLimit) throw new ArgumentOutOfRangeException(nameof(snapshot));
        var ids = new HashSet<Guid>();
        var players = new HashSet<Guid>();
        foreach (var t in tickets)
        {
            if (t is null || t.TicketId == Guid.Empty || t.EnqueuedAt == default ||
                t.EnqueuedAt.Offset != TimeSpan.Zero || t.EnqueuedAt > utcNow ||
                t.FirstAccountId == Guid.Empty || !ids.Add(t.TicketId) || !players.Add(t.FirstAccountId) ||
                (t.SecondAccountId is Guid second && (second == Guid.Empty || !players.Add(second))))
                throw new ArgumentException("Queue batch contains conflicting or invalid tickets.", nameof(snapshot));
        }
        var sorted = tickets.OrderBy(t => t.EnqueuedAt).ThenBy(t => t.TicketId).ToArray();

        // Prioritize any acceptable same-type match over mixed. Within a pass,
        // select for the oldest eligible anchor first; then use cost and stable enumeration.
        for (int i = 0; i < sorted.Length; i++)
        {
            RankedQueueTicket anchor = sorted[i];
            RankedLineup? best = null;
            decimal bestCost = 0m;
            var later = sorted.Skip(i + 1).Where(t => t.IsDuo == anchor.IsDuo).ToArray();
            if (anchor.IsDuo)
            {
                foreach (var opponent in later)
                    Consider(Duos(anchor, opponent), evaluate, ref best, ref bestCost);
            }
            else
            {
                for (int j = 0; j < later.Length; j++)
                for (int k = j + 1; k < later.Length; k++)
                for (int n = k + 1; n < later.Length; n++)
                {
                    var a = later[j]; var b = later[k]; var c = later[n];
                    Consider(Solos(anchor, a, b, c), evaluate, ref best, ref bestCost);
                    Consider(Solos(anchor, b, a, c), evaluate, ref best, ref bestCost);
                    Consider(Solos(anchor, c, a, b), evaluate, ref best, ref bestCost);
                }
            }
            if (best != null) return best;
        }

        // Without an explicit mixed-wait policy, or mutual admission from all
        // tickets, mixed is unavailable. The same quality gate still applies.
        if (minimumMixedWait is not { } threshold) return null;
        var mixable = sorted.Where(t => t.MayMix && utcNow - t.EnqueuedAt >= threshold).ToArray();
        var mixedSolos = mixable.Where(t => !t.IsDuo).ToArray();
        var mixedDuos = mixable.Where(t => t.IsDuo).ToArray();
        var mixedOrder = mixable.Select((t, i) => (t.TicketId, Index: i)).ToDictionary(t => t.TicketId, t => t.Index);
        for (int i = 0; i < mixable.Length; i++)
        {
            RankedLineup? best = null;
            decimal bestCost = 0m;
            foreach (var duo in mixedDuos)
            for (int j = 0; j < mixedSolos.Length; j++)
            for (int k = j + 1; k < mixedSolos.Length; k++)
            {
                var a = mixedSolos[j]; var b = mixedSolos[k];
                int firstIndex = Math.Min(mixedOrder[duo.TicketId], Math.Min(mixedOrder[a.TicketId], mixedOrder[b.TicketId]));
                if (firstIndex != i) continue;
                Consider(new RankedLineup(RankedLineupKind.DuoVs2Solo, First(duo, 0), Second(duo, 0),
                    First(a, 1), First(b, 1)), evaluate, ref best, ref bestCost);
            }
            if (best != null) return best;
        }
        return null;
    }

    private static RankedLineup Duos(RankedQueueTicket a, RankedQueueTicket b) =>
        new(RankedLineupKind.Duo2, First(a, 0), Second(a, 0), First(b, 1), Second(b, 1));

    private static RankedLineup Solos(RankedQueueTicket a, RankedQueueTicket b, RankedQueueTicket c, RankedQueueTicket d) =>
        new(RankedLineupKind.Solo4, First(a, 0), First(b, 0), First(c, 1), First(d, 1));

    private static RankedQueueSeat First(RankedQueueTicket ticket, int team) => new(ticket.TicketId, ticket.FirstAccountId, team);
    private static RankedQueueSeat Second(RankedQueueTicket ticket, int team) =>
        new(ticket.TicketId, ticket.SecondAccountId ?? throw new InvalidOperationException("Duo required."), team);

    private static void Consider(RankedLineup candidate, Func<RankedLineup, decimal?> evaluate,
        ref RankedLineup? best, ref decimal bestCost)
    {
        if (evaluate(candidate) is not { } cost || cost < 0 || (best != null && cost >= bestCost)) return;
        best = candidate;
        bestCost = cost;
    }
}
