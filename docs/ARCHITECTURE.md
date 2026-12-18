# Engineering Architecture Decision Record — 2026-11-19

## Decision

**Single C# rules engine** embedded in Unity as `Packages/com.hokmnameh.core` and compiled into the ASP.NET API via linked source. Independent of Unity APIs. Rules execute on the authoritative online server OR on the Android LAN host. Client UI is not a source of truth.

```
             Unity Android 4 players
                     |
              Internet / HTTPS
                     |
            srun.ir/hokmnameh
                     |
             Nginx reverse proxy
                     |
             ASP.NET Core 10 API
                 |        |
               Rooms     PostgreSQL 18
            (in memory)  accounts & sessions
                 |
           Shared Rules Engine

  No Internet: same Unity Android app
          Host handset (TCP port 37991)
              + Shared Rules Engine
              /     |       \
          handset handset handset
```

## Exactly what scales today vs later

The current v0.1 API can handle a small number of rooms and all matches are on one process. Versioned events, encrypted E-04 proofs, roster, deadlines and metadata checkpoints are persisted in PostgreSQL. Startup reconstructs rooms only when replay and checkpoint have the same version; missing proofs, partial transitions and pending cuts without a sealed seed fail closed. The snapshot signing key rotates on restart and clients must request a new snapshot. This does not provide multi-worker ownership, restore of unsealed CUT, or an end-to-end crash drill yet. NO load-test evidence exists for 1000s of connected players. The server's Timer uses a room-by-room tick, which must be profiled before any large-scale launch.

**Phase 2 for thousands of concurrent users:** stateless auth/API nodes; a match-placement directory and per-match single-writer worker ownership; process-local room actors under bounded scheduling; atomic checkpoint/event log into PostgreSQL; Valkey for ephemeral presence, queues and matchmaking; sticky WS connection routing or event pub/sub; bounded backpressure; reconnect tokens; metrics for simultaneous connections, turn p95 latency, match CPU, heap, DB pool; chaos testing.

Target planning example: 4,000 connected players -> 1,000 simultaneous four-player rooms (assuming all currently in matches). THIS IS A PLANNING INPUT, NOT a benchmark/capacity claim. The target should be proven at e.g. 100, 500, 1,000, 4,000 synthetic clients with adversarial disconnects and 4x expected message rates.

## Database

PostgreSQL 18 source of truth for identity, eventual match records, reputation, economy and commerce. Schema in `backend/db/migrations/001_core.sql` intentionally contains only the minimum tables in use. The earlier 74-table model is archived as `docs/extended_schema_74_tables_REFERENCE_ONLY.sql`, not auto-applied. New modules are introduced by reviewed versioned migrations, not applying a giant unverified schema.

No Redis/Valkey dependency is needed until a service actually uses it. Avoids operational complexity during MVP.

## Rules specifics

Classic 4-player Hokm is frozen as `iranian-hokm-classic-v1`: seats (0,2) vs (1,3), 52 cards, five cards per seat before Hakem selects trump, then two packets of four each under approved `hokmnameh-e04-v1`, must follow suit, first to seven tricks ends the round, and first team at or above seven match points wins. Deal starts at Hakem and moves counter-clockwise under E-04; Hakem rotation after a loss remains the Classic rule. A normal round awards one point; a 7–0 sweep by Hakem's team awards two; a 7–0 sweep by the non-Hakem team awards three. Every match records the immutable ruleset ID. Any behavioral change requires a versioned contract and Change Request.

## Product constraints preserved

- Unlimited free practice, casual and ranked entry. No coin admission fee.
- Practice bots never mint coins. XP awards are future economy work, not yet implemented.
- No free text inside a match. `GET /api/v1/catalog/table-reactions` lists stable preset IDs, bilingual labels, fixed glyphs and the delivery capability. The opt-in result module applies to a verified four-human Free match after it ends. It accepts one preset per eligible original seat and releases the choices together in a server-defined window. The catalog reports delivery disabled under default configuration.
- Ranked allows solo/duo; prefer same-type matchmaking. No ranked engine in v0.1.
- Ranked seasonal structure must support three-month seasons.
- Sponsor skins never influence rules/MMR.
- Offline LAN never generates authoritative online rank, achievements or paid currency while offline; any future offline synchronization must explicitly prevent replay abuse.
- Hokm Arena tactical powers belong to separate later-phase ruleset; do not mix with Classic core.

## Dependency minimization

Use .NET SDK APIs where possible, Npgsql only for DB, Unity built-in UI/socket networking for the prototype. Do not integrate a paid networking asset or an AI inference API before functional LAN/online smoke tests.

## Ranked Unity queue and Ready display values (S06-W05-T02/T03)

`RankedLobbyPresentation` prepares display values from authorized server samples,
not candidates or allocations. Queue age stays unknown without a current server
sample. A Ready countdown uses the sample's actual deadline plus monotonic elapsed
time, with no inference of success, failure, requeue or admission. A locally elapsed
deadline disables the response affordance while the view waits for the server.
The projection needs no opponent identity, account ID, ticket or MMR. It does not
wire the public lobby, add endpoints, show any mixed lineup, or enable Ranked.

In Unity Editor Play Mode, the Ranked tile opens a Solo or Duo rehearsal. A
local controller supplies queue samples, invitation responses and all four
independent Ready decisions to the projection. Queue age and Ready deadlines
use the Editor's monotonic clock. Cutoff, cancellation, connection loss, and
the return of an eligible whole ticket can be rehearsed with synthetic seats.
Mixed lineups and live admission depend on the approved UI policy and the
server queue and allocation integration.

## Internal ranked Ready transition (S07-W06-T02/T03)

The immutable Ready model freezes the admitted ticket/seat mapping and takes a server-provided
UTC deadline, reservation ID and fencing value. Both Duo members must answer independently. Only
four affirmative receipts before expiry are eligible for the existing prepared-allocation handoff.
On decline or expiry, the return projection preserves original enqueue time for tickets whose
entire roster was Ready, never splitting a Duo. No player-facing endpoint or match start is added.
A future authenticated queue adapter must durably commit transitions using reservation/fence/revision,
ensure exclusive claims, and atomically distinguish pre-handoff expiry from allocator-owned return.
The live timeout value and acceptance are not implied by this implementation.

## Internal ranked queue admission (S07-W04-T01/T02/T03)

Only Solo and explicitly accepted two-human parties can produce the internal ranked tickets.
Leader invite and recipient acceptance are separate actions; stale invite/party versions cannot
rebind a ticket. A two-person ticket can opt into mixed matches only with consent from both
accounts. Admission takes authoritative session, reputation, suspension, skill and participation
facts and cannot take commercial inputs. It does not publish an endpoint, start a match, or send
invitations. To activate it, the durable queue adapter must bind an active ticket to the party
version, revalidate eligibility at reservation time, and enforce exclusive account claims.

## Lobby dashboard slice (S06-W02-T02)

The dashboard, legacy preview and rules modal are created on first open, in the
active language only. The lobby retains each created view for reuse and keeps the
same single active overlay, input barrier and return focus. This defers UI object
allocation; it does not add a package, change asset import or measure frame/GPU cost.

