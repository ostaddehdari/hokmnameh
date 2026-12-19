# S12-W05 — Ranked acceptance, integrity review and local load

| Task | Code |
|---|---|
| S12-W05-T01 | 25 numbered deterministic acceptance cases against the real queue admission, candidate and quality policies, Ready journal, allocator roster validation and quarter/league policy. |
| S12-W05-T02 | Four local policy profiles with 2,500 synthetic queue submissions each. The profile drives authoritative in-memory policy code before a separate serialized commit fixture. An interrupted pre-save operation can retry the same tickets, a lost reply recovers the original allocation, and a distinct competing reservation cannot claim an active account again. |
| S12-W05-T03 | Bounded review signals from finalized adjudication and authenticated explicit Ready decline receipts. A case records only a review request, allows the subject to appeal, and requires a distinct authorized reviewer to resolve that appeal. |
| S12-W05-T04 | Aggregate admission and placement p95, process CPU time, admitted and refused attempts, unmatched tickets, same-type and mixed allocations, requeues, injected fault counts and refused duplicate claims. |

## Acceptance cases

The numbered local cases exercise these model boundaries.

| IDs | Coverage |
|---|---|
| MM01–MM03 | Four Solo, two intact Duo, and same-type priority. |
| MM04–MM07 | Missing Mixed policy, minimum wait, mutual consent, and an approved Mixed roster. |
| MM08–MM11 | Quality denial, duplicate account, stable cost ordering, region and independent RTT gating. |
| MM12–MM14 | Independent invite acceptance, stale party binding, and both members' Mixed consent. |
| MM15–MM17 | Bot and foreign account denial, session/reputation/suspension/skill and existing participation. |
| MM18–MM23 | Three Ready denied, four seat-bound Ready receipts, deadline and replay lookup, intact requeue, restored Ready journal, fence and exact retry. |
| MM24–MM25 | UTC quarter rollover and six league thresholds, and the no-commercial-input admission contract. |

Review coverage checks that duplicate receipts fail closed, only authorized
subjects can read the redacted case, and the first reviewer cannot decide an
appeal. The review thresholds and the benchmark profiles are caller inputs.
The numbers in the fixtures do not establish a live Ranked policy or a
calibrated detection rule.

## Review integration boundary

The evaluator accepts one subject at a time and a bounded time window. A
trusted adapter must fetch complete finalized ranked records and committed
Ready journals for that window. A receipt includes a durable adjudication ID
or an authenticated explicit decline receipt. Expiry, connection loss, bots,
IP addresses, and machine fingerprints are not inputs. High repeat pairing,
a concentration of wins against the same opponents, or repeated explicit
declines can open a staff review and do not establish intent or modify rating,
queue eligibility or rewards.

The future case store must authenticate the subject, authorize reviewers,
enforce revision compare-and-swap and apply its approved access/retention
rules. The subject projection contains only categories and status. Opponent
identities and evidence pointers belong to restricted reviewer context. An
independent reviewer can assess an appeal without issuing an automatic penalty.

## Explicit invocation

The console runner uses `--s12-mm01` for the acceptance matrix and
`--s12-mm01-load` for the synthetic profile. The latter holds no real account,
network, database, or service connection. Its fixed profile includes a
two-minute cancellation budget and at most eight concurrent local windows.
It reports exact request counts and local elapsed times. PostgreSQL wait is
reported as unavailable. Production load, continuous network conditions,
release SLA, database crash and idempotency, live moderation case storage and
actual policy approval still require separate acceptance. No acceptance or
load execution was initiated in this work.

## Queue timing and fairness simulation (S07-W01-T03)

`dotnet run --project backend/tests/Hokmnameh.SmokeTests -- --s07-ranked-simulation`
emits one JSON record per provisional policy. Simulated requests arrive at
fixed times within a 120-second window. The virtual clock advances to
arrivals, Mixed wait boundaries and the closing horizon. On each scan, the
regional candidate bucket and the Ranked quality evaluator select from the
waiting tickets. A selection removes its tickets for the remainder of that
window.

The report includes the three possible pairings of four Solo tickets, two
intact Duos, and a Duo against two Solos with independent consent and wait
conditions on each ticket. Separate windows cover same-type priority and
rejection on RTT or estimated win balance. Rejection counts describe
candidate evaluations across scans. A candidate that exceeds both limits
contributes to both counts. Per-ticket waits cover successful selections.
Unmatched tickets appear in a separate count at the horizon.

RTT and skill values come from the synthetic inputs. The win statistic is
the quality model's upper bound for the more favored side. Reported p95
values summarize simulated ticket wait, each selected lineup's worst RTT,
and the favored-side model estimate. The four policies provide comparison
data for approval and calibration. The simulation uses process-local
fixtures and requires no account, game service, network or database.
