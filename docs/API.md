# Hokmnameh HTTP / WebSocket API v0.1

## Stage 4 seat control and behavior review

- `POST /api/v2/rooms/{roomId}/leave` and `/reclaim`: authenticated member commands for an active match, with `{ "controlEpoch": 0, "actionId": "<UUID>" }` from the latest seat snapshot. Explicit departure delegates the seat to the replacement bot; reclaim restores the human at the authority's serialized command boundary. Stale control epochs/duplicate actions cannot change control again. A disconnected socket or expired turn alone is not an explicit departure. These commands return only the caller's current seat state.
- HTTP room state and WebSocket state include `yourControl`, `controlEpoch`, and `seatControls`; `isYourTurn` and `isYourCut` are server flags. Unity gates controls on these flags and the current synchronized snapshot.
- `GET /api/v1/behavior/review`: the caller's own recent non-practice explicit-departure and automatic-turn audit incidents (30 days, up to 100 incidents). Review tiers are `none`, `notice`, `review` and `priority-review`, based on distinct matches with explicit departure. Automatic fallback turns do not elevate the tier. These are review indicators only, separate from cups, coins and MMR; punitive enforcement and moderator adjudication remain future work.
- `POST /api/v1/behavior/appeals/{matchId}/{sequence}`: authenticated actor may request review of their own explicit departure using `{ "reason": "connection" }`, `accidental`, or `other`. Repeated requests are idempotent. No account or other seat identity may be supplied by the client.

## Local Wi-Fi game (LAN protocol 2)

The Unity host shows a separate 128-bit random pairing code for each of the three guest seats. Privately share one code per intended player and provide the host's local IPv4 address. Local connections authenticate with a fresh challenge, derive per-direction encryption/MAC keys, enforce strictly increasing frame sequence numbers, and send only the authenticated seat snapshot. Stale game commands receive a resync. The host acts on its own rule engine; the client never supplies card allocation or results. A lost guest is permanently replaced for that table by an Intermediate bot; the authenticated versioned state carries a guest-only replacement bitmask, visible in the table UI. A control change invalidates stale commands without extending the action deadline. Local deadlines use a monotonic clock. Host loss ends the local game and clears its private state. The client checks the announced cut commitment, seat, ruleset, shuffle algorithm, deal plan and cut index, and rejects a changed commitment or round without a fresh cut announcement. These checks do not prove the host is a trusted central server. LAN creates no server match, XP, currency or rank; the online room API rejects the local mode and has no result import route. If hotspot isolation blocks peer TCP connections, use a Wi-Fi network that permits local peers. QR discovery and Android device acceptance remain deferred.

Public base path: `/hokmnameh` (`https://srun.ir/hokmnameh` after server deployment).
The root `/hokmnameh/` serves a Persian introduction landing page. It does not collect phone numbers; the separate identity API supports player OTP when IPPanel is configured.
When `Hokm:EnableSwagger=true`, the generated OpenAPI document is at
`/hokmnameh/swagger/v1/swagger.json` and bundled Swagger UI is at
`/hokmnameh/swagger/`. The document covers the implemented HTTP and WebSocket
routes only. Use a guest bearer in the `Authorization` header for protected
operations. The interactive UI is opt-in and should not be treated as evidence
of server deployment or production readiness.

## Authentication