The Unity lobby has a separate Persian/English dashboard layer. While open it blocks
underlying pointer and navigation input and keeps the selected game table untouched.
Online profile and Academy navigate to the existing flows; the dashboard never shows
guessed balances, rank or account state. Unity Editor visual acceptance remains pending.

## Public deal animation (S06-W03-T02 and S06-W04-T02/T03)

Unity renders back-only flights for server/host-confirmed cursors 20, 36 and 52 using
the shared E-04 packet sizes and seat order. If both final packets arrive together
after Hokm is selected, the bounded visual timeline presents them in order. A table
first opened after the initial deal or already showing public play does not replay
old deals. Reduced motion, speed changes, Skip and slow frames affect presentation
only; hands, live deadlines and legal commands always use the latest authoritative
snapshot. A room switch, observed socket loss or failed room command invalidates
the online presentation timeline even when resynchronization happens between GUI
passes. The first usable, fresh deal cursor becomes the baseline without replaying
missed packets. A fresh pending cut may instead re-arm the existing confirmed-cut
cue for the next observed deal. Offline and LAN motion are unchanged; no transport,
command gates, cut index, card contents or deadlines are changed.

After an actual OS pause/resume, the next usable snapshot becomes a presentation
baseline in online, LAN and practice. Old deal motion is cleared and a pre-pause
card selection or active cut drag cannot carry over; no action is confirmed or
sent. A newly observed pending cut can still arm its future animation. This is
not a network recovery action and does not change host or server deadlines.

## Royal Legacy award planning (S08-W03-T01)

The internal award planner accepts only an authoritative final ranked outcome and a
focus snapshot taken at MatchStarted. For an eligible winning account from the four
original humans, it proposes at most one not-yet-owned piece in the locked collection
revision, in published order without randomness. It cannot grant currency, transfer
pieces, accept client results, or publish a catalog. Collection publication and
participation thresholds are not selected here. The future adjudication adapter must
commit unique match/player and player/piece records atomically before issuing any
reward, keep historical revisions, and handle review reversals as explicit compensation.

## Royal Legacy lobby preview (S08-W03-T02)

The read-only Legacy gateway links to distinct Crown and Hall previews, built in
Persian or English on first open. Returning restores focus to the selected card.
Hall decoration does not represent named collection entries, progress or locks;
both views explicitly say progression and rewards are not live. No snapshot read,
Focus or Claim action, or royal catalog is activated by these views.

The Unity dashboard opens a Persian/English preview for The Broken Crown and Hall
of Forgotten Kings. This overlay is distinct from the dashboard, blocks background
input and returns focus to the entry button. It is story-only: no fabricated piece
counts, rank, balances or claim actions. Live content, progress, reward claims and
the official ranked result integration remain separate work.

The Royal Legacy preview also opens an explicitly labeled Editor rehearsal
with local sample records. It covers Focus, all four collections, a sample
win, skippable restoration, a pending and resolved cosmetic claim, showcase
visibility, two read-only sample seasons, and the secret-room symbol puzzle.
The rehearsal supports Persian and English, logical focus order and Unity
accessibility nodes. Screen reader and low-end device acceptance are pending.

## Academy Classic rules reference (S06-W03-T03)

The offline-capable Academy menu links to a Persian/English guide to Classic v1:
5+4+4 dealing, choosing Hokm, following suit, trick resolution, and 7-point
match scoring including sweeps. The guide cannot issue game commands; it closes
back to Academy with focus restored and does not change any rule. Replay and
visual acceptance remain separate work.

## Persian match status presentation (S06-W03-T01)

The shared Unity match view reads the current seat snapshot for round, team scores,
trick totals, selected trump, seat counts and the completed-trick and final-result
labels. Persian is selected through the existing lobby preference. The bounded
pre-shaped status atlas contains words and Persian numbers 0–31, composed in RTL
with explicit team numbers; missing/out-of-range crops fall back to the English
line. No dynamic shaping package or gameplay dependency is introduced. The atlas
is reproducible using `tools/generate-match-status-atlas.py` with Pillow/libraqm and
Noto Sans Arabic Regular (SIL OFL 1.1); only rasterized labels are distributed.
The private hand keeps exactly the same legal-card checks and confirmation action,
with high-contrast suit colors, muted unavailable cards and a gold selection border.
Each Persian hand row now reads right-to-left, with the short final row anchored
to the right. Offline Academy arrows follow the mirrored screen direction and
skip illegal cards as before; confirmation still takes a separate Enter press.
Only visual slots and keyboard navigation change, not the underlying hand order.
No backend, card IDs, RNG, rewards, or snapshot contract change. Editor/device
visual and touch acceptance is still pending.

## Unity online connection display (S04-W02-T03)

The match shows live, HTTP fallback, or paused/synchronizing status next to
the active table rather than below the hand. The approximate cut/turn countdown
uses the latest received deadline and is hidden when room authority is stale.
Persian and English share the same state and no server deadline, command gate,
seat assignment, or reconnection behavior changes. Editor/device acceptance
remains pending.

## Unity profile badges (S06-W02-T03)

The match and online profile editor share one header for the current avatar,
nickname, account level and reputation. Each stat appears only after its own
authoritative response. The default guest label and stat badges use shaped
Persian labels and Persian digits in the RTL layout; the same data is used in
English. Player-entered nicknames are retained as stored and do not render
rich text. The profile preview is not a wallet or rank display. Editor visual
and mobile acceptance remains open.

## Unity own-account behavior and appeals (S04-W03-T02)

The profile's bilingual behavior panel distinguishes recent explicit leaves
from automatic turns, which do not raise the review tier. An appeal requires
a separate confirmation after choosing a reason. A successful response marks
the appeal received, not adjudicated; failed requests can be retried. Server
authority, eligible events, timing, tiers, and sanction policy are unchanged.

## Offline practice review explanations (S06-W03-T03)

After an offline practice match ends, the two-round history explains why the
recorded winning card won a displayed trick: highest trump, or highest card in
the led suit. The controller retains only the four observed public plays, the
recorded winner, and the trump for that round. Unobserved tricks stay gaps.
No in-progress hints, hidden-hand inference, account XP or rule changes.

## Unity free-room waiting lobby (S06-W02-T01)

A fresh, unstarted free room shows the server's joined-seat count and
the existing invitation code in Persian or English. Copy is player-triggered
and includes only the invite code; the app does not send an invitation or
copy a credential. The panel is hidden on stale state, after start, and in
practice. The same join API accepts a pasted room code after trimming
surrounding spaces. No rank, room authorization, route or server changes.


## Unity card-back comparison (S06-W04-T04)

Local play options show Classic and Lapis side by side through the same opaque
painter that draws the in-game backs. Tap either preview to persist that choice
on this device. The active choice has a text marker as well as a visual marker;
the options use the same local value in Persian and English. Rendering still
has no card identity, RNG, advertising, purchase or ranked input. No sponsored
snapshot is activated and Unity visual acceptance remains pending.


