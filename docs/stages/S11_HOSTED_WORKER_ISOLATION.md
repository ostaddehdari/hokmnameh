# S11-W03-T01 — isolated hosted worker

The report endpoint is explicitly enabled only with the approved model revision, existing PostgreSQL and audit material. The report pipeline receives its own bounded Npgsql pool (at most four connections; zero minimum; at most 15 s command timeout). One hosted worker processes one lease at a time on a dedicated background thread; the existing 90 s processing budget and token fence remain. The gameplay pool is unchanged. This bounds contention, not a promise of zero shared CPU/DB contention.

The isolated CI smoke starts real loopback Kestrel, registers the real hosted worker, authenticates synthetic accounts, denies active/foreign/missing-auth reports, enqueues a verified terminal replay, and exercises real durable GameRoom commands while a report lease is running. Reports are owner-only and idempotent. It prints measured baseline/overlap p95 and checks the restored game cursor; it fails on no observed overlap or any turn stalling for five seconds. No production SLA, external service, purchase or deployment is asserted.

Rollback: revert this source change on the integration branch; no database migration or persisted schema change.