- `POST /api/v1/identity/guest` -> `201` `{ accountId, nickname, accessToken, expiresAt }`. Token is generated using 256-bit CSPRNG and only SHA-256 is stored in PostgreSQL.
- `GET /api/v1/identity/me` with header `Authorization: Bearer <accessToken>` -> identity.
- Guest tokens are long-lived (30 days) for the prototype. Store in Android keystore/secure storage in a production client, provide rotation/revocation and abuse controls before launch.
- `POST /api/v1/identity/logout` revokes the current bearer session (204); a revoked or unknown token returns 401.
- `GET /api/v1/identity/sessions` lists at most 100 unexpired, unrevoked sessions belonging to the bearer account, with session ID, optional device ID, timestamps and a `current` marker. It never returns token hashes. `DELETE /api/v1/identity/sessions/{sessionId}` revokes one of that account's sessions (204); an unknown or other account's ID returns 404. Both operations recheck the active caller bearer, account status, and account binding within their database statement, returning 401 if it has become invalid since the route's initial validation. An unknown or foreign target is still indistinguishable to an authorized caller. This prevents stale caller authorization from being reused at statement start; an already executing statement or existing WebSocket is not retroactively stopped. The optional `X-Hokm-Device-Id` is a client-generated UUID, recorded at issuance; it is a display label and never an authentication factor or hardware fingerprint. Successful bearer validation updates `lastSeenAt` at most once per five minutes, only while the session is unexpired, unrevoked and the account is active.
- `GET /api/v1/profile/progress` requires a valid bearer and returns only that account's `accountId`, `xp`, and `level`. XP is issued in the same transaction as an audited `round-closed` event for eligible human participants. Mode and total daily caps use the Tehran calendar day and the active versioned policy; ranked is disabled.
- `GET /api/v1/profile` returns nickname, starter avatar ID, independent `nicknameVersion` and avatar `version` for the bearer. The aggregate `ETag` is `"avatarVersion:nicknameVersion"`; `PUT /api/v1/profile` accepts `{ "nickname": "بازیکن نو", "avatarId": "avatar-03" }` with `If-Match: "1:1"` and advances both versions in one transaction. It returns 412 on a stale edit, 428 when missing, 409 for an occupied nickname, and 400 for invalid fields. Avatar IDs are `avatar-01` through `avatar-08`. This changes no XP, currency, league or reputation.
- Independent resources `GET /api/v1/profile/nickname`, `/avatar`, `/reputation`, `/league` each return their own `ETag: "version"`. `PUT /nickname` with `{ "nickname": "..." }` and `PUT /avatar` with `{ "avatarId": "avatar-07" }` require their own `If-Match` and advance only that domain version. Reputation and league are read-only to players; no client mutation route exists. A nickname collision returns 409; a stale field edit returns 412.

### Player phone OTP (production API)

- `POST /api/v1/identity/phone/request` accepts `{ "phone": "09123456789" }` and optional existing guest Bearer. It returns a five-minute `challengeId`, normalized phone and expiry; no code is returned. IPPanel pattern settings come from the protected admin dashboard or, if no dashboard row exists, server environment. Missing provider settings return 503.
- `POST /api/v1/identity/phone/verify` accepts `{ "challengeId": "...", "phone": "+989123456789", "code": "<six digits>" }`. A successful one-time challenge keeps the same account ID, profile and XP, marks the phone verified and issues a new bearer session. Verification returns the existing nickname and does not modify its normalized value or version; newly generated profiles retain their Guest-* label instead of copying the login phone into the nickname. On the first successful guest-to-permanent upgrade, active guest bearers for that account are revoked in the same transaction as account verification, new bearer issuance and challenge consumption. Use the returned bearer for subsequent requests and new room WebSockets. Normal verified-account logins do not revoke other verified sessions. Previously authenticated in-flight requests/established sockets are outside this rotation guarantee; continuous socket session revalidation is a separate gate. `12345` is never accepted as a production code.
- Challenge digests use a server-keyed HMAC; attempts stop at five, new requests invalidate previous challenges, a phone has a 60-second cooldown plus five/hour and 20/day caps, and IP request/verify limits apply. An optional client-generated `X-Hokm-Device-Id` UUID is recorded with new sessions. Provider success is only a send acceptance, not proof of handset receipt. See `docs/operations/PLAYER_OTP.md`.

### Local development phone simulation

The fake phone routes are registered only when **both** `ASPNETCORE_ENVIRONMENT=Development` and `Hokm__EnableFakePhoneLogin=true`. Each request must arrive directly from loopback; the production Compose service sets `Production`, so these routes are absent even if a flag is accidentally provided. Bind a local development API to `127.0.0.1`, never expose it through Nginx. Use test numbers, since the number is stored as the account's phone and visible prototype nickname. This mechanism does not prove ownership of any phone number and must never authenticate public players.

