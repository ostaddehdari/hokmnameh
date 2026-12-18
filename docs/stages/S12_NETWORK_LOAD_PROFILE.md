# S12-W02-T01 — actual isolated network load profile

CI creates unique synthetic identities (100, 500, 1000, 4000) and four-seat Free rooms through the actual local Kestrel API and a disposable PostgreSQL service. Each identity binds a different actual Linux loopback source IP; the production rate-limit code is unchanged and forwarded headers are not spoofed. HTTP requests have bounded concurrency 64 and every initial read and cursor resume occurs on a fresh TCP connection. Validate correct original seat and monotone cursor, never log private hands, identities or credentials.

Per tier report: setup and measured wall time, read and resume p95, reconnect fraction, measured API CPU seconds/average cores and resident memory, observed PostgreSQL connection and active counts (pool capped at 32), response bytes and cumulative runner seconds. These resource measurements are cost proxies; actual billing and multi-host latency are not inferred. The single runner is not a 4000 simultaneous WebSocket or distributed-user certification. No real purchase or live service is used.

Rollback: revert the CI job and script; no database migration or production data change.
