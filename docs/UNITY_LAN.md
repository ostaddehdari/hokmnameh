# Unity Android and LAN testing (offline)

## Basic setup

1. Install Unity **6.3 LTS** through Unity Hub, including Android Build Support (SDK/NDK, OpenJDK).
2. Open `unity` folder as the project, wait for Package Manager resolution.
3. From menu **Hokmnameh > Setup Build Scene**, click Play to exercise the same shared rules source with three heuristic bots.
4. Change build target to Android, set IL2CPP, ARM64, package name, and confirm Android INTERNET permission. Build & Run.
5. On phone A enable a personal hotspot (no mobile data required for LAN) or connect four phones to the same router. Start `Host local game` on A.
6. On phones B/C/D join A's hotspot. Enter the host handset's local IPv4 address and the individual private 32-character seat code shared by A; click `Join local game`. Do not share another player's code.
7. After all four join, the host announces the E-04 Cut. The authorized seat cuts, the first five cards are distributed, Hakem selects trump, and the remaining two packets of four are dealt before play.

**Hotspot note:** Not all Android devices permit peer-to-peer access between hotspot clients. Some isolate peers or assign gateways differently. Test target handset brands and Android releases before committing to this method. Use a normal Wi-Fi router as a deterministic fallback.

## Threat model and missing parts

The current prototype uses manual local IPv4, per-seat random private codes,
challenge-response pairing and authenticated encrypted sequenced frames. It
remains a local engineering prototype, not a production security certification.
There is no host migration or guest rejoin after the local session ends. Android
device, network isolation and background/foreground behavior remain to be verified.

Host authority must retain all hidden cards; clients receive only seat-specific state. Local matches never increase global rank, XP or coin balances.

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

## Visuals

Current `Launcher.cs` renders a basic prototype with Unity `OnGUI`, which is deliberately NOT the target art. Once gameplay passes physical-device testing, replace with UGUI Canvas, card prefab pooling, portrait/landscape layout decisions, 2D URP, DOTween (license and platform review), card animations, haptics, audio and Persian-safe fonts. The 3D arena can be a later phase. Do not spend months on shaders before stabilizing core gameplay.

## Internet test in Unity

Use **Online server (beta HTTP)** in the prototype menu only after the backend is deployed. Create a guest identity, create a free room on phone A, then other phones enter the 8-character invitation code. The prototype polls authenticated HTTP at 750-ms intervals; replace with WebSocket state streaming before a high-concurrency rollout. No coin entry fees.