- `POST /api/v1/identity/dev-phone/request` with `{ "phone": "09123456789" }` creates a five-minute challenge and returns `{ challengeId, phone: "+989123456789", expiresAt }`. There is an explicit `IPhoneVerificationSender` interface whose current implementation is disabled; **no SMS is sent** and no code is returned by the endpoint. Optionally supply an existing guest bearer to bind a previously unused phone to that guest account without losing its XP/profile. If the phone already belongs to another account, a different guest bearer is rejected (409) rather than silently discarding guest progress.
- `POST /api/v1/identity/dev-phone/verify` with `{ "challengeId": "...", "phone": "09123456789", "code": "12345" }` consumes the challenge once and returns `{ accountId, nickname, accessToken, expiresAt }`. Five incorrect attempts lock that challenge; requesting a new one invalidates the previous challenge for the number. The phone becomes the account login identifier and prototype nickname. A second login to the same number without a guest bearer returns the original account; it does not create another user. Request and verify are each limited per IP to five calls in five minutes.
- The Unity Editor menu can select **Dev phone login (local API only)** after changing the API URL to a locally running development API. Public `https://srun.ir/hokmnameh` does not expose this route. The real player OTP uses separate `/identity/phone/request` and `/identity/phone/verify` routes; the fixed development code is never valid there. End-to-end delivery and Unity Editor visual acceptance remain pending.

### IPPanel pattern integration preparation

The source contains an IPPanel Edge pattern transport adapter for future real OTP delivery. It posts to the fixed provider endpoint with one E.164 recipient and the configured sender, pattern code and code-variable name. The API key must be supplied as a secret; no key, sender or pattern is committed. A CI fake HTTP handler checks request structure without sending an SMS. **No public OTP request/verify route is enabled by this adapter alone.** A server-side random challenge, delivery rate/cost controls, secure settings and live provider acceptance still gate public activation.

## Cosmetic catalog (S08-W01-T02)

- `GET /api/v1/catalog/cosmetics` is read-only and public. It returns a
  `revision` and `items` with `id`, `kind`, `assetKey`, `starterSelectable`,
  `availableFrom` and `availableUntil`. Availability starts inclusively and
  ends exclusively in UTC; a null boundary is unbounded.
- Revision `starter-cosmetics-v2` lists the eight existing starter avatars,
  two bundled card backs (`card-back-classic`, `card-back-lapis`) and two
  bundled table themes (`table-green`, `table-lapis`). Only the starter
  avatar IDs are accepted by profile writes. Asset keys are scoped to their
  kind; table and back choices are still local preferences in Unity.
- The four previews have no prices, purchase, ownership, or gameplay effect.
  Availability windows are listing metadata, not ownership or equip rights;
  this revision sets no deadlines for the bundled options.
- Unity reads this route once per online client after the profile loads,
  without adding auth or device headers. It only renders known bundled starter
  previews; a legacy/unavailable route keeps the bundled choices, while a
  successful but empty catalog prevents switching without changing the saved
  avatar. Only the existing profile write can save a new avatar.

## Recent online Academy rounds (S06-W03-T03)

- `GET /api/v1/academy/recent-rounds` requires a bearer and returns
  `{ rounds: [{ completedAt, won, xp }] }` for at most 20 of the account's
  most recent recorded practice rounds within 30 days, newest first. XP is
  the actual award on that round, or zero. The response is private and not
  cacheable, with no account, match or opponent identifiers, cards, or replay.
- The Unity online profile displays this history on demand. A server without
  the route shows an unavailable state, not an empty or fabricated result.

## Rooms

- `POST /api/v1/rooms`, header `Authorization: Bearer <token>`, JSON `{ "mode": "free" }` -> `{ room, seat }` (seat 0). Every room includes immutable `rulesetVersion`; it is captured at match creation and cannot change for that active match. Other supported mode: `practice` automatically assigns three heuristic bots. On both v1 and v2 room creation, optional `practiceDifficulty` accepts 0 (Beginner), 1 (Intermediate, default), or 2 (Hard) only for practice. The room response includes the selected level; it is fixed at creation and persisted in the recovery checkpoint. Human-seat timeout/replacement uses Intermediate regardless of practice difficulty. The hard policy uses only the bot’s own hand and public played-card history. Invalid levels or a difficulty supplied with free mode return 400.
- `POST /api/v1/rooms/join/{8-char-room-code}`, bearer -> `{ room, seat }`. Guest may rejoin while server process remains active.
- `GET /api/v1/rooms/{uuid}`, bearer -> seat-specific `{ room, game, snapshotProof, stateVersion, turnDeadline, isYourTurn }`.
- `POST /api/v1/rooms/{uuid}/trump`, bearer + JSON `{ "suit": 0 }` (Spades=0 Hearts=1 Diamonds=2 Clubs=3). Only hakem can call.
- `POST /api/v1/rooms/{uuid}/play`, bearer + JSON `{ "card": 0 }` (card 0..51: suit=floor(card/13), rank=(card mod 13)+2). Must follow led suit.
- `GET /health/live`, `GET /health/ready`.

