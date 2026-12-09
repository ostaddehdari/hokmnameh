namespace Hokmnameh.Api;

internal enum RankedReadyStatus { Pending, AllReady, Declined, Expired }
internal enum RankedReadyDecision { Ready, Decline }

// Trusted persisted input for one Ready revision, never a request DTO.
internal readonly record struct RankedCommittedReadyAnswer(int Revision, Guid AccountId, Guid TicketId,
    Guid ReceiptId, RankedReadyDecision Decision, DateTimeOffset AnsweredAt);

// Internal transition model. The adapter must supply authenticated account and server time,
// write transitions with a durable compare-and-swap on reservation/fence/revision, and only
// hand off the committed revision. This model does not itself claim tickets or allocate rooms.
internal sealed class RankedReadyCheck
{
    private sealed record Seat(RankedQueueSeat Member, DateTimeOffset EnqueuedAt);
    private sealed record Answer(Guid ReceiptId, RankedReadyDecision Decision, DateTimeOffset At);

    private readonly Seat[] _seats;
    private readonly Answer?[] _answers;
    private readonly DateTimeOffset _updatedAt;
    private readonly bool _mixedApproved;
    private readonly Guid _candidateId;
    private readonly Guid _serverId;
    private readonly DateTimeOffset _opened;

    public Guid ReservationId { get; }
    public long Fence { get; }
    public int Revision { get; }
    public DateTimeOffset Deadline { get; }
    public RankedReadyStatus Status { get; }
    public int ReadyCount => _answers.Count(a => a?.Decision == RankedReadyDecision.Ready);

    private RankedReadyCheck(Guid candidateId, Guid reservationId, Guid serverId, long fence,
        DateTimeOffset opened, DateTimeOffset deadline, bool mixedApproved, Seat[] seats)
    {
        _candidateId = candidateId;
        ReservationId = reservationId;
        _serverId = serverId;
        Fence = fence;
        _opened = opened;
        Deadline = deadline;
        _mixedApproved = mixedApproved;
        _seats = seats;
        _answers = new Answer?[4];
        _updatedAt = opened;
        Status = RankedReadyStatus.Pending;
    }

    private RankedReadyCheck(RankedReadyCheck previous, Answer?[] answers,
        RankedReadyStatus status, DateTimeOffset utcNow)
    {
        _candidateId = previous._candidateId;
        ReservationId = previous.ReservationId;
        _serverId = previous._serverId;
        Fence = previous.Fence;
        _opened = previous._opened;
        Deadline = previous.Deadline;
        _mixedApproved = previous._mixedApproved;
        _seats = previous._seats;
        _answers = answers;
        _updatedAt = utcNow;
        Status = status;
        Revision = previous.Revision + 1;
    }

    public static RankedReadyCheck Open(Guid candidateId, Guid reservationId, Guid serverId,
        long fence, RankedLineup lineup, IReadOnlyList<RankedQueueTicket> reservedTickets,
        DateTimeOffset utcNow, TimeSpan readyWindow, bool mixedApproved)
    {
        ArgumentNullException.ThrowIfNull(lineup);
        ArgumentNullException.ThrowIfNull(reservedTickets);
        if (utcNow == default || utcNow.Offset != TimeSpan.Zero || readyWindow <= TimeSpan.Zero ||
            readyWindow > DateTimeOffset.MaxValue - utcNow ||
            candidateId == Guid.Empty || reservationId == Guid.Empty || serverId == Guid.Empty || fence <= 0 ||
            reservedTickets.Count is < 2 or > 4)
            throw new ArgumentException("Invalid ready reservation or deadline.");

        var members = new[] { lineup.Team0First, lineup.Team0Second, lineup.Team1First, lineup.Team1Second };
        var groups = members.GroupBy(m => m.TicketId).ToArray();
        var ticketCount = lineup.Kind switch
        {
            RankedLineupKind.Solo4 => 4,
            RankedLineupKind.Duo2 => 2,
            RankedLineupKind.DuoVs2Solo when mixedApproved => 3,
            _ => throw new ArgumentException("Unapproved or invalid ranked lineup.", nameof(lineup))
        };
        var tickets = new Dictionary<Guid, RankedQueueTicket>();
        foreach (var t in reservedTickets)
            if (t is null || t.TicketId == Guid.Empty || !tickets.TryAdd(t.TicketId, t))
                throw new ArgumentException("Conflicting reserved tickets.", nameof(reservedTickets));

        if (tickets.Count != ticketCount || groups.Length != ticketCount ||
            members.Select(m => m.AccountId).Distinct().Count() != 4 ||
            members.Any(m => m.AccountId == Guid.Empty) ||
            members[0].Team != 0 || members[1].Team != 0 || members[2].Team != 1 || members[3].Team != 1)
            throw new ArgumentException("Ready check requires four distinct accounts and two fixed teams.", nameof(lineup));

        foreach (var group in groups)
        {
            if (!tickets.TryGetValue(group.Key, out var ticket) ||
                ticket.EnqueuedAt == default || ticket.EnqueuedAt.Offset != TimeSpan.Zero || ticket.EnqueuedAt > utcNow ||
                (ticketCount == 3 && !ticket.MayMix) ||
                group.Select(m => m.Team).Distinct().Count() != 1 ||
                group.Count() != (ticket.IsDuo ? 2 : 1) ||
                !group.Any(m => m.AccountId == ticket.FirstAccountId) ||
                (ticket.SecondAccountId is Guid second &&
                    (second == ticket.FirstAccountId || !group.Any(m => m.AccountId == second))))
                throw new ArgumentException("Ready roster does not match the reserved tickets.", nameof(reservedTickets));
        }

        return new RankedReadyCheck(candidateId, reservationId, serverId, fence, utcNow,
            utcNow + readyWindow, ticketCount == 3,
            members.Select(m => new Seat(m, tickets[m.TicketId].EnqueuedAt)).ToArray());
    }