## Unity practice difficulty and bot control (S05-W02-T03)

The match shows the actual practice level in English or shaped Persian: local
selection offline, latest authoritative room difficulty online. LAN reports
replacement bots with the table's seat numbers and the existing Intermediate
level. For online seat handover, a stale snapshot shows a synchronizing state
instead of presenting old bot ownership as current. Leave and reclaim use the
same authoritative command gates and confirmation workflow. No difficulty,
replacement rules, timeout, protocol, or backend change.


## Unity read-only table reaction preview (S09-W03-T01)

A player may open a bilingual preset preview while waiting in a fresh free
room. Only that action fetches the public catalog, without a bearer token,
room code, or player data. The client matches revision v1 and its exact
five preset IDs and kinds before showing the bundled translations and
sticker names. Unsupported or unavailable catalogs show an explicit retry
state, not guesses. These are noninteractive labels; the preview hides
when play starts. No send command, chat event, text entry, bot trigger,
or change to the server's disabled delivery policy.


## Unity local pairing input (S05-W01-T01)

Local join accepts the decimal digits produced by Persian and Arabic keyboards
in the host IPv4 field and private seat code. The launcher converts only those
digits before calling the existing local-address and exact-code validators.
The code is masked by default, reveal is optional and reset on submit or
leaving the form, and early connection failure points to the shared-router
fallback if the hotspot isolates devices. This does not change peer pairing,
permissions, scan for hosts, or send a code outside the existing connection.

## LAN seat reclaim (S05-W01-T02/T03)

After a guest disconnects, its seat is temporarily controlled by the local
replacement bot. A new connection proving possession of that same seat's
private pairing code may reclaim it; a simultaneous second controller cannot.
Reclaim increments the host's command version before publishing the new seat
mask and a fresh seat-private state or pending-cut view. A newly paired client
may accept that first view at the welcome version, including an in-progress
round; subsequent views remain monotonic and a later round still requires a
new cut announcement. The current turn deadline is not reset by reconnect.
No host migration or Android device acceptance is implied.

## Ranked season summary contract (S07-W02-T03)

The internal read-only season mapper projects the player's cups and league from an
already scoped ladder row and its corresponding league policy. When a complete
committed history is available, it reports result count and net cup movement for
that account and season. Missing history stays unknown and invalid, duplicate or
cross-account history is rejected. Cup movement is not treated as a win count.
The mapper adds no database reader, endpoint, player lookup or ranked activation.

## Internal ranked rating history contract (S07-W02-T02)

The versioned quarter policy now has a matching, immutable rating receipt
shape for one already-adjudicated ranked match. It accepts a canonical
calendar window assigned by the trusted caller, the policy version, and
four distinct players' before/after cups. It does not choose which season
owns a cross-quarter result or compute cup amounts. An exact whole-batch
retry is distinct from a partial batch, an altered result ID, or conflicting
cup or policy data. The future database adapter must read by match across
seasons and commit all four history rows and ladder changes atomically
under the same concurrency guard. This change adds no database tables,
result writer, public ranked route, reward, or production activation.

The future persistence adapter also checks all four transaction-locked ladder
rows against the receipt's assigned season, account and before-cup count before
any fresh insert. Missing, duplicate, stale or cross-season ladder rows fail
closed rather than initializing or overwriting a balance. An exact historical
retry still does nothing even if later matches changed current cups. These are
pure write preconditions; database locks, atomic history/ladder writes and
concurrency acceptance remain open.


## Unity online practice rematch (S06-W03-T03)

A fresh, finished online Academy result can open a new independent practice
room using its last server-confirmed difficulty. One explicit action uses the
existing room creation endpoint and current account session; no profile rewrite,
guest recreation, automatic retry, score carry-over, or XP prediction. The
finished room remains visible if the new room isn't confirmed. A confirmed room
resets visual table state and resynchronizes using the regular room handoff.
Offline, free, and ranked flows are unchanged. Unity Editor visual and network
acceptance remain open.

## Internal post-match decision observations (S11-W01-T01)

A trusted caller can reconstruct the decision inputs for one seat from a
complete validated replay, with no records returned unless the game finished.
Version 1 copies only that seat's hand and legal choices immediately before
each manual trump selection or card play, along with known trump and the
public card plays that preceded it in that round. A timeout is not scored as
that seat's choice; an auto-play card enters only subsequent public history.
The chosen value is separate from the observation. No seed, hidden hands,
undealt deck, future actions, or result enters the observation. The existing
restart replay does not collect these records. There is no live analysis,
storage, API, model, or report authorization in this slice.

## Online Academy trick review (S06-W03-T03)

Once an online practice game ends, the result can show the current and previous
round's captured tricks and why the recorded winner won. The client samples
only the fresh public last-trick fields it actually receives for that room.
Skipped snapshots leave explicit gaps; no guessed cards, hidden hands, or
server replay request. The bounded in-memory review resets when leaving or
starting a fresh room. It is not shown during online play or in free or ranked
games. The server and XP history are unchanged. Editor/device acceptance is open.

Finished practice review reports captured tricks against the latest authoritative
reported count and warns when the final count was not observed. Captured-only
jumps skip gaps without recreating them; ordinary navigation still exposes each
gap. Public trick seat order, card uniqueness and reported winner are checked
against shared rules before retention. No hidden hand or live analysis is added.

## LAN guest command envelope (S05-W01-T03)

The paired guest channel accepts only a single well-formed ping, cut, trump or
play command. Authority-only fields, claimed seats, conflicting card/suit/cut
fields and out-of-range payloads fail closed before any rules mutation. The
host still binds each peer to its authenticated seat, checks action version
and the deadline, and sends only the seat-specific snapshot. The existing
HKM-LAN/2 encrypted transport and guest command format are unchanged.

## Deterministic bot choices (S05-W02-T01)

All three levels resolve equal card ranks using one canonical CardId tie
break independent of private hand presentation order. Hard training considers
publicly observed failures to follow a suit as a void/ruff-risk signal and
prefers a controlled non-trump without that observed risk. When the partner
is winning it avoids discarding a controlled non-trump if an unprotected
non-trump is legally available. At six won tricks, Hard may cover a partner's
vulnerable non-trump with the smallest controlled card of that suit when
only one opponent remains and there is no observed ruff risk. This only uses
the public trick count and card history; it does not predict a private hand.
The authority records each seat's visible failure to follow in a four-element
bitmask for the current round. A seat snapshot copies that public observation,
so Hard can account for an observed void after later tricks replace
`lastTrick`. The mask resets at the next round and is derived during replay
from legal public plays. It contains no opponent hand, deck, or seed. An older
snapshot without the mask retains the last-trick fallback; a void is a risk
signal, not proof that the opponent holds a trump.
The heuristic is bounded to the acting
seat's hand, legal options and public cards; it does not infer opponent
hands or guarantee a win. Rules, rewards and difficulty IDs are unchanged.

## Internal sponsored skin placements (S10-W02-T01)

