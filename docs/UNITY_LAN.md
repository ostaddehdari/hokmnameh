# Unity Android and LAN testing (offline)

## Basic setup

1. Install Unity **6.3 LTS** through Unity Hub, including Android Build Support (SDK/NDK, OpenJDK).
2. Open `unity` folder as the project, wait for Package Manager resolution.
3. From menu **Hokmnameh > Setup Build Scene**, click Play to exercise the same shared rules source with three heuristic bots.
4. Change build target to Android, set IL2CPP, ARM64, package name, and confirm Android INTERNET permission. Build & Run.
5. On phone A enable a personal hotspot (no mobile data required for LAN) or connect four phones to the same router. Start `Host local game` on A.
6. On phones B/C/D join A's hotspot. While waiting for players, A sees a bounded list of local IPv4 candidates (private Wi-Fi/Ethernet addresses first; link-local last). Tap to copy the address on the shared network, then use the separate individual private 32-character seat code shared by A; click `Join local game`. Do not share another player's code.
7. After all four join, the host announces the E-04 Cut. The authorized seat cuts, the first five cards are distributed, Hakem selects trump, and the remaining two packets of four are dealt before play.

**Address discovery:** the app takes a local interface inventory on host startup or when Refresh is tapped, not on each render frame. It filters loopback, public IPv4, IPv6, down and known tunnel interfaces, deduplicates addresses, and shows at most eight candidates. This is not a reachability check: if the correct address is absent or unreachable, check the hotspot/Wi-Fi settings and use a shared router. Persian/English copy and fallback hints use `LanDiscoveryFa` (regenerate with `--atlas discovery`). Host-side QR can show the selected local IPv4 as plain text. Open **QR** after selecting an address; a guest can use an offline QR reader if available and copy the address into the host field, or enter it manually. The QR does not include the private seat code, any URL, or any internet request, and does not connect automatically. Share the seat code separately. Selecting a different address, refreshing away a stale address, or leaving the host table clears the QR. In-app camera scanning and device acceptance are not provided by this change.

**Private invitation:** the host may select a displayed local address, then tap
Copy table seat 2/3/4 invitation for the intended guest (or copy the seat code alone
for manual entry). The host is table seat 1. Each guest slot shows whether it
is waiting or paired; copy controls are disabled while the slot is paired.
If a guest leaves before the deal, its controls return after the host releases
the slot. The guest header and cutter prompt use the same one-based table
number, without changing internal seat indexes or the wire protocol. Codes
are not printed on the host's buttons. The guest taps
Paste private invitation; a valid bounded `HKM-LAN1|IPv4|32-hex-code` text
prefills the local fields, with the code masked. An invalid invite leaves
existing fields unchanged. Press Join separately to start the same authenticated
LAN pairing. Only explicit copy/paste actions access the device clipboard; the
app never broadcasts invitations, logs codes, opens a link or uploads them.
Clipboard contents may be accessible to the operating system or another app:
share only with the intended seat and clear the clipboard when finished. Manual
IPv4/code entry remains available if clipboard access fails. Persian labels use
`LanInvitationFa` (`--atlas invitation` with the same pinned Vazirmatn Bold
font used by `tooling/ui/build_lobby_fa.py`). No in-app scanner or QR reachability claim.

**Hotspot note:** Not all Android devices permit peer-to-peer access between hotspot clients. Some isolate peers or assign gateways differently. Test target handset brands and Android releases before committing to this method. Use a normal Wi-Fi router as a deterministic fallback.

## Threat model and missing parts

The current prototype uses manual local IPv4, per-seat random private codes,
challenge-response pairing and authenticated encrypted sequenced frames. It
remains a local engineering prototype, not a production security certification.
There is no host migration. A fresh authenticated client can reclaim its original seat while the original host table is still running; a terminal client cannot be revived. Android
device, network isolation and background/foreground behavior remain to be verified.

Host authority must retain all hidden cards; clients receive only seat-specific state. Local matches never increase global rank, XP or coin balances.

The guest's existing `state` frame ingress rejects snapshots whose ruleset,
shuffle/deal version, seat, commitment, Cut index, phase or 5+4+4 deal cursor
disagrees with the shared Core. It also rejects impossible hand totals,
duplicate or out-of-range visible cards, and inconsistent public trick fields
before rendering or allowing a move. The client cannot prove that an untrusted
phone host shuffled fairly: the commitment and private snapshot checks are
local format/consistency guards, not an independent audit or server attestation.
Physical four-phone Cut, trump and host-loss acceptance is still pending.

## Closing a local table and recovering from failed joins (S05-W03-T03)

When an active host chooses Back, the confirmation states that everyone will
disconnect and the table cannot transfer to another host. Cancel keeps the
current authority running. A disconnected guest sees a terminal screen rather
than stale cards or commands; after a failed pairing the UI offers the local
network/address and private-code checks. Invalid IPv4 or malformed seat-code
input stays on the local options form, and a listener bind failure is also
recoverable there. Successful startup is committed outside the IMGUI pass and
the guest's input code is cleared when the parsed secret passes to transport.
A terminal session discards late inbound frames, with no automatic reconnect or
host promotion. The close/recovery controls honor Persian/English preference
via a small pre-shaped `LanExitFa` atlas; regenerate it with
`tools/generate-match-status-atlas.py --atlas lan --font <NotoSansArabic-Regular.ttf>`.
Other prototype messages are unchanged. Four-device and Unity Editor visual
acceptance are still open; no automatic rewards are created.

## Scoped LAN wire contract (HKM-LAN/3)

All four phones must use the same candidate. The pre-release handshake version
is now HKM-LAN/3: older protocol instances are rejected rather than mixing
unversioned heartbeat behavior with the new client. The invitation text
format remains unchanged. Encrypted messages must be canonical, complete
packet JSON with no unknown or duplicate fields; the private game shape has
its own strict boundary. Heartbeat includes the bound guest seat, exact state
version and replacement mask. Only a matching heartbeat can renew the local
lease; an error is not freshness evidence. A conflicting same-revision private
snapshot or an authenticated but invalid authority packet clears the guest
session and does not trigger host migration. In-process actual TCP tests
exercise invalid authenticated frames and the normal four-seat host pause/loss
sequence. Independent physical testing remains required.

## Visuals

Current `Launcher.cs` renders a basic prototype with Unity `OnGUI`, which is deliberately NOT the target art. Once gameplay passes physical-device testing, replace with UGUI Canvas, card prefab pooling, portrait/landscape layout decisions, 2D URP, DOTween (license and platform review), card animations, haptics, audio and Persian-safe fonts. The 3D arena can be a later phase. Do not spend months on shaders before stabilizing core gameplay.

## Internet test in Unity

Use **Online server (beta HTTP)** in the prototype menu only after the backend is deployed. Create a guest identity, create a free room on phone A, then other phones enter the 8-character invitation code. The prototype polls authenticated HTTP at 750-ms intervals; replace with WebSocket state streaming before a high-concurrency rollout. No coin entry fees.
