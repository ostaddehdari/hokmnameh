# S14-W03 — Arena server pilot

## S14-W03-T01 — Arena queue and private round

The Development pilot matches four distinct authenticated accounts in
FIFO order within the current treatment assignment. Joining is free.
The API shuffles the full deck and picks Hakem using a cryptographic RNG.
The shared `ArenaRound` authority runs one unscored round. Seat membership,
command validation, deadlines and the final outcome are server-owned.
Classic and Ranked keep their own routers, policy and match authority.
This pilot has no rating, inventory, XP, progression or prize side effects.

Paths below are relative to `/hokmnameh/api/v1/arena`. Requests use the
existing bearer session. Responses containing seat information use
`Cache-Control: private, no-store`.

| Method and path | Request and response |
| --- | --- |
| `POST /queue` | Submit `{"ruleset":"hokm-arena-v1","balanceOptIn":false}`. Each account can hold one active queue ticket or one running round. |
| `GET /queue` | Read `state`, `cohort`, `roundId`, `remainingMs` and `experimentRevision` where applicable. Use the assigned `roundId` to resume the seat after a disconnect. |
| `DELETE /queue` | Remove a waiting ticket. A running round can finish through its normal deadlines. |
| `GET /rounds/{roundId}` | Read the current revision, phase, countdown, public plays and caller's own hand, legal actions and charges. |
| `POST /rounds/{roundId}/actions` | Send `actionId` (UUID), `expectedRevision`, `kind`, and integer `value`. `200` indicates `accepted` or `replayed`; `409` returns the rejection status and revision for a refresh. |
| `POST /rounds/{roundId}/complaints` | After the round, submit `{"power":"vetoTrump"}` for an eligible observed power. `204` acknowledges original or repeated feedback. |

Action values are `0`–`3` for `chooseTrump`, card `0`–`51` for `playCard`
or `breakSuit`, and `-1` for `delegateTrump`, `vetoTrump`, `transferLead`
or `pass`. If acknowledgment is lost, retry the same UUID and payload.
Refresh the snapshot before issuing a new action after a rejection.
Round routes return `404` for an unknown round or an account without a
seat. The API exposes camel-case action, phase and cohort names.

The Development host keeps queue, round and report state in bounded
process memory. It supports 120 waiting tickets, each valid for two
minutes, and 128 running or recently finished rounds. Finished rounds
remain readable for five minutes. Use one API instance for this pilot.
A process restart clears that state. Unity's local Editor practice remains
available. The HTTP contract above is the entry point for pilot multiplayer.
The tactical timings and charges still use the provisional S14-W01
rules. Public release requires approved rules, seat/privacy and balance
acceptance, and a production session and recovery contract.

## S14-W03-T02 — Cohorts and emergency stop

Configure these settings on an isolated Development instance only.

| Key | Value |
| --- | --- |
| `Hokm__Arena__Enabled` | `true` for pilot admission |
| `Hokm__Arena__KillSwitch` | `false` for admission, `true` to stop it and clear waiting tickets |
| `Hokm__Arena__ExperimentRevision` | 1 to 48 ASCII letters, digits, dots, dashes or underscores |
| `Hokm__Arena__TreatmentPercent` | Integer from 0 to 100 |
| `Hokm__Arena__AssignmentKeyBase64` | Base64 encoding of a random 32-byte secret |

Both flags must allow admission. Missing or invalid configuration closes
the queue. A keyed assignment is stable for the same account, key and
revision. Control accounts continue to use the existing game modes.
Treatment seats are frozen once assigned to a round. To stop admission
without interrupting rounds, update `Hokm:Arena:KillSwitch` via a host
configuration provider that supports reload. Environment variable
changes require a restart and therefore clear in-memory rounds. Use a
new experiment revision when changing the rules or assignment policy
to keep balance samples attributable to one experiment.

## S14-W03-T03 — Balance report

Before joining, `balanceOptIn: true` consents to aggregate reporting for
this Arena round, including structured feedback after it. Play and
assignment are available regardless of consent. Aggregation requires
consent from all four seats and a completed authoritative round.
Counters record legal opportunities, accepted selections and final
wins. Feedback takes a listed power used in the round, with at most one
complaint per power per seat. There is no free-text or card payload.

An authenticated administrator can read
`/hokmnameh/modirhokm/arena-balance?revision=<experimentRevision>` on
the Development host. The report groups the four powers by experiment
revision and suppresses rates and their supporting counts when the
denominator is below 10 seat-rounds. The process can hold up to 32
populated experiment revisions. It contains no player identifiers, round IDs, cards,
network information, deck or seed. Selection rate is the proportion of
seat-rounds with a legal opportunity that used the power. Win rate is
the proportion of those selections whose team won. Complaint rate is
the proportion of exposed, consented seat-rounds submitting feedback.
