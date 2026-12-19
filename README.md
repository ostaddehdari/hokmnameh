# حکمنامه — Hokmnameh

Monorepo for the **Hokmnameh** Android card game: Unity 6, shared C# Hokm rules, .NET 10 API, PostgreSQL 18, and zero-internet local Wi-Fi play.

## Current deliverable (engineering bootstrap, not production)

- **Working source design:** pure C# rules engine with versioned E-04 52-card CSPRNG shuffle, 5+4+4 deal, follow-suit validation, four-seat tricks, scoring, deterministic transitions and bot heuristics.
- **Backend API source:** guest accounts using PostgreSQL, private bearer sessions, game rooms, free + practice rooms, trump/play validation, per-seat snapshots and websocket state stream.
- **Unity engineering prototype:** menu, authenticated WebSocket online room state with HTTP resync, 1 vs 3 bots, and LAN host/client source; no Internet is required for LAN.
- **Server:** Docker Compose PostgreSQL 18 + ASP.NET Core 10, Nginx reverse proxy **under `/hokmnameh`** without replacing your existing `srun.ir` website.
- **Tests:** pure C# console-based rules smoke checks, GitHub Actions. Unity device testing and production load tests remain mandatory.

## Repository layout

```
backend/src/Hokmnameh.Api/              ASP.NET API + authoritative online rooms
backend/tests/Hokmnameh.SmokeTests/     rules smoke tests
backend/db/migrations/001_core.sql      small bootstrap database
unity/Packages/com.hokmnameh.core/     SINGLE shared C# rules source
unity/Assets/Hokmnameh/Runtime/        Unity offline bots, LAN host/client and proto UI
unity/Assets/Hokmnameh/Editor/         build scene generator
./docker-compose.yml                   PostgreSQL + backend
./deploy/nginx/                        path-based reverse proxy snippet
./docs/                                decisions, APIs, phases, caveats
```

The machine-readable module map and owners live in [`repository.contract.json`](repository.contract.json). Unified .NET build entry is [`Hokmnameh.sln`](Hokmnameh.sln); compatibility rules are defined by [`version-contract.json`](version-contract.json) and [ADR-0003](docs/adr/0003-versioning-and-breaking-changes.md).

## Bootstrapping locally or on the VPS

```bash
cp .env.example .env
# edit .env: use a randomly generated long password
./deploy/scripts/deploy.sh
# local: http://127.0.0.1:5080/hokmnameh/health/live
# reverse proxy setup explained in docs/DEPLOYMENT.md
```

**Do not expose PostgreSQL or port 5080 publicly.** No `.env`, access tokens, SSH private keys or Unity paid assets belong in this repository.

## Unity

Open `unity/` with Unity **6000.3.0f1** in Unity Hub. Choose `Hokmnameh > Play Prototype in Unity` to create/open the prototype scene and enter Play Mode. The menu offers immediate offline practice and one-tap online guest bot practice. On a loopback Development API with the explicit demo flag, an existing guest may attach a demo phone while retaining the same account; the public API never enables that fixed-code route. **Local play & options** puts hosting and joining first. Join with the host’s actual local IPv4 address and the private code for your seat; no hotspot address is assumed. The default screen takes no Internet action. From the lobby, **Local play & options → Motion settings** sets the same device preference as the in-match control, including reduced motion before the first deal. Android Build Support is not required for this Editor workflow. The UI is a functional placeholder IMGUI, not a finished visual game. See [`docs/qa/S03_UNITY_EDITOR_ACCEPTANCE.md`](docs/qa/S03_UNITY_EDITOR_ACCEPTANCE.md) for Editor acceptance.


## API quickstart

`POST /hokmnameh/api/v1/identity/guest` creates a guest bearer. Then `POST /hokmnameh/api/v1/rooms` with `Authorization: Bearer TOKEN`, JSON `{ "mode": "practice" }` (or `free`). See `docs/API.md`.

## Roadmap and limitations

**Engineering pilots and tested contracts, not a production launch:** the development branch now contains authenticated LAN, online recovery, ranked/settlement, Royal Legacy, social, sponsorship, coach, operational and Arena components with isolated CI scenarios. Some are deliberately gated or experimental; a passing fixture does not establish actual phone/SMS usage, live ranked/economy approval, billing, production capacity, final art/UI, signing or device certification. The [remaining acceptance handoff (FA)](docs/qa/REMAINING_ACCEPTANCE_HANDOFF_FA.md) groups the open requirements and exact evidence to collect; the deployment-center state is authoritative for task counts. Online rooms write versioned events, encrypted round proofs and versioned room metadata checkpoints to PostgreSQL. On a single-process restart the API restores rooms only when the complete proof replay matches the checkpoint sequence; unsealed pending cuts and incomplete writes are quarantined. Crash recovery and reconnect still require staging drills and Unity Editor acceptance. This is an engineering bootstrap, not a completed game.

## Stage S01 implementation (2026-11-20)

CI now builds/tests the .NET core, validates PostgreSQL migrations, and builds a container. Operators can deploy to staging, use checksummed SQL migrations and perform encrypted backups/isolated restore drills. See [`docs/stages/S01_EXECUTION.md`](docs/stages/S01_EXECUTION.md), [`docs/operations/S01_SERVER_RUNBOOK.md`](docs/operations/S01_SERVER_RUNBOOK.md), and the ADRs. None of these files prove VPS deployment or public production readiness.
