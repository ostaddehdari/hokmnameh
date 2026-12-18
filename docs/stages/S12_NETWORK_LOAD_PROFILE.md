# S12-W02-T01 — actual isolated network load profile

CI creates unique synthetic identities (100, 500, 1000, 4000) and four-seat Free rooms through the actual local Kestrel API and a disposable PostgreSQL service. Each identity binds a different actual Linux loopback source IP; the production rate-limit code is unchanged and forwarded headers are not spoofed. HTTP requests have bounded concurrency 64 and every initial read and cursor resume occurs on a fresh TCP connection. Validate correct original seat and monotone cursor, never log private hands, identities or credentials.

Per tier report: setup and measured wall time, read and resume p95, reconnect fraction, measured API CPU seconds/average cores and resident memory, observed PostgreSQL connection and active counts (pool capped at 32), response bytes and cumulative runner seconds. These resource measurements are cost proxies; actual billing and multi-host latency are not inferred. The single runner is not a 4000 simultaneous WebSocket or distributed-user certification. No real purchase or live service is used.

Rollback: revert the CI job and script; no database migration or production data change.

## Observed isolated runner baseline

GitHub Actions 50195022030, job 154801697383; all 12 jobs succeeded (2026-12-18 UTC). 4 logical CPU runner, actual API and PostgreSQL pool capped at 32. Each tier uses 64 request workers, two requests per client and fresh TCP reconnect.

| Distinct clients | Requests | Read p95 ms | Resume p95 ms | Successful reconnect | API CPU s | Peak RSS MiB | Observed DB pool | Active DB peak (sampled) | Cumulative runner s |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
|100|200|76.06|38.89|100/100|0.22|121.22|32|0|0.92|
|500|1000|47.97|39.03|500/500|0.76|143.82|32|2|2.61|
|1000|2000|48.87|31.69|1000/1000|1.13|162.81|32|1|4.88|
|4000|8000|25.52|24.19|4000/4000|2.42|195.13|32|13|14.27|

Sampling counts are observations, not exact maxima of in-flight database use. Later tiers reuse earlier rooms and warm process state, so lower latency in larger tiers does not establish scaling beyond the observed run. The measurement does not certify a 4000 concurrent socket or multi-host SLO.

The follow-up harness reports descriptive within-run bootstrap intervals for p95 (160 resamples) and Wilson interval for reconnect. Requests are correlated through one host; these are descriptive, not cross-environment confidence. Cost proxy: measured cumulative runner seconds / 60 (runner-minute units) and API CPU seconds per 1000 requests; at a hypothetical rate R per minute, the synthetic portion costs R * runner-seconds/60. This excludes build, migration, service overhead and billing rounding. Actual billed cost is not available or fabricated; user authorizes isolated resource-only substitute rather than paid deployment.
