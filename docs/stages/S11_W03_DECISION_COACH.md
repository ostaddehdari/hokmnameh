# S11-W03 — Finished-match Coach

## S11-W03-T01 — On-demand asynchronous report

The existing opt-in report route admits a Free or online Practice match only
after replay and original-seat checks. No gameplay request dispatches or runs
an evaluation. A durable job is deduplicated by match, seat and model. The
worker keeps the existing lease checks and runs its sampled model under a
90-second cancellation budget. Timed-out evaluation resolves unavailable
while the lease is current. Job and result retention is seven days from the
terminal event.

On a fresh terminal snapshot, Unity displays a button. Clicking it requests
the report by POST, then reads pending status by GET at gradually increasing
intervals. Each attempt performs at most ten follow-up reads. An explicit
second attempt is allowed after a cool-down. After acknowledgement the
subsequent operation reads the existing job. The client works with baseline,
paired and Coach report revisions and shows a clear unavailable state when
the deployment does not enable the feature.

## S11-W03-T02 — Private learning summary

Choose `Hokm:DecisionReports:Enabled=true` and
`Hokm:DecisionReports:ApprovedRevision=classic-seat-coach-report-v3` on an
approved deployment with migrations 027–029. This is a distinct model
descriptor and shares the prior route, original-seat ACL and finalized cursor
fence. Older versions omit all Coach fields.

Coach v3 adds only `quality.coach`, containing:

| Field | Meaning |
| --- | --- |
| `selectedValue` | The member's own observed card or trump selection. |
| `modelBestValue` | The best-scoring option from the same member's validated legal choices. |
| `tip` | 1 only legal card, 2 lead, 3 follow suit, 4 void in led suit, 5 choose trump. |

The bilingual panel shows counts for observed, sampled and scored decisions,
navigable choice summaries, the card or suit when available, and relevant
training tips. It separates the round horizon for cards from the match
horizon for trump. A 95% sampling interval accompanies the chosen estimate.
With paired evidence the best-minus-chosen interval is displayed separately.
A lower bound of zero with a positive estimate is described as inconclusive.
With at least four comparable scored decisions of one kind in the match,
the panel compares early and later mean gaps. It does not infer a rating or a
longitudinal learning trend from the sample.

Persian UI uses the repository's shaped atlas. Regenerate with
`python3 tools/generate-match-status-atlas.py --font <NotoSansArabic-Regular.ttf> --atlas decision-coach`.
Only bitmap labels and crop coordinates ship. No new runtime font dependency.

## S11-W03-T03 — Scope and privacy

The request has no seat, report payload, card identifiers or cursor supplied
by the client. The server binds the original seat and exact terminal cursor;
the model only sees the actor's ex-ante observations and synthetic alternatives.
Coach v3 serializes two validated own choices per sampled decision. It carries
no hand arrays, opponent cards, deck, shuffle proof or RNG seed. Opt-in report
access is separate from room commands, snapshots, and bot inputs.

Unity checks the same room generation, identity, terminal cursor and seat
throughout the request and rechecks before presentation. The transport permits
HTTPS or the existing loopback development URL, rejects redirects, and caps
the response at 40 KiB before decoding. A room or bearer change drops private
state. Closing the panel invalidates its request ticket. A ready payload stays
in memory for its exact matching scope until expiry or reset. No report is
written to preferences, network telemetry or logs.

Coverage is sampled and model estimates are not calibrated player probabilities.
The code and atlas were prepared without running acceptance, Unity device or
load tests. No deployment or feature activation was initiated.