    // Rebuild a committed Ready check for a future durable queue adapter. Reuse
    // the same transition rules as live commands; never trust a stored ready
    // count, a new ticket snapshot, or an expired row as an allocator proof.
    // The adapter must supply one atomic read of the frozen reservation and
    // ordered journal, and use CAS before applying the next transition.
    internal static RankedReadyCheck RestoreCommitted(Guid candidateId, Guid reservationId, Guid serverId,
        long fence, RankedLineup frozenLineup, IReadOnlyList<RankedQueueTicket> frozenTickets,
        DateTimeOffset opened, DateTimeOffset deadline, bool mixedApproved,
        IReadOnlyList<RankedCommittedReadyAnswer> orderedAnswers, DateTimeOffset? expiredAt,
        int persistedRevision, RankedReadyStatus persistedStatus)
    {
        ArgumentNullException.ThrowIfNull(orderedAnswers);
        if (deadline.Offset != TimeSpan.Zero || deadline <= opened || orderedAnswers.Count > 4 ||
            persistedRevision != orderedAnswers.Count + (expiredAt.HasValue ? 1 : 0))
            throw new InvalidOperationException("Invalid committed Ready journal metadata.");

        var check = Open(candidateId, reservationId, serverId, fence, frozenLineup, frozenTickets,
            opened, deadline - opened, mixedApproved);
        foreach (var answer in orderedAnswers)
        {
            if (answer.Revision != check.Revision + 1)
                throw new InvalidOperationException("Non-contiguous committed Ready answer.");
            check = check.Respond(reservationId, fence, check.Revision, answer.AccountId,
                answer.TicketId, answer.ReceiptId, answer.Decision, answer.AnsweredAt);
            if (check.Revision != answer.Revision)
                throw new InvalidOperationException("Duplicate answer in committed Ready journal.");
        }

        if (expiredAt is DateTimeOffset expiry)
        {
            check = check.ExpireBeforeAllocation(reservationId, fence, check.Revision, expiry);
            if (check.Status != RankedReadyStatus.Expired)
                throw new InvalidOperationException("Invalid committed Ready expiry.");
        }
        if (check.Revision != persistedRevision || check.Status != persistedStatus)
            throw new InvalidOperationException("Committed Ready status does not match the journal.");
        return check;
    }

