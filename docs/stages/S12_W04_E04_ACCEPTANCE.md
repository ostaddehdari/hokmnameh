# S12-W04 — E-04 acceptance fixtures

| Task | Implementation |
|---|---|
| S12-W04-T01 | Ten process-local gates exercise commit before deal, one accepted cut, normal retry, Hakem-first counter-clockwise delivery, one deck across all cursors, exact wire scope, replay, timeout fallback, skin parity and protected reveal prerequisites. |
| S12-W04-T02 | The C# fixture reads the official E04-TV-001 JSON to compare canonical context, commitment, deck, cut and fallback against the shared rules code. The separate existing Node verifier derives the same vector independently. A fixed set of 2,048 synthetic rounds adds permutation, rotation and coarse first-card/fallback frequency checks. |
| S12-W04-T03 | Authority-only review procedure below distinguishes metadata event-chain integrity, legal replay, disclosure eligibility and incident escalation. |
| S12-W04-T04 | Unity's renderer uses the extracted pure timeline. The fixture drives four clocks at 15/30/60/120 FPS, with and without Skip, and compares each settled seat's commitment, cursor, turn and own hand with the exact authority replay. Reconnect establishes a fresh visual baseline. |

## Repeatable invocation

From the repository root, run the opt-in C# smoke entry with `--s12-e04`
and separately invoke `node docs/verify-e04-decision-v1.mjs`. The CI acceptance job runs both entries. It creates its own local fixtures, does not
invoke a network service or release data, and reports named gates and aggregate
frequency diagnostics. Existing synthetic fixture vector and authority-owned
test material remain in process. Frequency sentinels are regression detectors,
not proof of entropy quality or fairness. The presentation simulation does not
run Unity or exercise actual graphics, network timing or physical devices.

## Metadata-only integrity review

Record one attempt per authoritative allocation, with the ruleset and algorithm
versions, redacted incident reference, committed state-version bounds, trusted
anchor reference, coarse UTC bucket, and closed / interrupted / reconciliation
pending state. Tie retries to the original attempt so repeated reads do not
inflate either count. A queue or intake fault, incomplete event history, proof
read failure, intentional abandonment and a verified closed round remain
separate evidence categories. Do not silently exclude interrupted attempts from
an operational completion metric. Unknown provenance or missing anchor stays
unknown. Require independent evidence and operator review before attributing
cause or changing an account's status.

The event chain validates canonical public metadata against an independently
held anchor. Check persisted sequence, match/round scope, proof version,
expected closure, and authenticated authority identity before consulting
`MatchReplay.VerifyAudit`. A verified prefix does not authorize evidence
disclosure. Check the separate `AuditRevealEligibility` gate using one trusted
revision of the auditor grant, replay/closure status, resume status and open
case status. Never store or forward hands, seeds, nonces, decrypted proofs or
exception text as incident metadata.

A matching commitment and replay show consistency for the observed transcript.
They do not establish which unobserved attempts existed, how entropy was chosen,
or that every attempted round was completed. Monitor interrupted versus closed
allocations with an independently anchored intake and redacted counters.
Escalate missing or contradictory anchors, repeated unresolved interruptions,
or unexplained mismatches to the incident owner. Preserve evidence first,
restrict any proof reads to the approved audit role, and keep account action
separate from statistical signals. Durable independent intake/anchor custody,
server-side aggregation, deployed transport checks, proof retention acceptance,
and four physical device observations are separate required release evidence.

## Executable allocation reconciliation

The internal E04AttemptAudit reconciler accepts three protected, bounded extracts: an independently complete allocation intake, event/replay observations, and independently held metadata anchors. Exact retry duplicates are deduplicated; conflicting duplicates reject the aggregate. Missing observations, interrupted allocations, intake faults, unresolved replay, missing/contradictory anchors and orphan receipts remain distinct. The verified closure numerator is divided by all allocated attempts when independently complete; unknown coverage or zero denominator reports no rate. This lower-bound indicator is **not** proof of fair entropy or intent and never sanctions an account. The output is aggregate-only and all interruption/evidence gaps request operator review. Operators must supply authentic independent intake and anchor custody; the reconciler does not claim production capture or certify external evidence. The E04 synthetic CI entry exercises the adversarial cases.