### Versioned player commands

The Unity Editor client sends `POST /api/v2/rooms/{uuid}/trump` with `{ "suit": 0, "actionId": "<UUID>", "stateVersion": 1 }` and `POST /api/v2/rooms/{uuid}/play` with `{ "card": 0, "actionId": "<UUID>", "stateVersion": 2 }`. Read the current `stateVersion` from the authenticated room state or matching WebSocket push. Use a new UUID per logical action, and resend the same UUID only when checking an uncertain result. One room lock checks membership, nonempty action ID, duplicate ID and exact expected version before applying the move. A duplicate returns typed `409 duplicate_action`, a stale version returns typed `409 stale_state`, missing/invalid ID returns `400 invalid_action_id` and a non-member receives `403 command_not_member`. After any 409, fetch the current seat state before choosing a new action. In Unity, a failed or unusable command response pauses further room commands until a fresh room read begun after that response succeeds. A read already in flight or a queued WebSocket push cannot reopen controls; Unity does not automatically resubmit the uncertain move. Existing v1 routes remain available for older clients and retain their unversioned semantics; they are not safe for stale-state retries. Both versions reject a human trump or card command at or after the authority's UTC deadline (`410 trump_deadline_expired` or `410 card_deadline_expired`), even if the timeout worker has not applied its fallback yet. The rejection does not change the move version or extend the deadline. Fetch the seat state again and wait for the worker's audited fallback rather than issuing another move against the expired turn.

### Opt-in E-04 Cut room (v2 creation)

- `POST /api/v2/rooms`, bearer + `{ "mode": "free" }` creates a room using the Cut protocol. Existing v1 room creation continues to deal immediately for prototype compatibility. Once all four seats join, the v2 room exposes `room.cutPhase: "CUT_PENDING"`, an eight-second `room.cutDeadline`, and `cutStateVersion` in the authenticated seat state. `game` is null until Cut completes. For this incremental version, join/state/trump/play remain on the existing `/api/v1/rooms/...` routes.
- The Cutter is `(hakemSeat + 3) % 4`. Only that authenticated room member may call `POST /api/v2/rooms/{uuid}/cut` with `{ "cutIndex": 17, "actionId": "<new UUID>", "stateVersion": 0 }`. The value of `stateVersion` must be read from the current pending state. Submit an index in `1..51` once, before the deadline. No Deck or Seed is accepted or exposed. A successful command returns the caller's seat-specific state after the authority records the cut event, sealed proof and round start.
- Typed `application/problem+json` responses include `code`: `cut_not_member` / `wrong_cutter` (403), `invalid_cut_action_id` / `invalid_cut_index` (400), `duplicate_cut_action` / `cut_not_pending` / `stale_cut_state` (409), and `cut_deadline_expired` (410). At timeout, the authority records a deterministic HMAC-domain fallback and deals; disconnect does not extend the deadline. An unavailable room remains 404, and missing authentication remains 401.
- Pending Cut state and Seed currently live in process memory; the cut event and encrypted proof become durable when Cut is accepted or fallback runs. Migration 003 enforces at most one accepted Cut per match/round even across concurrent commands. Restart recovery during `CUT_PENDING` is a later task and is **not** guaranteed here. No v2 room is approved for Ranked or production use yet.
- After the initial five cards, the Hakem has 20 seconds to choose Hokm. Late commands return `trump_deadline_expired` (410); fallback picks the most frequent suit in those five cards with suit order as the tie breaker. V2 commits staged cursors 20, 36 and 52 as separate audit events; the seat-specific snapshot exposes `dealPlanVersion` and `dealCursor` without the undealt deck.

