# S13-W03 — Consented development funnel and compatibility

| Task | Implementation |
| --- | --- |
| S13-W03-T01 | Default-off Development-only routes and loopback-only Editor or development-player controls. A bearer account must explicitly opt in to the exact policy. The server derives a keyed pseudonym from the verified account, stores one allowlisted step per UTC day and removes its history upon withdrawal. |
| S13-W03-T02 | Bounded read-only console summary of observed subjects at each step and matured day-one/day-seven cohorts. The operator can prune old days in batches. |
| S13-W03-T03 | Separate optional protocol/ruleset check for the Classic HTTP room and WebSocket routes and drain control for new room creation. Normal compatibility remains unchanged with both flags unset. |

## Development collection

Migration 031 is additive. Configure `Hokm:BetaFunnel:Enabled=true` only in an
approved Development environment with an isolated database and a dedicated
32-byte `Hokm:BetaFunnel:ScopeKeyBase64` secret outside Git. The client
presenter appears in online controls for an authenticated loopback development
session before a room starts. Checking consent does not enroll the account.
The consent path can be reached again by returning to the online lobby.

The six values are `session-start`, `tutorial-finished`, `connect-attempt`,
`connect-ok`, `connect-failed`, and `hand-finished`. The tutorial value
in this prototype is a practice-hand completion proxy. Session sampling starts
when the presenter confirms consent for the active bearer. These are client
signals for local development and are unsuitable for security, ranking or
economic decisions. The submission includes no cards, seed, room, free text,
device ID field or network labels in the event body. The server supplies UTC
dates. Withdraw atomically removes rows for the current pseudonym.

Run the local operator CLI with the authenticated environment and an approved
Development database. `--beta-funnel-summary` counts the last 30 closed UTC
days. Cohorts are first observed within that window, so older history can make
them incomplete. Success and failure subject sets can overlap. A cohort too
large to read within bounds is unavailable rather than classified as zero.
`--beta-funnel-summary --prune-expired` removes at most 1,000 old day/step
rows. Schedule retention and review key rotation/erasure procedures before
any approved use beyond synthetic data. Rotating the key changes pseudonyms,
so an operator must remove the old cohort under the approved retention process.
No production telemetry rollout, measured drop-off, or retention claim was made.

## Rollback / hotfix control

`Hokm:ReleaseCompatibility:DrainNewRooms=true` pauses new Classic room
creation while leaving existing room commands and reconnect paths available.
`Hokm:ReleaseCompatibility:RequireDeclaredProtocol=true` requires an explicit
small integer allowlist `AcceptedProtocols` and exact Classic ruleset headers
on room routes. Unity sends protocol 1 and the immutable Classic ID for gameplay
HTTP and WebSocket connections. Validate compatibility of existing clients
before requiring these headers on a live pool. Keep both supported protocols
in the allowlist during a planned mixed-version rollout. Configuration changes
require host restart, and rollback to an older binary requires the existing
owner/actor and snapshot recovery runbook.

The headers are compatibility declarations. Existing membership and bearer
checks remain authoritative. No source, policy or database change was deployed.