A match-scoped presentation snapshot accepts four distinct table seats and
only caller-approved skin/campaign candidates. A seat using its own skin or
occupied by a bot takes no sponsor slot. An eligible seat can contribute at
most one placement, so there are at most four, ordered by seat number. A
placement is not proof of rendering or a billable impression. This contract
does not select campaigns, grant items, send telemetry, charge sponsors, or
affect any rule, shuffle, MMR, account or live game view.

## Post-match card baseline (S11-W02-T01)

Internal research code estimates the partnership's **current round** win rate
for every recorded legal card using the same 128 sampled worlds. Worlds are
uniform over allocations consistent with the actor's current hand, public
played cards, remaining seat sizes and publicly observed follow-suit voids.
The rollout plays the lowest legal rank with a stable card-ID tie-break
using shared Classic rules. It is not a calibrated model of other players,
a match-win estimate or a trump-selection scorer. Each card's model estimate
has a Wilson interval; a simultaneous bound on paired differences covers the
sample-selected best vs. the recorded choice. These bounds describe sampling
noise, not model bias or the player's actual ability. Unsupported or
inconsistent observations return no estimate. No endpoint, report delivery,
live integration, persistence or hidden hand serialization was added.

## Sponsored tournament admission (S10-W03-T01)

Internal admission evaluation takes a published, event-versioned policy and
trusted, account-bound eligibility and roster snapshots. It checks the
registration window, age/region eligibility attestations, configurable minimum
level and fair-play credit, and capacity. It returns explicit rejection causes;
an existing registration returns the same ID without consuming a second seat.
Only a version-bound seat **proposal** is produced for new applicants. The future
writer must recheck the window and both revisions and reserve capacity and
account uniqueness atomically. No age or region identifiers, fee, payment,
prize, currency, RNG or MMR enter the contract. No event, public endpoint,
registration store, bracket, operator control or legal prize approval is added.

## Keyboard card selection in offline Academy (S06-W01-T01)

Left and right cycle only the currently legal cards in their displayed order.
Once selected by keyboard, a separate Enter press and release confirms through
the same callback as the on-screen button. Escape clears the selection. A
turn or legality change clears the armed action. Motion settings and review
suspend the shortcuts. The Persian and English hints use the existing light
presentation path; no authority, LAN or online behavior changes.

## Post-match trump baseline (S11-W02-T02)

The versioned decision observation includes the two public match scores as they
stood before the choice. The research model conditions only on the hakem's five
cards and those scores. It completes 128 independent synthetic deals and uses
the same hypothetical deals for all four suits. It simulates the match with
the shared 5+4+4 deal order, Classic scoring and next-hakem rule. Subsequent
hakems choose using only their synthetic initial five; the common card
baseline plays lowest legal rank. Estimates and per-option Wilson intervals
describe that policy, not calibrated match odds or player ability. The
finished replay is the only collector, and actual future deals, choices,
outcome and seeds are not used in the model. No live or public report, storage,
endpoint or UI is enabled by this change.

## Bounded post-match decision worker (S11-W03-T01)

An internal in-memory queue accepts only pinned, bounded match/seat work
tokens. One worker verifies the replay is finished before running either
model; admission does not read the replay or perform simulations. Outstanding
jobs are deduplicated by match and seat, and a full queue refuses more work.
The worker releases its reservation on completion, failure or cancellation.
A decision budget produces several chronological samples and reports totals
rather than implying full coverage. Results include model estimates, not
card IDs, replay secrets or private hands. This primitive is not registered at
startup, called by live match processing, persisted or authorized for client
use. A later producer must prove account-to-seat binding and a finished
sequence, and supply a bounded replay reader; reports need a separate ACL.

## Offline Academy turn lesson (S06-W03-T03)

The offline table explains the first five at trump selection and, on the
player's own turn, distinguishes leading, following the led suit, and being
void in that suit. The follow/void lesson derives from the exact shared Core
legal-card list already used for the buttons. Both languages give the rule
without ranking cards or reading another seat's hand. No prompt is added to
LAN or online/ranked play, and controls and game state are unchanged.

## Device-only table felt (S06-W04-T04)

A bilingual setup preview selects classic green or deep lapis separately
from the card-back preference. Unknown device preference values fall back
to the original green. Only the cached perspective felt texture uses the
chosen palette; it rebuilds on the first draw or palette change. Card
faces, text, selection outlines, placement, hit areas and rules retain
their existing rendering and behavior. No match/room state, sponsorship,
checkout, ownership, seed or random source is involved.

## Consistent own-account behavior evidence (S04-W03-T02)

The existing review endpoint reads the 30-day count, ordered incident page,
and appeal flags within one PostgreSQL statement. The review tier still
uses all distinct matches with an explicit leave, independently of the
100 displayed rows. Automatic turns remain context, not intent; Academy
practice remains excluded. Account filtering, appeal writes, tiers, and API
shape are unchanged. No dispute resolution, sanctions, economy, or ranked
policy is added.

## Local-table connection feedback (S05-W01-T01)

The LAN guest distinguishes reaching the device from waiting for proof of
its private seat. An unconfirmed seat is not diagnosed as an invalid code.
A device that could not be reached keeps the router/hotspot fallback. During
the attempt, cancel returns to the local setup with no retained seat code.
The diagnostic uses a local transport flag only; it is not transmitted,
never grants authorization, and does not change handshake, seat validation,
timeouts, commands or the terminal handling of an already paired guest.

## Academy history XP explanation (S03-W03-T03 / S06-W03-T03)

The existing private round history has an additive XP state. A positive
ledger entry is recorded; for a zero, the account's authoritative seat
eligibility distinguishes ineligible from no XP recorded. The result
does not infer a daily-cap explanation from today's configuration. The
Persian and English history labels accept the new states and preserve
the numeric display against older servers. No award, claim, caps, limits,
ledger mutation, cross-account information or LAN results changed.

## Starter credit confirmation in Academy (S03-W03-T02)

The bilingual client separates eligibility, an in-flight request, a
server-confirmed credit and an unconfirmed response. A timeout does not
imply success or failure of the ledger write; refreshing reads the
authoritative account status. Confirmed credit remains separate from the
coin wallet. The existing claim endpoint, account/request generation,
idempotency, prerequisites and reward amount do not change.

## Wallet immutable receipt contract (S08-W01-T01)

The pure receipt planner accepts pre-authorized soft- or hard-currency events
with stable globally unique evidence keys. It detects exact retries and
conflicting reuse, checks arithmetic and nonnegative balances, and plans an
auditable full inverse of a uniquely committed original posting at most once.
A future transaction adapter must lock the evidence and wallet and enforce
persistent uniqueness and atomic append/balance update. Trusted authorization
must bind the exact posting or correction to its canonical evidence; this
contract does not authenticate an event, authorize awards, initialize balances,
issue currency, spend, purchase, or expose an API or database migration.

