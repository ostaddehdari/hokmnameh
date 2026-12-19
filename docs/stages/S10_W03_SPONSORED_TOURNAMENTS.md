# S10-W03 — Sponsored tournaments

## Free registration — S10-W03-T01

Migration 026 stores exact tournament/campaign revisions, jurisdiction review
receipts, age and region eligibility attestations, and free seat receipts.
On registration the store locks the published tournament revision first, then
reads and share-locks the phone-verified account, profile level and reputation
score. The policy evaluator uses database time, the locked capacity, and the
latest unexpired attestation from a configured verifier for the same account
and terms revision. An attestor can replace prior eligibility by issuing a
new negative observation. Retrying an older receipt cannot restore eligibility.
No birth date, address, verification document, payment, wallet debit, or ranked
entry fee enters this flow.

The seat insert and guarded capacity increment share a transaction. The database
also enforces one receipt per account and tournament across revisions. An
authenticated active, verified player retrieving their exact existing receipt
can retry when capacity fills, the window closes, or the event is withdrawn.
Only one revision of a tournament ID can be published. Withdrawal preserves the
receipt and prevents new entries. Scheduling tables and authoritative bracket
execution are outside this registration path.

The authenticated directory and registration routes are
`GET /hokmnameh/api/v1/sponsored-tournaments` and
`POST /hokmnameh/api/v1/sponsored-tournaments/{id}/{revision}/registration`.
The directory returns published, unwithdrawn terms and aggregate seat counts.
Successful registration returns `{ status, registrationId, revision }` with
`Registered` or `AlreadyRegistered`. Eligibility failures return a bounded
status, without reviewer evidence or other entrants' identities.

## Management and reporting — S10-W03-T02

The operator adapter is off by default. It requires
`Hokm:SponsoredTournaments:Enabled=true`, PostgreSQL, and three nonempty
disjoint lists of phone-verified account UUIDs in
`Hokm:SponsoredTournaments:OperatorAccounts`, `ReviewerAccounts` and
`AttestorAccounts`. The app snapshots role configuration at startup. Existing
bearer validation attributes each request to a server-resolved account.
Mutations use explicit role checks and recheck the account's active and verified
status through commit. The global OTP settings session alone does not grant
tournament powers.

All operations are under `/hokmnameh/api/v1/operator/sponsorship`.

| Method and suffix | Authorized role | Input |
| --- | --- | --- |
| GET `/me`, `/campaigns`, `/tournaments` | Any configured staff role | No body. Returns role or up to 100 newest aggregate records. |
| PUT `/campaigns/{id}/{revision}` | Operator | Name, UTC start/end, budget in minor units, three-letter currency |
| POST `/campaigns/{id}/{revision}/approval` | Reviewer | No body. Reviewer differs from proposer. |
| PUT `/tournaments/{id}/{revision}` | Operator | Exact campaign revision, name, two-letter jurisdiction, registration and event windows, capacity, minimum level and fair-play credit, allocated budget, optional prize plan digest |
| POST `/tournaments/{id}/{revision}/jurisdiction-review` | Reviewer | Jurisdiction, private external evidence digest, decision, validity deadline |
| POST `/tournaments/{id}/{revision}/publish` | Operator | No body. Requires approved exact campaign and matching independent review. |
| POST `/tournaments/{id}/{revision}/withdraw` | Operator or Reviewer | No body. Stops admission and preserves registration evidence. |
| POST `/tournaments/{id}/{revision}/eligibility` | Attestor | Unique evidence ID, account UUID, jurisdiction, expiry, two explicit eligibility decisions |

Terms at an existing ID/revision cannot be edited. Submit a new draft revision
to change yet-unapproved terms. Only one campaign revision per ID can be approved.
Once an event is published, cancellation uses withdrawal rather than editing
its terms. The campaign row serializes reservations across events. Each event
must fit its approved campaign's window and remaining aggregate allocation.
Reporting counts published events, allocated administrative budget, and
registered seats, including historical withdrawals. These amounts are planning
allocations. No automatic release on withdrawal, accounting payment, billing,
or wallet posting is part of this adapter.

## Independent review and prize fence — S10-W03-T03

A review identifies the exact event revision and its jurisdiction and references
an independently reviewed decision by digest. Approval must cover the date
through the scheduled event end. Product code records that evidence without
determining whether it is legally adequate. Actual jurisdiction evaluation,
verification policy, role assignment and document custody require a separate
owner-approved process. No reviewed event or authority is seeded.

The current publication path admits free, prize-free events only. An event
revision with a prize plan digest is review-only and cannot publish. The
internal future-release preflight checks independent approval, legal decision
digest, exact revision and plan, final adjudicated result digest, closed
disputes and an expiry. It receives authoritative evidence from a future
approved source. There are no routes for result adjudication or award release.
No payments or prize disbursements are coded.

Source implementation only for this batch. The database migration, endpoint
acceptance, concurrency and operator/UI checks have not been executed.
