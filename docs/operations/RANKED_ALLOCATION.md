# S04-W05 — Internal ranked allocation handoff

The MM-01 allocator prepares an immutable ranked session assignment in PostgreSQL.
It is a server-to-server integration component, not an exposed client API and not a running ranked room.

## Integration contract

- Register `builder.Services.AddRankedSessionAllocator()` in the API composition root. The registered server IDs are configured under `Hokm:Ranked:RegisteredServerIds` as a list of UUIDs. An empty list rejects all new allocations. Registration is lazy and opens no database connection at startup.
- A future trusted matchmaking adapter restores a `RankedReadyCheck` from the committed frozen reservation and ordered authenticated answer journal. It must verify party membership/version, eligibility, reservation/fencing and network/fairness rules. `Allocate` takes that check, its reservation, fence and expected revision and derives the candidate at server time; an arbitrary `RankedReadyCandidate` is not an allocator entry point. Never bind these internal types to request JSON or accept client-supplied proof/Ready flags.
- All four active account IDs and Ready receipt IDs must be distinct. Each queue ticket has at most two players, and Duo teammates occupy the same team. Mixed ticket composition is permitted only with policy approval from the matchmaking adapter. Each team contains exactly two players, assigned deterministically to seats 0/2 or 1/3. All Ready times must be inside the frozen Ready window; new allocations must be within that window.
- `Allocate` uses PostgreSQL transaction locks, candidate and reservation uniqueness, and unique active player claims. Repeating an identical frozen candidate returns the original MatchId and current allocation status; changed candidates fail closed. Separate candidates cannot hold the same active account.
- An exact retry after the Ready deadline can only recover the existing allocation and MatchId. The allocator validates the frozen Ready revision/fence first, then checks the durable candidate fingerprint before it considers the deadline for a new allocation.
- `RankedAllocation` is a prepared handoff containing fixed seat IDs, MatchId, registered ServerId, immutable Classic ruleset, round number 1, and mandatory E-04 cut. No bots at creation, coin admission, monetization inputs, rank calculation or RNG seed are included.

## Worker activation (remaining dependency)

The existing public room endpoints remain free/practice. A future ranked worker must lock the corresponding allocation row in a transaction, require `state='prepared'`, validate its own ServerId and current Ready/fencing authority, and persist the recorded match, all four seats and sealed E-04 state together with the transition to `started`. Use the immutable MatchId and round number as E-04 inputs; never re-run the RNG for a durable started round or supply commercial/fairness inputs. Publish the live room only after commit. The worker and matchmaking readiness/queue adapters are not activated by this migration.

## Idempotent failure return

- `RequestQueueReturn` is accepted only before durable match creation and for a definitive allocation failure (not uncertain network loss). It records `return_pending` and the first reason. Player claims are still held, so a retry cannot create two simultaneous assignments.
- `PendingQueueReturns` is bounded, non-consuming discovery after restart. A trusted queue worker uses the reservation UUID as a deduplication key and restores original tickets and wait history atomically; Duo must stay intact.
- Only after durable queue acknowledgement may `ConfirmQueueReturn` update to `returned` and release the four active claims, in the same PostgreSQL transaction. The same acknowledgement receipt is safe to retry. A repeated candidate is never assigned a new MatchId.
- Started-match completion/release, queue persistence, authenticated Ready receipt verification and live E-04 worker activation remain dependent on S07/S02 and S04 recovery. This slice intentionally does not expose ranked creation, grant rewards, delete matches, or activate a public ranked mode.

### Restoring Ready before allocation

The internal Ready model can reconstruct a reservation from its frozen lineup,
tickets, fence, opening/deadline, ordered committed answers and an optional
pre-allocation expiry. It replays every revision through the same transition
rules as live Ready, fails closed if the journal does not match its stored
status or revision, and does not grant allocation after the deadline.
Store and load these inputs atomically in the future queue adapter. A live
queue, CAS persistence, post-handoff recovery, and ranked activation are
not provided by this restore method. No new migration or endpoint is required.

### Bounded candidate bucket pages (S07-W05-T01)

A trusted queue adapter can pass an oldest-first page of at most 20 tickets
to the internal candidate builder with an explicit region and inclusive
skill bucket window. Every ticket must match the window; mixed-region,
out-of-window or oversized pages are rejected, not truncated or widened.
The existing candidate selector still requires separate network and skill
quality evaluation and explicit policy/consent before considering Mixed.
No values for regions, bucket definitions, widening, wait, or quality are
chosen here. Durable queue queries, policy publication and public rank remain
inactive. The selection result is only a proposal, not a held reservation.

### Pending return scan ordering

The internal return scan reads the oldest unlocked pending allocations
first, with candidate ID as the tie-breaker, and preserves that order in
the returned batch. A concurrent allocator or return acknowledgement
holding one row does not block the rest of the scan. Skipped rows stay
pending. The scan does not deliver, acknowledge, release claims or lease
a return; callers still require the existing durable, exact-retry receipt
after restoring original tickets. No public Ranked queue is enabled.

### Revalidate a restored allocation (S04-W05-T01/T04)

Before replaying a stored allocation to the caller, the allocator checks
the four fixed seat positions, distinct human-account and Ready-receipt
identifiers, and Ready timestamps strictly before the stored deadline.
Each queue ticket must be one Solo or an intact two-seat Duo on the
same parity team. A corrupted or incomplete durable handoff is rejected
instead of being returned to a worker.

This does not prove a live Ready session, approve Mixed, start E-04,
or add a Ranked route. A future worker still needs trusted committed
queue authority and ranked-capable persistence and recovery.