### WebSocket

Connect to `wss://srun.ir/hokmnameh/ws/rooms/{uuid}` using the same bearer header. This is **server-to-client state push only**; mutations go through authenticated HTTP endpoints.

Each `state` message includes only the connecting player's `hand`, other seats' `handCounts`, public trick, public scoreboard and deadline. NEVER send other players' hidden cards, undealt cards, or the random shuffle source to clients. No spectator API exists yet.

State push is replaceable: an update is skipped when the previous send to that socket is still in flight; a socket whose send times out after two seconds is removed from the room subscriber set. The Unity Editor client connects with a bearer header, sends `{ "type": "ack", "stateVersion": 2 }` after applying a seat snapshot and sends `{ "type": "ping" }` every 15 seconds; the server responds `{ "type": "pong" }`. ACK is advisory and does not advance the game. The client reconnects with bounded backoff (up to 16 seconds) and fetches a fresh authenticated HTTP state on reconnect or during a disconnected interval. A 45-second receive timeout also triggers reconnect. The WebSocket route never accepts card/trump mutations. Unity Editor Play Mode verification remains pending; Android transport support is outside the current target.

The room code is an invitation label, not a credential. All room APIs verify membership.

## Error responses

- 401 unauthenticated, 403 room non-member (WS), 400 illegal moves, 404 missing rooms, 429 guest creation throttling.
- Other uncaught database errors surface as 500 and should be sent to structured logging with sanitized output.

## Intentionally not implemented

Ranked economy, resume after instance restart, OAuth, broader anti-fraud policies, dynamic skill match, durable timers, public player discovery, mobile online UI. Do NOT connect players to a ranked room using this prototype without those capabilities.

## Unity HTTP fallback

`OnlineClient.cs` creates/join rooms with UnityWebRequest, sends versioned commands over HTTP, consumes authenticated WebSocket state push and uses HTTP snapshots for reconnect/resync. The Editor has not been run in this automation environment.

## S02 private state extension (CR-2026-0010)

Room state responses retain `game` and WebSocket `state` and add `snapshotProof: { stateVersion, signature }`. The signature covers room ID, seat, state version and the exact JSON snapshot, using an authority-only per-room HMAC key. The API sends only the authenticated player's hand; hand counts, current/last trick, score, trump, E04 commitment and cut index are public. The signature is only verifiable by the current process. No seed, nonce or other player's hidden hand may appear in HTTP, WebSocket or logs. CR-2026-0010 was verified for code merge; production operation remains gated.

The additive `game.observedVoidSuits` array has four integer entries, one per seat. Bit `1 << suit` is set only after a public off-suit play proved that seat could not follow the led suit in the current round. It resets on the next round and carries no unseen card identity. An omitted array from an older snapshot is treated as no accumulated observation by the bot.

Online room creation requires PostgreSQL migration `002_match_audit` and a protected `HOKM_AUDIT_KEY_BASE64` containing 32 random bytes encoded as base64. Versioned match events and sealed E04 round proofs are persisted before the corresponding state is served. A storage failure quarantines the match. Internal deterministic replay is available through an operator-only container CLI: `dotnet Hokmnameh.Api.dll --verify-replay <match-uuid>`; it prints only format, state version, closed rounds, phase, round, score and commitment. It is not an HTTP route and returns no secret or hand. Live room rejoin after restart and participant proof delivery remain separate work; callers cannot request private seed/nonce through this API.

### Academy progress and starter credit (S03-W03)

* `GET /api/v1/academy/progress` (bearer) returns `completedRounds`, `practiceXp`, `starterClaimed`, `starterCredit`. Only durable practice round results with that account's eligible human seat count; free matches, offline games, bots and timeout-assisted seats do not count. Practice XP uses the existing daily server-side policy, independently of starter credit.
* `POST /api/v1/academy/starter-credit/claim` (bearer, no body) records one 200-soft-coin starter credit per account once its first eligible online practice round completes. Before eligibility it returns 409; after a successful claim, all retries return the existing credit without incrementing it. No client match ID, score, or amount is accepted. Repeated practice cannot mint additional credits. This is an onboarding award ledger only, not a spendable wallet; S08 economy integration remains open.
* The prototype's first eligible round is its initial Academy milestone, not a full curriculum or completion of a multi-round match. The Unity lobby shows server-derived counts and permits an explicit claim; offline practice has no authoritative rewards. The Unity Academy lobby offers all three difficulty levels separately for online and offline practice; physical-device/Editor visual acceptance and a full curriculum remain open.


