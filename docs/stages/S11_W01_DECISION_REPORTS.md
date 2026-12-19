# S11-W01 — Post-match decision reports

## S11-W01-T01 — One seat's information at the decision

The established finished-match verifier reconstructs each manual action for
the authenticated player's original seat. It records that seat's hand and
legal choices in memory immediately before its choice, public score and
trump at that point, and the preceding public plays of that round. The chosen
value stays separate. Automatic actions are not attributed to the player and
their cards enter only later public history. Authority replay uses the
existing encrypted proofs. The evaluator has no interface for other private
hands, shuffle secrets, later moves or the real result.

The new replay reader accepts an exact, bounded event cursor from a
consistent room checkpoint of the expected mode. A pending Cut or changed
cursor rejects the request before replay. A round-close row alone does not
establish finality. The coordinator requires the engine to finish the complete
match, the final round to be closed and the terminal event and time to match
the authorized candidate. Existing compatible finished matches may qualify
while their checkpoints and proofs remain available. No migration rewrites
match/game data.

## S11-W01-T02 — Deterministic fixtures

`DecisionGoldenScenarios.Run()` contains 25 named executable scenarios for
legal following and cutting, partner and opponent context, forced play,
synthetic-sampling repeatability, initial trump packets, malformed evidence,
timing, and final replay. The final replay checks the independently captured
own-seat state at each manual action and excludes that seat's automatic
choices. Fixture replay material is synthetic. The probability assertions
check numerical invariants and repeatability without claiming external
calibration. The fixtures were written without running them in this batch.

## S11-W01-T03 — Durable queue and own-report ACL

Migration 027 writes an immutable baseline report model descriptor, a
deduplicated pending job for a match/seat/model, and one result. Queue capacity
is 32 pending jobs total and 2 per owner, checked in the reservation
transaction. The coordinator resolves the seat from the active account and
durable participant/checkpoint records. It rejects ambiguous ownership.
The request and read cannot choose a seat, cursor or model. Admission pins
the proof-verified match cursor under the match's existing write lock.

One worker per enabled host claims jobs atomically using skip-locked leases.
A lease expires in two minutes and another worker can retry at most three
times. A changed, expired or superseded lease cannot persist a report.
Processing verifies finished replay again. The baseline uses at most 2048
events and evenly samples up to eight decisions. It returns counts, model
and kind, the earlier sequence and round, and the numeric chosen/best model
estimates with the chosen interval. No cards, raw information sets, proof
material, private account identifiers or actual winner are returned or
persisted in the result. The result is a model estimate for review, never a
ranking input or live recommendation.

The job and result expire seven days after the terminal event. The read
always enforces that boundary. The enabled worker removes expired jobs in
bounded batches, cascading to results. Disabling the worker also stops
physical pruning. Operators must retain a pruning routine if an enabled
deployment is later shut down for an extended period.

## Gated API contract

Default configuration does not register either route or the worker. An
operator-approved deployment must set `Hokm:DecisionReports:Enabled=true`,
`Hokm:DecisionReports:ApprovedRevision=classic-seat-baseline-report-v1`, the
PostgreSQL connection and the existing audit encryption key.

`POST /hokmnameh/api/v1/rooms/{matchId}/decision-report` uses the caller's
bearer and no payload. It creates or reuses the authorized report. Pending
responds 202; an available terminal job responds 200. Busy admission responds
429. `GET` at the same path reads status (`pending`, `ready`, or
`unavailable`) and the summary when ready. Missing, live, nonmember, invalid
proof and expired scopes are unavailable as 404. Missing or invalid bearer
responds 401. Both routes use the authenticated command limiter and disable
caching. Free and practice are the supported authoritative modes.

Database concurrency, production rollout, model calibration and player-facing
Unity presentation remain separate acceptance work.
