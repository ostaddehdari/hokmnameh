# S12-W06 — Royal award and claim acceptance source

| Task | Code available for acceptance |
| --- | --- |
| S12-W06-T01 | `RoyalAcceptanceScenarios` implements 30 stable opt-in fixtures, RL-T01–RL-T30. Inputs represent synthetic committed authority receipts and approved content references. The harness composes the actual planners rather than reimplementing their decisions. |
| S12-W06-T02 | `RoyalAwardLedger.ApplyReviewed` is the internal entry point for a future trusted adjudicator. The review gate binds an approved policy revision and review evidence to the exact match, result and account. Repeated-result, early-forfeit and bot-substitution flags are review context. A pending or missing decision defers the award. Explicit clearance still goes through original-human, participation, winner, locked Focus and durable roster checks. |
| S12-W06-T03 | An account-lock fixture starts four concurrent claim requests and checks one entitlement, one claim and one outbox, with separate idempotency bindings. Further fixtures discard an uncommitted settlement, retry a committed result, and simulate reviewed compensation reducing active ownership. |
| S12-W06-T04 | The read-only operator aggregate reports awards, compensations, completed collections, canonical claims and settlement outcomes for a UTC cohort. Typed, identifier-free review and notification evidence can supply separate accuracy, hold and UX rates. |

## Synthetic fixture matrix

| IDs | Inputs and invariants |
| --- | --- |
| RL-T01–T05 | Valid ranked winner, separate winning teammate receipts, loss, Free and other ineligible modes |
| RL-T06–T13 | Pending or void result, original bot, replacement participation, deliberate leave, review hold, exact evidence and original roster |
| RL-T14–T20 | Account and match Focus, cached revisions, pause, exact/conflicting retries, active ownership and immutable publication |
| RL-T21–T25 | Complete/held entitlement, four claims, lost transaction and ack, request/cosmetic conflict, post-compensation pending grant |
| RL-T26–T30 | Season boundary, cosmetic isolation, fiction references, Hall clues/one-time unlock and aggregate health |

Run the in-process fixtures later with `dotnet run --project backend/tests/Hokmnameh.SmokeTests -- --s12-rl01`.
The match inputs use the already adjudicated original roster shared by Solo and
Duo. Queue provenance and actual Rank-to-Royal consumption need an integration
drill. The cases contain no real accounts, level thresholds, seasonal release,
artwork approval, seed, hand or live network dependence. Their contention and
crash model concerns planner composition. PostgreSQL uniqueness, durable outbox
scheduling, failover and reviewer permissions need the disposable integration
rig before acceptance.

## Operator aggregate semantics

The local API executable accepts `--royal-health YYYY-MM-DD YYYY-MM-DD` with
closed UTC days, a start-inclusive/end-exclusive window, and a 31-day window
limit. It reads the existing schema through one bounded, read-only statement.
Cohorts above 10,000 canonical rows or unavailable data produce a fixed error
without reporting partial figures or printing connection details. No HTTP
route, deployment, review worker or new database table is enabled.

Awards and completed collections use their original commit timestamps. Claims
use their canonical outbox enqueue timestamp. Settlements and compensations
are counted for the same cohort only if accepted before the cutoff.
`claimCompletionRate` is settled canonical claims divided by canonical claims.
`awardAccuracy` is confirmed correct among reviewed awards, and
`reviewHoldRate` is held among evaluated claims. The latter two need separately
deduplicated outcomes for exactly the same window. Compensation counts do not
stand in for review accuracy or holds. `notificationAnnoyanceRate` is explicit
negative feedback among consenting respondents, with response coverage reported
against consented deliveries. A missing input or zero denominator remains
unknown. The current reader provides stored counts only and leaves externally
sourced rates unknown. No per-player view, identifiers, histories, thresholds,
automatic sanctions or notification collection are included.

The future reviewer must supply committed immutable evidence through a trusted
authority. The review gate applies no claims, corrections or sanctions by itself
and selects no detection or participation thresholds. Existing correction and
appeal receipts remain separate. Actual authority wiring, thresholds and dispute
routing require approval. No scenario, service, device or deployment was run in
this code-writing pass.
