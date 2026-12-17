# S08-W06 — Royal completion, claims and recoverable cosmetics

**Scope:** internal code-first implementation for RL-01. No new public endpoint, user-facing grant, claim button, published Royal collection, equip authorization or background process registration. No deployment or new test run in this work.

## T01 — Completion, entitlement and claim

`RoyalRewardClaims.Complete` reads the complete set of effective owned pieces against the exact immutable published revision. The final piece alone does not grant inventory. A completion and its distinct, immutable cosmetic entitlement are committed together; the entitlement is keyed by account, collection ID and collection revision. An historical completion is not deleted after correction. A separate claim requires effective completion and no review hold.

## T02/T04 — Durable claim, delivery and reconciliation

Migration `018_royal_reward_claims.sql` adds empty tables for completion, entitlement, claim, request receipt, grant outbox, cosmetic inventory and settlement. The internal `RoyalRewardLedger` adapter implements the following transactions:

1. Lock the authorized active account row. Re-read effective ownership using the award ledger from migration 017, the account-scoped review decision, and the exact committed reward receipts. A review reader returning unknown (`null`) fails closed.
2. Record a new completion and entitlement in one transaction. Replay never writes another entitlement.
3. For an entitled request, insert claim, request binding and grant outbox in one transaction. The canonical grant key is the entitlement key, not a device's request UUID. Each account/request UUID is permanently bound to only one grant after acceptance. A distinct retry UUID for an existing grant binds an alias and cannot enqueue another grant; a reused key with a different grant is a conflict.
4. A storage-local consumer rechecks the pending receipt, active ownership and review hold under the account lock. It inserts the exact permanent inventory item only if absent and inserts settlement in the same transaction. A failure before commit rolls back both; a retry after commit returns AlreadySettled. Reusing an already-owned exact cosmetic attaches settlement without duplicating inventory.
5. Operations can read a bounded, deterministic keyset page of pending outbox rows by enqueue order. Sweep using the last row as cursor and wrap after the tail, so a held old request cannot starve later grants. Workers may see the same pending receipt but serialize delivery under the account lock. The outbox remains append-only; settlement is separate.

### Lock ordering and authority

The award adapter obtains the match lock **then** the account lock. The claim adapter obtains only the account lock and must **never** acquire match locks afterward. Its injected review reader uses committed account-scoped hold facts; the hold writers must serialize via the same account row and may not invert the award/correction lock order. Unknown review data holds delivery and does not discard existing receipts. The reader, immutable published content provider and worker must be wired by the future authorized adjudication/content integration; no permissive default exists.

This is storage-local inventory, so no external-service exactly-once promise is implied. A future external inventory consumer would need a durable idempotent receipt at its own boundary. The pending scan is available for an authorized worker/operator integration; no Admin route or scheduled worker is enabled here. Operational and database crash/concurrency acceptance remains outstanding.

## T03 — Cosmetic-only reward ownership

`RoyalCosmeticDefinition` admits a bounded list of appearance-only types and a versioned content/asset reference. The definition must exactly match the reward in the immutable published collection. Inventory uniqueness is account + reward ID + reward revision. There is no expiry, currency posting, transfer, exchange, purchase, advertisement, gameplay attribute or competitive effect in the reward model. Pieces remain awarded only by the separate authoritative Ranked award path. This code neither publishes specific cosmetic assets nor chooses proposed collection sizes or reward balances.

## T05 — Durable lifecycle CAS, audit and notification outbox

`RoyalContentLifecycle` validates a versioned availability transition (active to paused/archived, paused to active/archived; archive terminal). `RoyalContentLifecycleLedger` stores availability in a separate row for the exact immutable collection revision. The approved publication adapter can initialize an already-published definition once, starting paused; replay with the original publication timestamp cannot reset a later pause or archive. Missing availability is unavailable for new Focus. No content row, progress, claim, reward or inventory row is changed by registration or a lifecycle transition.

An internal administrator command locks the availability row, reads global evidence receipts and compares the expected lifecycle version/status. It commits the CAS update, append-only administrator audit, and notification outbox together. The same evidence retry returns the current availability without rewriting later state. Reused or conflicting evidence and stale versions do not mutate content. Notification rows support bounded ordered cursor scans; an authorized notifier must consume each evidence ID idempotently. No external notification is delivered in this pass.

Catalog projection retains historical published revisions and maps paused/archived/missing availability to unavailable for new Focus. A future authorized Focus writer must acquire any existing match/account locks before the lifecycle row, then lock and revalidate the exact availability inside its own transaction. Existing locked match Focus and historical ownership/entitlement/claim remain readable. The publication adapter, content authorization, admin permissions and notifier still need runtime registration and acceptance; none is activated by the migration or these internal methods.

## Remaining integration and evidence

- Adjudicated award outbox listener and completion scheduling; authenticated account claim route, immutable published content and cosmetic definition registry, authoritative review-hold source, approved publication/Focus adapter, administrator permissions and notifier integration.
- Customer-visible Claimable/Pending/Claimed projection, inventory equip authorization, and protected healthy pending/held metrics.
- Compensation UI and policy for rewards already delivered after a corrected result; no silent deletion, revocation or re-grant is performed here.
- Review of exact assets and unresolved RL product parameters.
- Migration/build/DB transaction/concurrency/crash/Unity tests are deferred and not executed in this code-writing pass. No deployment, production rollout or public/reward activation is claimed.
