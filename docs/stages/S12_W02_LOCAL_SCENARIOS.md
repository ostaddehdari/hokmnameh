# S12-W02 — Local load and failure scenarios

| Task | Code |
|---|---|
| S12-W02-T01 | Explicit 100, 500, 1,000 or 4,000 synthetic seats with four seats per real `GameRoom`, bounded execution concurrency, signed seat snapshot serialization, one completed trick per room and a reconnect sample per room. Aggregate JSON includes p95 room command, seat snapshot and reconnect latency, reconnect success, process CPU time and approximate managed retained bytes. |
| S12-W02-T02 | Actual room authority against a disposable in-memory transition store. Simulated write outage leaves the last committed event cursor and checkpoint intact and quarantines the failed actor. A fresh actor rebuilds the exact replay, resumes and commits the original action once. Synthetic proxy transport failure isolates one seat, and immutable wallet and rating receipt retries are verified without mutation. |
| S12-W02-T03 | Defensive local checks of unauthenticated validation, server-bound seat projection and wire field allowlists, refusal of normal commands by a non-member, ordinary duplicate acknowledgement safety and a fixed-window limiter fixture. |

## Scope and invocation

The smoke fixture is opt-in with `--s12-local-scenarios <100|500|1000|4000>`.
It uses synthetic identities, in-process sockets, a fixed gameplay clock and a
two-minute deadline. It does not listen or connect to any endpoint, start
containers, open a database, modify services or send traffic outside the
process. Reports include aggregate measurements only. The measured process CPU
percentage is allowed to exceed 100% because the harness may use multiple cores.
Memory is a before/after managed retention estimate, not a heap ceiling.

A local replay proves the simulated authority contract. PostgreSQL pool
latency, infrastructure cost, deployed role/endpoint authorization, real
proxy reconnect, physical dependency interruption and durable economic
exactly-once behavior still require the approved disposable staging drill.
The report records unavailable DB pool and cost samples as null. The
quantile describes the local sample only, and is not a production SLO or
capacity claim. Test code has been added; no scenario was executed.
