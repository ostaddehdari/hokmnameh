# S11-W02 — Ex-ante decision quality

| Task | Implementation |
|---|---|
| S11-W02-T01 | Evaluate every legal card against the same 128 conditional worlds. Use the actor's current hand, the public plays up to that decision, and the void and hand-size constraints derived from those plays. Show estimated partnership round-win rate for each option and paired headroom from the action taken to the sample-best action. |
| S11-W02-T02 | Evaluate all four trump suits from the hakem's five initial cards and the public pre-choice scores. Reuse 128 synthetic starting deals and later deck streams for all candidates. Use Classic round scoring and next-hakem rules to estimate partnership match-win rates and paired headroom. |
| S11-W02-T03 | At the action taken, estimate outcome disagreement across synthetic deals under the fixed baseline. Separately change the acting seat's continuation policy or its partner's continuation policy from lowest legal rank to the existing Intermediate seat-local policy. Keep the chosen initial action and other policies fixed for both paired interventions. |

## Worker contract

The durable W01 worker selects the paired model with
`Hokm:DecisionReports:ApprovedRevision=classic-seat-quality-report-v2`. The
original-seat admission, exact finalized replay fence, job lease, retention and
read ACL are shared with the baseline model. Each report samples up to four
card decisions and four trump decisions across the seat's chronology, with
128 synthetic worlds per inspected decision. It lists observed and inspected
counts alongside completed estimates.

Migration 028 registers the separate report version and widens the bounded JSON
receipt for ordinal-only evidence. The existing private GET returns typed
`quality` details alongside each eligible summary. Baseline mode preserves its
original response and model ID. Switching the approved model selects distinct
jobs/results for that version. Reports remain off by default. In-client
rendering and acceptance evidence remain open.

## Interpretation

An option uses a zero-based ordinal scoped to one decision's `BeforeSequence`. Trump ordinals use the four suit IDs in ascending order. Card ordinals use the acting seat's legal cards sorted by card ID. The private report returns the ordinal and the chosen/best flags. It carries no card IDs, opponent hands, synthetic worlds, player identities, final score or actual outcome. A future authorized replay display can resolve its own card ordinals using that seat's legal choices at the same sequence.

Win-rate intervals are nominal 95% Wilson intervals per option. Headroom is the nonnegative matched-world difference between the selected best and the action taken. A simultaneous Hoeffding bound accounts for evaluating multiple alternative actions before selecting the best. For a forced action headroom is exactly zero. The two policy deltas use a simultaneous bound for both signed comparisons. Hidden-deal variation is `2p(1-p)` where `p` is the action-taken win estimate under the unchanged baseline, with the Wilson endpoints transformed over their full interval.

The measures describe different aspects of the simulation and cannot be summed. Conditional allocation and the rollout policy shape the estimates. The uncertainty bounds cover simulation sampling error. They do not measure model bias, identify the true cause of the result, establish player skill or value a real partner. Card and trump reports use different horizons and should be shown separately. Numeric strength/rating, calibrations across players, public display and live hints are outside this implementation.

No test execution or deployment was initiated for this work.