Established room WebSockets stay bound to the original bearer/session and
account. State/pong sends and incoming ACK/ping are reauthorized against the
active, unexpired, unrevoked session before applying the frame. Idle checks
occur every ten seconds. An inactive session, failed/timed-out authorization,
or excess inbound control frames (64 per ten-second connection window) aborts
the socket; obtain a valid bearer and use the normal reconnect/HTTP resync
flow. No identity or room is chosen from client frame fields. An already
authorized frame can still be in flight across a concurrent revocation.

### Room resume cursor and behavior evidence context

Existing authorized GET /api/v1/rooms/{roomId} accepts optional
afterStateVersion (integer >= -1). It returns the same seat-specific state
shape, marked no-store; a cursor ahead of the authority returns 409
resume_cursor_ahead, and invalid cursor 400 invalid_resume_cursor.
The bearer and server-side membership, not a requested seat or the cursor,
determine access. Resume requests for another account's room return 403.
The existing behavior review response adds controlContext, reclaimedAt,
appealReason and appealRequestedAt to an incident; these are own-account
evidence only and do not cause sanctions.

### Sponsored skin presentation (S10-W02)

An approved feature gate enables participant-only
`GET /api/v1/rooms/{matchId}/sponsor-skins`. The private response contains
the fixed match/seat skin IDs. Only trusted server-side render attestations
can create exposure receipts. The [work contract](stages/S10_W02_SPONSORED_SKINS.md)
describes setup, client fallback and accounting.

### Sponsored tournament operations (S10-W03)

After the tournament gate is activated, `/hokmnameh/sponsorship-ops` hosts the
Persian operator panel. It uses the existing phone OTP and keeps the bearer in
page memory. The server verifies a disjoint operator, reviewer or attestor
assignment before returning any operational data. The panel shows calendar,
budget, allocation, publication and enrollment counts, and only offers the
actions for the current role. The API, revision rules, free admission and
prize controls are described in the [work contract](stages/S10_W03_SPONSORED_TOURNAMENTS.md).

### Private decision reports (S11-W01)

`POST /api/v1/rooms/{matchId}/decision-report` requests or reuses a job.
`GET` on the same path returns the status and the seat's report. The opt-in
worker verifies the exact finalized replay, binds it to the original member,
and expires jobs/results seven days after the terminal event. The wire response
contains estimates and coverage counts. See the
[work contract](stages/S11_W01_DECISION_REPORTS.md) for the release gate and status codes.

The optional `classic-seat-quality-report-v2` release uses the same routes and
adds an ordinal-only `quality` object to evaluated summaries. It includes the
option intervals, paired decision headroom and modeled sensitivity to synthetic
deals and separate actor or teammate policy changes. The card horizon is the
round and the trump horizon is the match. These are simulation estimates.
[Model and interpretation](stages/S11_W02_DECISION_QUALITY.md)

The opt-in `classic-seat-coach-report-v3` revision adds a `quality.coach`
object after the same finished-match and original-seat checks. Its
`selectedValue` and `modelBestValue` are the member's two own legal choices
(card ID for play or suit ID for trump). `tip` is a bounded numeric
educational label. Older configured model versions keep their existing shapes.
The Unity finished Free/Practice result opens the private report on demand.
[Coach contract](stages/S11_W03_DECISION_COACH.md)

### Arena development pilot (S14-W03)

`/api/v1/arena/queue` accepts authenticated Arena admissions for the
treatment cohort. `/api/v1/arena/rounds/{roundId}` exposes the requesting
seat's private snapshot and versioned commands. Arena runs a separate,
unscored round under `hokm-arena-v1`. The API is available on an isolated
Development host with the pilot explicitly enabled. See the
[Arena pilot contract](stages/S14_W03_ARENA_ROLLOUT.md) for the fields,
operator controls and structured balance report.