The S10 sponsored-skin snapshot now exposes a pure accounting decision for separately
verified render observations. A receipt is bound to the approved match, seat, campaign
and exact skin; the stable write key is (match, seat, campaign). Eligibility is frozen
by the snapshot, so personal equipment and bots cannot produce receipts. Exact replay
is a no-op; invalid observations, invalid/duplicate committed history and over-cap
history fail closed. At most four eligible receipts per match can exist, and the
caller must read complete committed history and atomically apply new receipts under
a per-match transaction with persistent unique-key enforcement. This is not a
render-verification facility, campaign grant, billing integration, telemetry nor
a public API; those are not activated by this contract.


## Realtime client recovery and bounded backpressure (S04-W02-T01)

The online Unity transport holds one replaceable pending full state and a
coalesced cumulative ACK per WebSocket connection epoch. A single writer
serializes heartbeat and ACK with a bounded send deadline; connection attempts
have a deadline and unstable links back off. On disconnect, the epoch's queued
state and ACKs are discarded and its writer finishes before the next connection.
Unity rejects stale transport epochs and negative state versions, invalidates
HTTP freshness and the deal-presentation baseline on observed epoch change
(including a reconnect between two polls), and obtains a fresh private snapshot
before accepting new commands. A pre-reconnect HTTP refresh cannot qualify as
fresh state for the new epoch. The existing authenticated, seat-private server
contract and authoritative HTTP mutations are unchanged. Editor/network/device
acceptance remains pending.

## Ranked behavior evidence ledger contract (S07-W03-T01)

The internal receipt planner allows one immutable authoritative match-outcome
fact per ranked match/account and one independently verified report fact per
canonical adjudicated case. Recorded explicit leave, verified human completion,
and neutral interruption are distinct facts, not scores; automatic turns or
transport failures alone cannot prove explicit leave. A trusted independent
reviewer can append an audited void correction tied to the exact original
fact, without deleting it or fabricating completion. Exact retries are no-ops;
duplicate, conflicting or orphaned history fails closed. A future transaction
adapter must read the entire canonical key history, serialize writes and
enforce uniqueness; callers must verify ranked eligibility, evidence attribution,
and reviewer authority before constructing receipts. No DB migration, UI,
sanction threshold, currency, MMR, queue or live behavior-policy change is
introduced by this reference contract.


## Round event metadata contract (S02-W07-T01)

An internal first-version envelope describes a committed round event with match
and match-scoped round number, stable committed event ID, sequence, schema/state
version, immutable ruleset, UTC timestamp and explicit visibility. It recognizes
only known public audit event names and fails closed on malformed metadata.
The authority/replay caller must supply the event's actual round context; round
boundaries cross-check the existing committed value. A future private packet
may attach separate seat-specific metadata to the corresponding committed deal
cursor, without advancing the authority state or reusing the public event ID.
No event payload, card, hand, RNG material, proof object or account ID enters
this metadata. It is not an authenticated projection, delivery route, serializer
for the current WebSocket, or migration; private packet payload binding,
transport activation, durable uniqueness and end-to-end authorization remain
future work, pending S04-W02-T03 acceptance.


## Round proof envelope validation (S02-W08-T01, preparatory)

The existing server-internal encrypted E-04 proof and sealed pending-cut
records now validate canonical lowercase 64-character commitment, positive
round, nonempty match identity, supported algorithm/cut for round proofs,
and exact 12/48/16-byte nonce/ciphertext/tag before decryption. Pending-cut
AAD additionally validates its cut context and nonnegative state cursor.
The previous V1 associated-data bytes and storage format are unchanged, and
plaintext scratch buffers remain wiped even if copying fails. The existing
replay verifier still compares the cut metadata with committed events; V1
AAD itself does not authenticate the cut index. No new key format, migration,
public reveal, authorization route, logging of private data, or claim of
completed audit/reconnect acceptance is introduced by this validation slice.


## Public OTP preserves profile data (S03-W01-T01)

A successful production phone challenge attaches/verifies the phone and
issues a bearer for the same account without editing the independent profile
nickname, normalized uniqueness value or version. The response obtains the
existing nickname transactionally; an account without a prior public profile
edit retains its generated Guest-* label. This avoids newly copying login
phone numbers into public display names. Existing stored nicknames are not
rewritten by authentication. The isolated fixed-code Development prototype
is unchanged. CI's synthetic IPPanel handler and PostgreSQL fixture assert
existing custom and newly generated nickname preservation; handset delivery
and full identity acceptance remain separate.


## Adaptive profile header (S03-W02-T03)

The existing reusable avatar, nickname, level and reputation badges retain a
68-unit header height. At constrained widths of 280–519 units, when both
authoritative stats are available, their badges stack vertically in one column
instead of squeezing the nickname; RTL mirrors the columns. Wide headers,
offline guests and partially loaded profiles retain the one-row layout. The
nickname label now measures the available space and uses a text-element-safe
ellipsis when needed, retaining the complete unmodified name in its tooltip metadata
and profile editor. Nickname shaping and actual Editor and device acceptance
remain pending. No identity, XP, reputation, or rank data changes.


### Typed round-deal projection preparation (S02-W07-T02)

The internal round-deal projection now has separate types: the public payload
contains only the committed metadata and approved count-only cursors (20/36/52)
and packet counts (5/4/4); it retains no reference to a hand or authority
snapshot. Private projection requires the server-resolved match and seat, the
exact current committed event, and an authority-signed snapshot for that seat
at the packet boundary. It copies only the newly dealt cards in the seat's
insertion-order hand, validates count, card uniqueness/range and pre-play
phase, and rejects cross-match/seat, stale, malformed or tampered input.
A domain-separated delivery ID derived from the public event/round/match and
seat is stable on retry, but is not an authentication credential or a durable
deduplication ledger. The future caller must hold the authority lock and resolve
membership from authenticated server state; the private packet must never be
routed to broadcast subscribers. This is preparation only: no live integration,
route, transport mode, DB migration or change to the current snapshot protocol.
Exact packet capture for a multi-transition atomic commit, persistent delivery
uniqueness, and S04-W02-T03/T01 acceptance remain open.


## Canonical round event hash chain (S02-W08-T02, preparatory)

An internal V1 hash chain consumes only already committed public-event values
with authority-supplied match/round context. It validates recognized event
kind/actor/value shape, immutable ruleset, positive contiguous sequence matching
state version, unique event IDs and nondecreasing sequential round context.
Timestamp inputs are exact committed UTC values. The genesis digest is scoped
to the match and ruleset. Each link contains `prev_hash` and `event_hash`; SHA-256
binds the preceding digest and all canonical event metadata including actor,
public value, match/round ID, stable event ID, sequence, schema/state version,
UTC timestamp, ruleset and public kind/visibility. The V1 encoding uses distinct
NUL-terminated ASCII genesis/event domains, raw digest bytes, RFC 4122 GUID bytes,
big-endian integers, length-prefixed UTF-8 strings, UTC ticks, explicit stable
enum IDs and a public-value presence byte. A future store must hash the timestamp
at committed database precision; hashing a pre-write timestamp would be unsafe.

