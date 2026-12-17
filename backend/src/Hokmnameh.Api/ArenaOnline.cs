using Microsoft.Extensions.Hosting;
using System.Security.Cryptography;
using Hokmnameh.Core.Arena;

namespace Hokmnameh.Api;

internal sealed record ArenaQueueStatus(
    string State, ArenaCohort Cohort, string? ExperimentRevision, Guid? RoundId = null, int? RemainingMs = null);

internal enum ArenaComplaintStatus { Missing, NotFinished, NotEligible, Invalid, Recorded, Replayed }

// One process owns the entire closed experiment. No room, matchmaking, rating,
// wallet or ranked result service can see these tickets or rounds.
internal sealed class ArenaOnline(TimeProvider clock, ArenaRollout rollout, ArenaBalanceMetrics balance)
    : BackgroundService
{
    private const int SeatCount = 4;
    private const int DeckSize = 52;
    private const int MaxWaiting = 120;
    private const int MaxRounds = 128;
    private const int QueueLifetimeMs = 120_000;
    private const int FinishedLifetimeMs = 300_000;

    private sealed record Ticket(Guid Account, ArenaAdmission Admission, bool FeedbackOptIn, long ExpiresAtMs);

    private sealed class SeatObservation
    {
        internal readonly HashSet<ArenaActionKind> Opportunities = [];
        internal readonly HashSet<ArenaActionKind> Selections = [];
        internal readonly HashSet<ArenaActionKind> Complaints = [];
    }

    private sealed class Session(ArenaRound round, Ticket[] roster)
    {
        internal readonly ArenaRound Round = round;
        internal readonly Guid[] Accounts = roster.Select(ticket => ticket.Account).ToArray();
        internal readonly ArenaAdmission Admission = roster[0].Admission;
        internal readonly SeatObservation[]? Observations = roster.All(ticket => ticket.FeedbackOptIn)
            ? [new(), new(), new(), new()] : null;
        internal long? FinishedAtMs;
        internal bool Reported;
    }

    private readonly long _startedAt = clock.GetTimestamp();
    private readonly object _sync = new();
    private readonly List<Ticket> _waiting = [];
    private readonly Dictionary<Guid, Session> _rounds = [];
    private readonly Dictionary<Guid, Session> _latestByAccount = [];

    internal ArenaQueueStatus Join(Guid account, bool feedbackOptIn)
    {
        lock (_sync)
        {
            long nowMs = NowMs();
            Refresh(nowMs);
            if (_latestByAccount.TryGetValue(account, out var current) && current.FinishedAtMs is null)
                return Project(current);

            var admission = rollout.GetAdmission(account);
            if (admission.Cohort != ArenaCohort.Treatment)
                return Project(admission);
            if (!rollout.IsCurrent(admission)) return Project(rollout.GetAdmission(account));

            int index = _waiting.FindIndex(ticket => ticket.Account == account);
            if (index >= 0 && _waiting[index].Admission == admission)
                _waiting[index] = _waiting[index] with { FeedbackOptIn = feedbackOptIn };
            else
            {
                if (index >= 0) _waiting.RemoveAt(index);
                if (_waiting.Count >= MaxWaiting)
                    return new("full", admission.Cohort, admission.Revision);
                _waiting.Add(new(account, admission, feedbackOptIn, nowMs + QueueLifetimeMs));
            }

            Allocate(nowMs);
            return Project(account, nowMs);
        }
    }

    internal ArenaQueueStatus Status(Guid account)
    {
        lock (_sync)
        {
            long nowMs = NowMs();
            Refresh(nowMs);
            Allocate(nowMs);
            return Project(account, nowMs);
        }
    }

    internal ArenaQueueStatus Leave(Guid account)
    {
        lock (_sync)
        {
            long nowMs = NowMs();
            Refresh(nowMs);
            _waiting.RemoveAll(ticket => ticket.Account == account);
            Allocate(nowMs);
            return Project(account, nowMs);
        }
    }

    internal ArenaSeatSnapshot? Snapshot(Guid account, Guid roundId)
    {
        lock (_sync)
        {
            if (!TryFind(account, roundId, out var session, out int seat)) return null;
            long nowMs = NowMs();
            return Advance(session, nowMs) ? session.Round.Snapshot(seat, nowMs) : null;
        }
    }

    internal ArenaActionResult? Submit(Guid account, Guid roundId, Guid actionId, int expectedRevision,
        ArenaActionKind kind, int value)
    {
        lock (_sync)
        {
            if (!TryFind(account, roundId, out var session, out int seat)) return null;
            long nowMs = NowMs();
            if (!Advance(session, nowMs)) return null;
            var result = session.Round.Submit(seat, actionId, expectedRevision, kind, value, nowMs);
            if (result.Status == ArenaActionStatus.Accepted)
            {
                if (session.Observations is { } observations && ArenaBalanceMetrics.IsPower(kind))
                {
                    observations[seat].Opportunities.Add(kind);
                    observations[seat].Selections.Add(kind);
                }
                ObserveTransition(session, nowMs);
            }
            return result;
        }
    }

    internal ArenaComplaintStatus Complain(Guid account, Guid roundId, ArenaActionKind power)
    {
        lock (_sync)
        {
            if (!TryFind(account, roundId, out var session, out int seat) || !Advance(session, NowMs()))
                return ArenaComplaintStatus.Missing;
            if (!ArenaBalanceMetrics.IsPower(power)) return ArenaComplaintStatus.Invalid;
            if (session.FinishedAtMs is null) return ArenaComplaintStatus.NotFinished;
            if (!session.Reported || session.Observations is not { } observations ||
                !observations.Any(observation => observation.Selections.Contains(power)))
                return ArenaComplaintStatus.NotEligible;

            var receipts = observations[seat].Complaints;
            if (receipts.Contains(power)) return ArenaComplaintStatus.Replayed;
            if (!balance.RecordComplaint(session.Admission.Revision!, power)) return ArenaComplaintStatus.NotEligible;
            receipts.Add(power);
            return ArenaComplaintStatus.Recorded;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var ticks = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        while (await ticks.WaitForNextTickAsync(stoppingToken))
        {
            lock (_sync)
            {
                long nowMs = NowMs();
                Refresh(nowMs);
                Allocate(nowMs);
            }
        }
    }

    private long NowMs() => (long)clock.GetElapsedTime(_startedAt).TotalMilliseconds;

    private void Refresh(long nowMs)
    {
        _waiting.RemoveAll(ticket => ticket.ExpiresAtMs <= nowMs || !rollout.IsCurrent(ticket.Admission));

        foreach (var (roundId, session) in _rounds)
        {
            if (Advance(session, nowMs)) continue;
            // Dictionary removal supports removal of the current entry without
            // invalidating a .NET enumerator. A newer membership is never erased.
            _rounds.Remove(roundId);
            foreach (Guid account in session.Accounts)
                if (_latestByAccount.GetValueOrDefault(account) == session)
                    _latestByAccount.Remove(account);
        }
    }

    private void Allocate(long nowMs)
    {
        while (_rounds.Count < MaxRounds && _waiting.Count >= SeatCount)
        {
            var admission = _waiting[0].Admission;
            var roster = _waiting.Where(ticket => ticket.Admission == admission).Take(SeatCount).ToArray();
            if (!rollout.IsCurrent(admission))
            {
                _waiting.RemoveAll(ticket => ticket.Admission == admission);
                continue;
            }
            if (roster.Length < SeatCount) return;

            int[] deck = Enumerable.Range(0, DeckSize).ToArray();
            for (int tail = deck.Length - 1; tail > 0; tail--)
            {
                int other = RandomNumberGenerator.GetInt32(tail + 1);
                (deck[tail], deck[other]) = (deck[other], deck[tail]);
            }

            Guid id = Guid.NewGuid();
            if (!ArenaRound.TryCreatePractice(ArenaRound.RulesetId, true, id,
                    RandomNumberGenerator.GetInt32(SeatCount), deck, nowMs, out var round) || round is null)
                return;
            var session = new Session(round, roster);
            bool committed = rollout.TryCommitAdmission(admission, () =>
            {
                _rounds.Add(id, session);
                foreach (var ticket in roster)
                {
                    _waiting.Remove(ticket);
                    _latestByAccount[ticket.Account] = session;
                }
            });
            if (!committed)
            {
                _waiting.RemoveAll(ticket => ticket.Admission == admission);
                continue;
            }
            ObserveTransition(session, nowMs);
        }
    }

    private ArenaQueueStatus Project(Guid account, long nowMs)
    {
        var ticket = _waiting.Find(candidate => candidate.Account == account);
        if (ticket is not null && rollout.IsCurrent(ticket.Admission))
            return new("waiting", ticket.Admission.Cohort, ticket.Admission.Revision,
                RemainingMs: (int)(ticket.ExpiresAtMs - nowMs));
        if (_latestByAccount.TryGetValue(account, out var session)) return Project(session);
        return Project(rollout.GetAdmission(account));
    }

    private static ArenaQueueStatus Project(ArenaAdmission admission) => new(
        admission.Cohort switch
        {
            ArenaCohort.Treatment => "idle",
            ArenaCohort.Control => "control",
            _ => "unavailable"
        }, admission.Cohort, admission.Revision);

    private static ArenaQueueStatus Project(Session session) => new(
        session.FinishedAtMs is null ? "playing" : "finished", session.Admission.Cohort,
        session.Admission.Revision, session.Round.MatchId);

    private bool TryFind(Guid account, Guid roundId, out Session session, out int seat)
    {
        seat = -1;
        if (!_rounds.TryGetValue(roundId, out session!)) return false;
        seat = Array.IndexOf(session.Accounts, account);
        return seat >= 0;
    }

    private bool Advance(Session session, long nowMs)
    {
        // Catch up one authoritative transition at a time. Decision windows and
        // outcomes are independent of client polls, including after a timer pause.
        while (session.Round.Phase != ArenaPhase.Finished && nowMs >= session.Round.TurnDeadlineMs)
        {
            long deadline = session.Round.TurnDeadlineMs;
            session.Round.AdvanceTime(deadline);
            ObserveTransition(session, deadline);
        }
        return session.FinishedAtMs is not long finishedAt || nowMs < finishedAt + FinishedLifetimeMs;
    }

    private void ObserveTransition(Session session, long atMs)
    {
        var round = session.Round;
        if (round.Phase == ArenaPhase.Finished)
        {
            session.FinishedAtMs = atMs;
            if (session.Observations is { } final)
                session.Reported = balance.RecordCompletion(session.Admission.Revision!,
                    final.Select((observation, seat) => new ArenaBalanceSeat(observation.Opportunities,
                        observation.Selections, seat % 2 == round.WinnerTeam)).ToArray());
        }
        else if (session.Observations is { } observations)
        {
            for (int seat = 0; seat < SeatCount; seat++)
                foreach (var power in round.Snapshot(seat, atMs).AvailableActions)
                    if (ArenaBalanceMetrics.IsPower(power)) observations[seat].Opportunities.Add(power);
        }
    }
}
