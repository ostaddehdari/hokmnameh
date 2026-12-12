# S10-W02 — Sponsored skins

| Task | Implementation |
|---|---|
| S10-W02-T01 | Freeze the exact official roster and eligible skin placements before the first committed transition. An account using a personal skin or a bot consumes no placement. PostgreSQL serializes writes on the match row and permits at most one verified receipt per match and seat and per evidence ID. Billing is not triggered. |
| S10-W02-T02 | A rate-limited authenticated player can read the fixed slot/skin-ID projection. Unity resolves only locally bundled approved catalog artwork. A branded accent occupies the felt surround, card-back mark and narrow outer face trim. Rank, suit, pip, interaction and legal-state rendering remain owned by the existing card painter. Local personal equipment takes precedence. |
| S10-W02-T03 | The opt-in smoke fixture runs paired deterministic Classic matches with and without sponsored placements and compares entropy consumption, commitments, legal actions, scoring and winner. |

`GET /hokmnameh/api/v1/rooms/{matchId}/sponsor-skins` is registered only with
`Hokm:SponsoredSkins:Enabled=true`, approved revision
`sponsor-skin-presentation-v1`, and a PostgreSQL connection. The accepted response
is participant-only, private and non-cacheable. It contains the match ID,
revision and ordered eligible seat/skin pairs. The client never sends a render
receipt. Each approved brand requires a local Unity catalog entry with asset
review. Missing or invalid assets use the existing table.

The store is a callable boundary for the trusted match-start and render
providers. Campaign selection, equipment authority, render attestation and
billing require approved integrations. No live rollout or test run was initiated.