The input has no seed, deck, hand, private packet, account ID or checkpoint
roster. The deterministic checkpoint contains only match ID, state cursor and
last event digest. Verification recomputes the complete ordered prefix through
an independently trusted checkpoint at the exact cursor and compares every
stored link. A retained old anchor verifies only its prefix; it does not prove
freshness. An attacker controlling the database can coherently rewrite
unanchored history, hashes and checkpoint together. Independent trusted anchor
custody and persistence, atomic linkage to the existing checkpoint/event store,
replay legality, independent authorization and audit-reveal policy remain
separate work. No new DB column, migration, key, wire message, public endpoint
or activation is introduced; S02-W08-T01 and S02-W07-T04 acceptance remain pending.


## Guest session rotation on verified upgrade (S03-W01-T01)

The public OTP verifier now locks the target account row after a valid one-time
challenge and reads whether it is still a guest before changing its identity.
Only the successful guest-to-permanent transition revokes active pre-upgrade
bearers for that account; the revocation, issuance of a fresh bearer, account
confirmation and challenge consumption share one PostgreSQL transaction.
A subsequent login to a verified account preserves pre-existing verified
sessions. Profile, XP, consent and unrelated accounts are unaffected; the
Development-only demo path is unchanged and no migration is required.
The guarantee applies to subsequent bearer validation/connection attempts;
already authorized in-flight requests and existing sockets are not
retroactively terminated by this transaction. Ongoing WS session validation
and real handset receipt remain separate acceptance gates. CI fixtures use
a synthetic IPPanel handler and isolated PostgreSQL data.


## Localized, exact-value profile badges (S03-W02-T03)

The reusable profile header now treats an unloaded or out-of-domain level
and reputation as independently unavailable, rather than fabricating a level
of one or a score of zero. An authoritative zero reputation remains visible.
Invariant numeric formatting preserves magnitude; Persian mode uses Persian
digit glyphs in both the text fallback and atlas composition. The atlas
retains its existing behavior for other callers, while profile badges opt
into a scale floor and split into a label and an exact-value row when the
combined line is too small. Measured fallback text stays within its frame;
an ellipsis and full-value tooltip avoid displaying a misleading partial
number when even the smallest exact line cannot fit. No rank, XP, reputation
or identity data is altered. The isolated CI fixtures cover formatting,
token order and independent visibility; actual Editor rendering, Persian
font coverage/shaping, tooltips and mobile acceptance remain separate.


## Fail-closed audit reveal eligibility (S02-W08-T03, preparation)

The internal metadata-only gate binds a specific authenticated-auditor grant
to the requested match and round, exact trusted checkpoint, and current
evidence revision. It requires a separately verified replay of a definitively
closed round, explicit end of resumability and explicit absence of an open
review/case. Unknown/absent/mismatched facts deny, without returning seed,
nonce, hand, proof bundle, or detailed refusal reason. The complete public
event prefix is checked against the independently trusted checkpoint, and the
closure attestation is reconciled with its exact unique start/close boundary,
action ID, sequence, and basic completed-trick count; continued card play,
duplicate closure or reopened game transitions are denied. A canonical hash
chain alone is not replay proof or permission.

This gate is preparatory: authority-side authenticated auditor ACL, trusted
current anchor custody, replay attestation and atomic capture of review and
resume state are still prerequisites. A future caller must hold a consistent
authorization/evidence boundary through any subsequent secret read and apply
the existing proof-expiry check. The existing internal proof reader/recovery
path and encrypted V1 format have not been changed. No new route, public
reveal, key, database migration, live disclosure or acceptance claim.


## Profile callback boundary on identity replacement (S03-W02-T03)

The profile snapshot's two authoritative versions still order successful reads
and saves within a bearer generation. An account ID alone is not a sufficient
callback boundary: a verified upgrade may keep that ID while replacing its
bearer and clearing displayed data. The Unity guest/profile requests now capture
a separate identity generation and reject superseded callbacks before parsing
data, modifying status or invoking success/failure continuations. Level and
reputation retain their independent request generations and apply the same
callback guard before any status update. Replacing the identity cancels a
pending guest continuation or a practice start still awaiting profile save;
it does not unlock a practice creation request already sent to the server.
The new bearer performs its own profile/HUD reads. This does not revoke an
already authorized server request or change any server/session policy.
The pure identity-generation regression is part of existing smoke CI;
Unity Editor acceptance, including overlapping profile operations during a
verified upgrade, remains a separate deferred check.


## Statement-bound session management authorization (S03-W01-T02)

Session listing and explicit revocation now revalidate the calling bearer
against its active account and unexpired/unrevoked session in the database
statement that reads or mutates the target sessions. An account ID resolved
by the route's earlier validation is not independently sufficient authority.
Listing returns only the same account's unexpired, unrevoked sessions, puts
the authenticated current session first, and treats an invalid caller as
unauthorized, never as a successful empty list. Revocation distinguishes
invalid caller (401) from an unknown, expired, revoked or foreign target
(404) and only changes one owned active target (204), including self-revoke.
The five-minute access timestamp update also checks account status and
expiry. No schema, stored credentials, consent policy, device identifier
semantics, session lifetime, or OTP-provider configuration changed. This
closes a gap between the route's authorization and the later SQL statement;
it does not cancel requests already executing or established WebSockets.
Isolated synthetic PostgreSQL fixtures exercise revoked/expired/foreign/
missing callers, restricted accounts, target ownership, last-access
throttling, and self-revocation. Real user acceptance remains deferred.

## Room wire privacy regression drill (S02-W07-T04)

The existing isolated Compose/API CI drill now exercises both HTTP state and
fresh WebSocket handshakes with absent, forged, non-member/cross-room and
revoked synthetic bearers. A second synthetic account owns a practice room
before logout to distinguish authorization failure from revocation. Deliberate
seat/account claims in HTTP query, WebSocket query and ping never select a
different seat; only the server-resolved room membership is authoritative.
The fixture checks the current production serializer's allowlisted envelope,
room, proof and playing-card fields at pending CUT, initial deal, full deal
and reconnect boundaries; verifies 52 distinct cards across four own HTTP
hands, and compares WebSocket hand values with the authenticated HTTP hands.
Refusal responses are checked for a generic/empty body without emitting
tokens, cards or proof values to CI output. No backend or live protocol
behavior is changed by this test-only slice. Existing open WebSocket session
revocation/expiration during an already-authorized connection, actual device
acceptance and full S02-W07/S04-W02-T03 integration remain open; this fixture
does not claim those guarantees.


## Deterministic audit replay verifier (S02-W08-T04)

An internal typed verifier reuses the authority's versioned recovery engine and
approved E04 shuffle, commit context and Fisher–Yates implementation. It
compares the proof commitment in fixed time, checks the recorded selected cut,
and independently derives an explicit fallback cut from the HMAC fallback
stream. A jointly changed recorded fallback cut and proof therefore fails
before dealing. For staged deals it verifies automatic trump against the
Hakem's first five cards and the approved suit tie-break. An incorrect
automatic choice yields `FallbackTrumpMismatch` without returning the hand
or expected suit. The strict verifier also requires implicit legacy cuts to match
the deterministic fallback; historical replay without provenance still uses
its stored cut for recovery compatibility. The verification cursor checks the
52-card permutation and each reconstructed seat packet against the exact
approved 5/4/4 offsets and cursors 20/36/52, and remaining replay validates
legal moves, scoring, closure, event sequence and IDs. It clears temporary
proof/packet copies. No RNG or deal rules change.

