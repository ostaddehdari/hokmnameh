# S09-W03 — Table reactions

| Task | Implementation |
|---|---|
| S09-W03-T01 | The versioned catalog resolves five exact preset IDs. Matches reject all free text, custom glyphs and client-supplied actor or recipient identifiers. A choice is tied to one immutable original human seat and cannot be changed after acceptance. |
| S09-W03-T02 | The server opens a result window only after verifying the committed complete Classic replay of a free match with four original human seats. One common deadline releases all choices in seat order after the match. Pending choices, counts, order of submission and click times are private. Bot-controlled seats cannot choose. |
| S09-W03-T03 | The finished Free view has a collapsible Persian/English panel. The choosing screen shows only the player's own receipt. A released row offers private mute/unmute and a report with a preset reason. The panel hides stale data and follows server phase transitions. |

## Release controls

The service defaults to read-only catalog mode. The result routes are registered
only with `Hokm:TableReactions:Enabled`, `ApprovedRevision` equal to
`table-reaction-postmatch-v1`, `ChooseSeconds` in 10–30 and `ReadSeconds` in
30–120, together with the existing PostgreSQL and confidential audit-key settings.
These settings are required operator inputs for an approved rollout. The common
deadlines are relative to the committed final event and do not restart on
reconnect. The first timely authorized read initializes a window. An unopened,
expired choosing window remains closed. The feature's own writes do not advance
the game cursor or enter the gameplay audit stream. No frame or card decision
can trigger a release. A cross-match conversation remains a product risk to
review separately before approval.

## Gated wire contract

Every result route uses the authenticated command limiter, validates the
current bearer and durable seat, and sends `Cache-Control: no-store`. The catalog
remains public metadata and advertises the gate availability, not access to
an individual result.

| Method and suffix under `/api/v1/rooms/{matchId}/result-reactions` | Input and response |
|---|---|
| GET, empty suffix | Own authorized seat, phase (0 choosing, 1 released, 2 closed), remaining phase milliseconds, own choice, muted and reported seat IDs, and released visible preset IDs. |
| POST `/choice` | `{ "presetId": "gg" }`. An accepted identical retry is idempotent. |
| PUT `/mutes/{seat}` | `{ "muted": true }`. Private to the authenticated viewer. |
| POST `/reports/{seat}` | `{ "reason": "harassment" }`. Also accepts `suspected-signaling` and `other-policy`. Requires a previously released projection for that viewer and another seat. |

Commands return 204 for acceptance or exact replay, 400 for invalid input,
404 for unavailable or non-member scope, and 409 for conflicting or closed
operations. The report stores a bounded reason and stable seat references.
Exposure means the authorized batch was projected, not that a device viewed
it. Moderation review and retention approval are required before rollout.

Migration 022 adds separate window, seat, choice, mute, exposure and report
tables. No automated test was started, no Unity acceptance was performed and
the feature has not been activated in an environment.
