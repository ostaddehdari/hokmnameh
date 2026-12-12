# S12-W01 — Fenced match actors, presence and storage bounds

| Task | Implementation |
| --- | --- |
| S12-W01-T01 | Optional room ownership backed by PostgreSQL. A worker claims one match at a time under the match row lock and receives a monotonically increasing epoch. Roster, event and checkpoint writes carry a transaction-local fence. Migration 030 enforces it in PostgreSQL, including rejection of legacy writes to an already fenced match. The local room lock orders commands, the tick pool bounds concurrent work and the separate recovery loop verifies saved replay before serving a replacement. |
| S12-W01-T02 | Optional Valkey worker presence and wake hints. Presence expires after ten seconds; the wake list holds at most 128 match IDs and expires after 20 seconds of inactivity. PostgreSQL revalidates every candidate. A timeout, failover, dropped hint or unavailable Valkey falls back to the PostgreSQL scan. |
| S12-W01-T03 | Separate size-limited Npgsql actor pool, bounded actor count, recovery batches and retention, roster/recovery indexes, and a four-partition operational handoff journal. A bounded worker sweep prunes journal rows older than seven days. The fence watermark, event archive, sealed proof and economy rows are excluded from this purge. |

## Enablement and guarantees

- Default deployment remains single-process. After migration 030, approved
  environments can opt in with `Hokm:MatchActors:Enabled=true`. The defaults
  for `MaxRooms`, `TickConcurrency` and `PoolSize` are 256, 4 and 24. The actor
  pool is separate from the API's ordinary auth/profile/report pools. The
  PostgreSQL connection and protected existing audit key are required.
- PostgreSQL's clock determines a 60-second lease, renewed every 15 seconds
  while the owner is active. Local serving stops conservatively after 45
  seconds without successful renewal. Fenced writes still need a valid exact
  match/worker/epoch under the PostgreSQL transaction lock. A stale actor
  cannot reclaim its own in-memory state by merely opening a new connection.
  A failed actor is detached and its WebSockets aborted. Bounded replacement
  work considers up to 12 recent checkpoints per poll within a 24-hour
  recovery window. The exact event sequence, roster and protected proof are
  verified before recovery. Inconsistent saved state is not reconstructed
  and is delayed before a new attempt.
- The fenced mode marks a locally verified finished actor complete and
  retains its read-only view for up to two minutes. Existing historical
  terminal replays need no backfill to make this code safe. If loaded by a
  recovery scan, the existing replay admission rejects them.
- Optional `Hokm:MatchActors:Valkey` settings are `Enabled`, `Host`, `Port`,
  `Namespace`, `Tls`, and optional approved ACL credentials supplied as
  secrets. TLS and normal server certificate validation are the default.
  Configure a private Redis/Valkey listener and a restricted key ACL only.
  A worker emits no authentication token, hand, seed, transcript or action
  payload to Valkey. Valkey failure never extends or grants a lease.
- Production cross-process HTTP/WS owner routing and split host deployment
  are still required. Sticky ingress has to re-resolve ownership after a
  worker failure before an online client can resume on its replacement.
  The guarded execution and recovery code are usable in the current host,
  with no externally advertised worker RPC or production deployment.
- Rollback to an old binary cannot safely resume writing rooms once they
  have a fence. The database deliberately rejects those writes. Let active
  fenced rooms drain as part of an approved rollback and keep the durable
  fence policy and event archive intact. Do not remove fence rows to bypass
  ownership or to make the older host writable.
- Event-table partitioning, long-term durable archive policy, recovery
  routing, contention/failover and production capacity are not established
  by the code. No performance, recovery or deployment command was executed.