The operator-only container `--verify-audit <match-id>` invocation emits a
redacted result with format, success/failure code and progress counters only.
An unusable proof/configuration/store emits a generic redacted failure and
nonzero exit status. No cards, seed, nonce, deck, commitment, account ID or
exception detail is returned by this command. It is not a public HTTP/WS
route. `Verified` refers to consistency of the supplied committed prefix;
`AllRoundsClosed` is distinct and does not prove resumability has ended or
that release is authorized. Reconstructing
seat packets verifies authority replay, not what was historically displayed by
clients. Explicit manual cut provenance relies on the recorded event and its
trusted anchor; rewriting both event and proof together is not detectable in
all cases without an independent anchor. Tests/acceptance of the new verifier
are deferred.

## Audit proof storage and disclosure (S02-W08-T01/T02/T03)

The audit key protects seed and nonce with AES-GCM. The round store
derives the deck and hands in memory from the authenticated proof and
accepted event sequence. The shuffle clears transient proof material and
its temporary deck buffers. Durable events carry public values, with
chain links and the head written in the same transaction. The database
chain requires an independently held checkpoint to detect privileged
rewrites of both events and links.

Recovery and verification use authority-internal reads. The closure-only
proof reader has been removed. The separate metadata gate requires a
current auditor grant, anchored closure and replay, ended resumability,
and confirmation that there is no open case. Providing proof disclosure to
players or auditors remains dependent on a trusted grant and case source,
independent checkpoint custody and an atomic release policy. Read expiry
does not establish cryptographic erasure of stored proofs or backups.

## Future entropy assessment (S02-W08-T05 — approval pending)

The V1 commitment can prove consistency for a disclosed round. Evidence
about seed selection or selective abort requires a record of attempts fixed
before the outcome is known. Assign an attempt ID to each roster and ruleset,
record the allocation and commitment to an independent append-only log,
and reconcile the resulting entries with completions and aborts.

| P2 option | Benefit | Decision needed |
| --- | --- | --- |
| Multi-party commit/reveal | Entropy can include input committed by independently operated participants. | Fix the participant set, canonical transcript order and deadlines before collection. Specify what happens on withheld reveals. The last revealer can still choose whether an attempt proceeds. |
| Precommitted salt and future beacon | A fixed, future pulse makes it harder for the authority to choose a seed after seeing external entropy. | Commit the attempt, salt and exact future pulse identity before publication. Verify beacon identity and proof, and specify a bounded outage policy. A public pulse alone cannot keep the live deck private. |

A future protocol needs a versioned transcript, a hidden contribution while
the round is live, an independently recorded terminal outcome for each
attempt and deterministic replay vectors. Compatibility, latency and outage
behavior require review. Both options are pending owner approval under P2.

## Committed deal packets in authorized seat snapshots (S02-W07-T01/T02)

The existing authenticated room read and WebSocket state push now include
additive `publicRoundDeals` and `privateRoundDeals` arrays. Membership is
resolved by the authority, not by a client-supplied seat or account field.
The public array contains only the committed metadata, cursor and counts; the
private array contains only that member's newly dealt packet, parent event ID,
and the seat-specific metadata. At the exact committed initial deal boundary,
the authority produces the five-card packet. Atomic staged trump commits the
second and final events in one transaction: the projection validates the
signed final snapshot, exact committed cursor and contiguous staged
trump/second/final events before slicing the two four-card packets from that
seat's 13-card insertion-order hand. It does not fabricate a historical
signature. These packet IDs are deterministic per committed event and seat,
so repeated reads can deduplicate without mutation. The arrays are empty at
non-deal boundaries, pending Cut and legacy snapshots without explicit deal
events. The existing full signed seat snapshot is still authoritative for
reconnect and clients that do not consume these additive fields. Broadcasts
build the payload independently for each authenticated seat under the room
lock. No new route, game-rule, RNG, seed release or persistence format was
introduced. The wire privacy CI fixture's allowlist is updated to cover these
fields and their seat/packet boundaries; deferred device/Editor acceptance
and durable delivery acknowledgments are not claimed.


## Established room socket session authorization (S03-W01-T03)

The existing authenticated room socket is now wrapped before registration with
the exact session's bearer hash and the server-resolved account ID. An
established connection does not inherit a different session for that account.
All outbound game state and pong frames pass a fresh read-only SQL check of
active account, unexpired/unrevoked session and account/token binding after
acquiring the write slot. Incoming control frames undergo the same check after
receiving them and before the route acts on their ACK or ping. The room cannot
send an application frame through the unguarded transport. Close frames only
tear down the connection.

Idle sockets check session validity every ten seconds. Each check (including
queue time) has a one-second deadline, one in-flight check per socket, and a
process-wide concurrency limit of 32 socket checks; no positive authorization
is cached across frames. The per-socket control-frame window allows at most 64
inbound application frames per ten seconds, before DB validation; excess frames,
session invalidation or unavailable authorization abort the socket. The
disconnect audit records only a fixed reason category, not tokens, account
IDs, private cards, proof contents, or database error details. No sanctions or
game-control transitions are inferred from these disconnects. Socket cleanup
cancels and joins the idle monitor and bounds the normal close handshake.

Normal wire formats, HTTP rate limits, OTP attempt/cooldown policy, device and
session lifetimes remain unchanged. A frame whose authorization succeeded
before revocation committed can still be in flight; a DB check started after
revocation commits cannot authorize that session. The idle monitor is bounded
to the interval plus check duration under normal scheduling, not a real-time
delivery guarantee. No migration or credential changes introduced. Connection
admission/load/chaos limits and actual handset or Unity Editor acceptance remain
separate deferred verification.

### Academy session continuation (S03-W03-T01, interoperates with T02/T03)

Leaving an online Academy table for the lobby previously stopped and discarded
the entire Unity client. Returning to online practice created another guest
and appeared to lose the previous profile, XP, starter-credit record and
round history. A launcher-scoped runtime memory now retains only the latest
verified-by-the-server account identifier and bearer for the exact original
HTTPS API base URL (loopback HTTP is permitted for the explicitly local
development API). Creating a new client for the lobby's online actions
restores that identity and reads fresh authoritative profile, Academy, Level
and reputation before starting a new practice room. Returning from offline
practice does not authorize an online reward.

The bearer is not persisted in PlayerPrefs or on disk, never sent to a
different API base URL, and is not restored into explicit standalone phone
sign-in. An authoritative 401 during profile restoration marks the retained
session unavailable; ordinary network and server failures leave it available
for retry. The user must choose verified-phone recovery or explicitly start
a separate guest; no silent guest recreation and no transfer of progress.
Successful standalone phone sign-in or upgrade replaces the remembered
identity, and stopped clients still discard late callbacks. Exiting the app
ends this memory; durable secure credential storage, cross-device account
restoration and Editor/device acceptance remain deferred.

