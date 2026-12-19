# S08-W05 — Royal piece award ledger (code-first continuation)

**Status:** inactive implementation; acceptance, integration and operations verification are pending. No route, background worker, public reward, ranked activation or production deployment is added.

## Transaction contract

The existing RoyalLegacyAwards planner remains the source of eligibility and deterministic piece order. The new internal RoyalAwardLedger is a PostgreSQL transaction adapter for that planner. An authorized future adjudication consumer must provide one committed final ranked result, the approved version of its participation policy, the player's exact persisted MatchStarted Focus, and the already-published immutable collection revision. It must not derive these from a client, a mutable current Focus, or an unadjudicated end-of-match notification. The database additionally verifies the saved ranked match's terminal facts, four seat roster and teams.

- The match row is locked first, then the account row. The account lock serializes concurrent wins for a player across matches, compensations and future claims.
- Final result ID and the fingerprint of ordered authoritative seat facts and participation-policy revision are bound to the match. Contradicted evidence cannot append another receipt.
- The award key is (match_id, account_id). The active logical piece key is (account_id, collection_id, collection_revision, piece_id); a piece identifier is scoped to the immutable published revision, not guessed across revisions.
- Award, active ownership, versioned progress and an outbox receipt are committed together. The database enforces both unique keys; a conflicting insert rolls back the entire transaction.
- Exact retries use the original receipt and never pick another piece. Award/ownership/compensation/outbox disagreement fails closed; progress count must agree with active ownership.
- No award emits a currency or a cosmetic entitlement. Delivery is a separate internal consumer and has not been enabled.

## Reviewed compensation and appeal

Only a separately authorized decision for the exact original award can compensate it. Supported reasons are voided result, misattributed award and participation overturned. An ordinary later loss is not a reason. The compensation row, inactive ownership marker, adjusted progress and compensating outbox event are one transaction. Original award and piece history are retained; a later valid win can earn a now-missing piece. Each distinct award being corrected needs a unique decision evidence ID. Matching retries preserve the original receipt and cannot reverse twice; the receipt explicitly indicates compensation.

The internal own-account appeal receipt is scoped to the recorded compensation and uses a bounded reason code. It preserves the first submitted appeal and exact retries. It is not an adjudication endpoint, has no user-supplied reviewer identity, and changes no reward or sanction on its own. Reviewer authentication, access controls, notifications and resolution—including the approved rules for an already claimed cosmetic—remain external dependencies.

Future Claim/Entitlement logic must read active ownership under the same account lock, in the transaction that verifies completion. It cannot use an old notification as proof of current completion or acquire a match lock afterwards. No compensation silently deletes history or revokes an unrelated cosmetic.

## Scope and remaining gates

- S08-W05-T01/T03: durable final match/roster and idempotency boundary around the existing ranked planner; no active adjudication consumer yet.
- S08-W05-T02: additive schema 017 and transaction adapter for receipts, ownership, progress, outbox. Not migrated or tested here.
- S08-W05-T04: planner's final-human/winner/participation/leave restrictions are preserved. No approval of the proposed 85% threshold is invented; policy facts must come from the separately approved authoritative adjudicator.
- S08-W05-T05: storage-level compensating event and appeal receipt; moderator authorization, appeal review and post-claim compensation policy remain open.
- Need the persistent publication/Focus and ranked MatchStarted/result pipelines before runtime wiring, plus CI, transaction/concurrency, crash/outbox, review and acceptance tests. No manual or automated test command was executed in this code-first continuation; migration activation/rollback and deployment are deferred.
