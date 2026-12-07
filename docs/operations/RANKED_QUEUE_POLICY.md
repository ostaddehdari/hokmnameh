# Stage 7: ranked queue and season foundations

- The internal candidate selector takes a bounded snapshot of authenticated queue tickets; it is not an API or a queue store. It checks unique tickets and people, searches same-type matches first, and preserves both Duo players on one team. Four Solo players have three unique two-team partitions.
- The oldest eligible anchor wins within a pass. A caller-provided quality evaluator must accept every candidate; a missing/negative result makes a candidate ineligible. Mixed play is off unless a minimum wait is supplied and all three tickets are eligible for mixing and old enough. No numeric quality or wait defaults are enabled.
- No worker invokes this selector yet. Eligibility attestation, latency/skill estimation, approved quality calibration, reservation fencing, Ready receipts and durable results are separate dependencies. The existing allocation handoff and public room behavior are unchanged.
- The independent season policy resolves quarter keys from Jan/Apr/Jul/Oct UTC boundaries and calculates six-league labels from an explicit versioned threshold set. A reset is a preview using a caller-supplied retention factor and baseline; it cannot grant cups. No thresholds, multiplier or public launch dates are activated by this slice.
- Neither class issues rewards or accounts, processes payment, modifies player ratings, persists a result or adds a schema migration.

## Internal skill-quality adapter

RankedSkillQuality takes four pre-match μ/σ snapshots and returns a versioned logistic comparison over the team mean gap. The bounds are a policy stress envelope obtained from the combined skill uncertainty, not a calibrated confidence interval. There is no fixed Duo synergy bonus. The evaluator rejects missing/invalid snapshots, applies a maximum favored-side bound, and requires a separate network eligibility decision. Under that bound, smaller worst-side probability is preferred within the candidate selector's existing wait/type ordering.

The validated numbers must come from an approved policy and measured data before live use; there are no production defaults. No worker/API is registered. The adapter does not read or modify cups, currencies, purchases, match results or player outcomes. Adjudicated MMR updates, smurf/collusion review, calibration and live quality verification remain separate.