The 200 starter-credit receipt, XP eligibility/caps, server transaction,
reward policy, currency separation, match rules and protocol are unchanged.
No new issuance, automatic claim, or repeatable practice coin source was added.

## Transactional event-chain and consistent recovery (S04-W01-T02/T03, S02-W08-T02)

Additive migration 016 installs a per-match local hash head and incremental
public-event links keyed by match/sequence. The recorded match row serializes
event, link/head, proof, XP and checkpoint writes in the same transaction.
The hash uses the timestamp returned by PostgreSQL, not pre-write precision.
A legacy prefix is derived locally on first append (no bulk rewrite or claim
of external attestation); its origin sequence and digest are retained. On
replay, any existing head is checked against the canonical full history and
stored suffix links. Missing/mismatched links or a stale head fail closed.
An entirely legacy match without a head still uses legal replay. The database
head is not an independently trusted checkpoint; external anchor custody and
reveal authorization remain open. An older image that appends events after
chain initialization will produce a stale head on re-upgrade; affected rooms
fail closed rather than silently rewriting integrity history.

The existing schema keys a seat by match and seat number, an event by match
and sequence, and an action ID uniquely within its match. Match creation,
the initial actor lease when enabled, and new human seats commit with the
checkpoint or first event batch. Writes lock the match by ID, mode, ruleset
and expected cursor before changing its roster or events. A conflicting
roster rolls back the transaction. A checkpoint at the same cursor can
preserve a pending Cut with the same commitment and deadline. Replacing
that Cut requires a committed version advance. Startup reads the current
checkpoint, roster, event/proof history and sealed pending Cut in one RepeatableRead
transaction, verifies matching version and resumes the same prepared round.
The directory inventory is only a hint. The restored checkpoint's cut policy
must agree with committed round-start transitions; duplicate/premature round
closures are rejected. No plaintext seed is added to any wire response or
new table. No shuffle/award rules change.

## Authenticated room resume cursor (S04-W02-T02)

An optional afterStateVersion query on the existing authenticated room read
rejects an older snapshot (409) without disclosing historical private cards.
The current bearer and server-resolved membership remain the resume
credential; the cursor is not a credential. The Unity client remembers
the expected seat and highest observed version, sends the cursor on
fresh reads, fences callbacks by room and identity generation and clears
private state before opening a replacement bearer-bound WebSocket. It
requires fresh authorized state before enabling commands. Authoritative
401 stops the session, and missing/foreign room stops the retry loop;
ordinary network interruptions remain retryable. No separate long-lived
resume secret, external storage, or client-selected seat is introduced.

When a player returns to the main menu and opens the online view again,
the launcher can resume its most recent unfinished room. Its runtime
session memory holds the room ID, expected seat and highest accepted
cursor under the remembered API and account. A fresh bearer-authorized
HTTP snapshot must succeed before the replacement WebSocket starts.
Account changes, definitive access rejection and a finished match clear
the corresponding resume point. The entry is scoped to the lifetime of
the launcher and is never written to disk.

## Own-account behavior evidence context (S04-W03-T02)

The existing consistent review query now reports whether an automatic
move followed an explicit persisted seat handover, a subsequent exact
control-epoch reclaim for an explicit departure, and the account's own
stored appeal reason and request time. Automatic moves without handover
evidence remain unclassified; a timeout or disconnected transport is not
treated as proof of intent. Existing review counts, policy thresholds,
rank, awards and sanctions are unchanged. No new punishment or resolution
route is enabled.

## Ranked behavior history projection (S07-W03-T01/T02 foundation)

The internal account projection reads a complete, already authorized
snapshot of committed ranked behavior origins and corrections. Duplicate
origins, duplicate or unmatched corrections, and evidence for another
account make the projection unavailable. A missing snapshot is not an
empty clean record. A correction excludes the exact bound origin from
the active totals without deleting the origin or counting it as a new
completion. The projection preserves interruptions separately from
confirmed leaves and returns counts only, without case/reviewer IDs.

A store, account authorization, policy windows and thresholds, public
appeal or recovery routes, and admission changes are not enabled by
this projection. Counts alone never authorize restrictions or their
removal.

The separate internal recovery projection counts only independently
adjudicated completions for an existing account, decision and policy
version. Completion must be after the decision, before its expiry,
and no later than the consistent snapshot time. Duplicate matches,
foreign evidence and a missing snapshot do not produce progress.
An expired window is distinct from meeting its completion requirement.
No policy values, purchases, appeal resolution or admission changes
are introduced; a trusted caller and durable evidence adapter still
need to be wired.

## Match soft-coin budget (S08-W01-T03)

The internal pre-mint check uses only sanctioned server evidence of a
final free or ranked result with four original human players and no
bot control. Practice, unknown control, and ineligible participation
cannot propose a match coin grant. It checks a complete UTC-day budget
and a separate all-days lookup for that player and match: exact retries
do not create a second posting; changed or inconsistent evidence fails
closed. No default amount or cap is defined, and exhausted budgets do
not limit entry or the number of matches.

This has no route, wallet write, or economy activation. The future
adapter must lock both budget and match keys, read both committed
snapshots, and persist the budget and wallet posting atomically.

## Lucky Card temporary cosmetic claim (S08-W02-T02)

The internal claim preflight uses one already charged cycle and an
approved daily cosmetic pool. A valid proposal binds the account, cycle
and pool and expires exactly 24 hours after claim; a full or closed
pool cannot propose another grant. An exact durable retry returns the
original claim with its original expiry. A foreign claim, duplicate
cycle or disagreement between the two committed snapshots fails closed.

The plan does not choose a prize, consume a charge, expose a route or
activate rewards. A future adapter must bind the policy and hold the
cycle and pool locks through an atomic claim plus inventory grant
with unique cycle identity. A replay is not a new equip right; the
inventory adapter still checks the saved expiry at use time.

## Immutable Royal collection revisions (S08-W04-T02)

The internal publication preflight binds the exact ordered piece IDs,
story revision and cosmetic reward revision to one collection revision.
An exact retry is a replay; changing any of those fields at the same
key conflicts. Availability is separate: paused versions remain
resolvable for existing progress, but cannot be selected for new
Focus via this view. No request guesses a newer revision or falls
back from a paused one.

The view has no default catalog or real names, performs no storage
write, and does not approve any contents, publish, mutate old Focus,
activate a reward, or grant inventory. The future transactional
registry must enforce the same insert-only uniqueness and immutable
referenced story/reward revisions in storage.

## Royal Focus selection and match snapshot (S08-W04-T03/T04)

The internal transition requires the account's expected revision before
changing its one selection. Unknown or paused versions cannot become
new Focus. A same-version repeat of the same selection does not write
another revision; a stale selection is rejected before mutation.

The match-start projection binds the exact Focus version to each of four
fixed accounts, including an explicit absence of Focus. A repeat uses
the committed match snapshot, not newer selections. The future caller
must verify ranked authority and persist the snapshot atomically with
MatchStarted. This code exposes no route, persistence, rank activation,
or grant. Resolving a paused historical revision is not approval to
award anything.
