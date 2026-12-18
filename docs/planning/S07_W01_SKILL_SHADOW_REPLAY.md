# S07-W01-T02 — independent skill shadow replay

A deliberately inactive candidate model takes only timestamped independent skill mean/uncertainty seeds and final ranked audit-bound outcomes, plus independent review clearance. No cups, wallet, premium membership, purchase, cosmetic, identity fingerprint or client signal enters the calculation. The persisted terminal reader does not accept legacy missing adjudications. The versioned update parameters are explicit, with no default/active policy. Team's mean change is bounded by the configured step times observed minus predicted outcome; uncertainty retention/floor are provisional candidate parameters. The prediction model is the existing RankedSkillQuality. Replay is deterministic and atomic over each four-player observation, rejects duplicate match/result/review receipts, holds unreviewed, excludes bot/leave/invalid/overlap/missing, and reports exact observed/applied/held/excluded denominators with Brier score only when applied. An unexpected outcome under the configured envelope is not a smurf/collusion finding; existing repeated-opposition/concentrated-wins integrity review remains separate.

The synthetic replay cases exercise symmetry, correctness, invalid parameters, sequencing, duplicate replay and review; the real isolated PostgreSQL terminal fixture reads its stored verified result and excludes actual bot takeover. No ratings or player data are mutated. This is a shadow test mechanism, NOT approved/calibrated production MMR, an official skill writer or evidence of real model accuracy. Real independent review/seed intake, calibration on actual approved ranked outcomes, reviewed parameters and a production activation decision are still required.

## Follow-up chronology / independence fence

Replay now tracks each structurally valid terminal receipt's conservative
start-to-adjudication interval separately from the last applied rating. A held
review, ineligible participation or overlapping sample cannot create a gap
through which a later overlapping cleared match updates skill. The latest
observed end is retained for each account; an exact touching boundary and a
completely disjoint four-player cohort remain eligible. This is a conservative
engineering input-quality exclusion, not proof of actual match overlap or
misconduct and not a sanction. It does not choose a product policy or write MMR.
The batch also rejects any evidence ID reused as both outcome approval and
independent review, even across different matches. Synthetic cases validate
held/bot/overlap, exact boundary, disjoint cohorts and collision rejection;
actual independently cleared seeds/outcomes and calibration remain open.

Equal-start receipts sharing an account now exclude every affected reviewed
observation, independently of GUID or input ordering. Such a tie has no
trusted chronological winner; held or participation-excluded receipts still
retain their own explicit disposition and fence the contradictory observation.
Disjoint cohorts may proceed. This is a conservative input-quality guard in
shadow replay only; no rating writer or policy activation is introduced.

## Follow-up: reproducible shadow calibration identity
The internal shadow report now binds exact finite numerical parameters (IEEE-754 bit patterns and version), the sorted validated initial seed set (including UTC as-of), and the actual applied calibration cohort separately using domain-versioned SHA-256 fingerprints of typed canonical projections. Reordered input or seat lists do not alter the fingerprints; changed parameters under the same label, changes in seeds, outcome changes and different applied subsets can be distinguished. The cohort covers the applied evidence identifiers, terminal audit checksum/sequence, start/adjudication timestamps and outcome, participation policy and team roster, not the predictions. It identifies the actual Brier denominator, not all held/excluded inputs or a complete dataset provenance proof. Digests stay internal, are not anonymization, signatures or authorization, and no new public API or MMR writer is introduced. Synthetic cases validate separation only; real dataset, policy and human review remain outstanding.

## Follow-up: independent evidence identifier role separation
The offline replay refuses a batch in which a match ID or result ID also serves as an outcome approval or independent review ID (including across different matches, held evidence and invalid subjects), or in which match and result identifiers overlap. The existing producer generates a separate result ID. Synthetic tests cover each substitution role, reversed input, held review and malformed subjects. This guards the semantics of supplied independent receipts, not proof of signer identity, authorization, actual approval or real data; a separate trusted adjudication and review intake is still mandatory. No production terminal producer, policy, rating writer or sanctions changed.

## Follow-up: same-denominator candidate comparison
The offline comparison runs two explicitly supplied provisional policies over one snapshot of seeds and adjudicated observations (including a copied seat roster). It returns descriptive Brier scores and candidate-minus-reference delta only if both runs contain the identical nonempty applied evidence cohort and seed fingerprint. Invalid inputs, empty cohorts and policy-dependent exclusion differences return a distinct status and no comparative scores; input order is not a selection rule. This prevents a model that excludes hard observations (including numeric-bound failures) from appearing better merely by comparing different samples. The synthetic regression includes equal policies, changed parameters, empty and mismatched denominators, and invalid input. No threshold, winner, significance test, holdout design, real calibration, deployment, independent adjudication or rating activation is inferred.