    public RankedReadyCheck Respond(Guid reservationId, long fence, int expectedRevision,
        Guid accountId, Guid ticketId, Guid receiptId, RankedReadyDecision decision, DateTimeOffset utcNow)
    {
        CheckFence(reservationId, fence, utcNow);
        int index = Array.FindIndex(_seats, s => s.Member.AccountId == accountId && s.Member.TicketId == ticketId);
        if (index < 0 || receiptId == Guid.Empty ||
            decision is not (RankedReadyDecision.Ready or RankedReadyDecision.Decline))
            throw new ArgumentException("Response does not match the reserved seat.");

        // Safe replay of the exact prior response after a lost reply. It cannot
        // change another seat or turn an expired check into an allocator candidate.
        if (_answers[index] is { } prior)
        {
            if (prior.ReceiptId == receiptId && prior.Decision == decision) return this;
            throw new InvalidOperationException("Seat already answered.");
        }

        CheckRevision(expectedRevision);
        if (Status != RankedReadyStatus.Pending || utcNow >= Deadline ||
            _answers.Any(a => a?.ReceiptId == receiptId))
            throw new InvalidOperationException("Ready check is closed or receipt already used.");

        var next = (Answer?[])_answers.Clone();
        next[index] = new Answer(receiptId, decision, utcNow);
        var status = decision == RankedReadyDecision.Decline ? RankedReadyStatus.Declined :
            next.All(a => a?.Decision == RankedReadyDecision.Ready) ? RankedReadyStatus.AllReady :
            RankedReadyStatus.Pending;
        return new RankedReadyCheck(this, next, status, utcNow);
    }

    // Only before allocator handoff. After handoff use its durable return protocol;
    // a timeout here is not evidence that an allocation or match never started.
    public RankedReadyCheck ExpireBeforeAllocation(Guid reservationId, long fence, int expectedRevision,
        DateTimeOffset utcNow)
    {
        CheckFence(reservationId, fence, utcNow);
        CheckRevision(expectedRevision);
        if (Status is RankedReadyStatus.Declined or RankedReadyStatus.Expired || utcNow < Deadline)
            return this;
        return new RankedReadyCheck(this, _answers, RankedReadyStatus.Expired, utcNow);
    }

    public RankedReadyCandidate? ToAllocatorCandidate(Guid reservationId, long fence, int expectedRevision,
        DateTimeOffset utcNow)
    {
        var candidate = ToAllocatorReplayCandidate(reservationId, fence, expectedRevision, utcNow);
        return utcNow >= Deadline ? null : candidate;
    }

    // An identical allocation retry needs the frozen four answers after the
    // deadline to recover its original MatchId. The allocator first compares
    // the durable fingerprint, then refuses a new allocation after expiry.
    internal RankedReadyCandidate? ToAllocatorReplayCandidate(Guid reservationId, long fence,
        int expectedRevision, DateTimeOffset utcNow)
    {
        CheckFence(reservationId, fence, utcNow);
        CheckRevision(expectedRevision);
        if (Status != RankedReadyStatus.AllReady) return null;
        var roster = _seats.Select((s, i) => new RankedReadyMember(s.Member.AccountId, s.Member.TicketId,
            _answers[i]!.ReceiptId, s.Member.Team, _answers[i]!.At)).ToArray();
        return new RankedReadyCandidate(_candidateId, ReservationId, _serverId, _opened, Deadline,
            _mixedApproved, Array.AsReadOnly(roster));
    }

    // An intact ticket returns automatically only when every member was Ready.
    // The adapter must release all claims and persist queue returns once per reservation;
    // this projection never silently creates a new Solo from a broken-up Duo.
    public IReadOnlyList<(Guid TicketId, DateTimeOffset OriginalEnqueuedAt)> ReadyTicketsToReturn()
    {
        if (Status is not (RankedReadyStatus.Declined or RankedReadyStatus.Expired))
            return Array.Empty<(Guid, DateTimeOffset)>();
        return _seats.Select((seat, i) => (seat, ready: _answers[i]?.Decision == RankedReadyDecision.Ready))
            .GroupBy(s => s.seat.Member.TicketId)
            .Where(g => g.All(s => s.ready))
            .Select(g => (g.Key, g.First().seat.EnqueuedAt))
            .OrderBy(t => t.EnqueuedAt).ThenBy(t => t.Key).ToArray();
    }

    private void CheckFence(Guid reservationId, long fence, DateTimeOffset now)
    {
        if (reservationId != ReservationId || fence != Fence || now.Offset != TimeSpan.Zero || now < _updatedAt)
            throw new InvalidOperationException("Stale reservation or non-monotonic server time.");
    }

    private void CheckRevision(int expectedRevision)
    {
        if (expectedRevision != Revision) throw new InvalidOperationException("Stale ready-check revision.");
    }
}
