# S13-W01 — End-to-end regression scaffolding

| Task | Code coverage | Acceptance still needed |
|---|---|---|
| S13-W01-T01 | An opt-in .NET fixture reaches a winner through the real four-seat room, versioned cut/trump/card commands, private WebSocket snapshots, voluntary handover, one server bot move, replacement connection, and reclaim. Three in-process paired LAN channels exercise the actual guest wire and private-room-state contracts. A UTC quarter fixture checks season rollover and reset preview. | Real HTTP/WS routing, four devices over a local network, live recovery, and end-of-season recording in PostgreSQL. |
| S13-W01-T02 | The fixture checks disjoint own-seat packets and recipient metadata, the ranked admission preflight, the table reaction allowlist, and the soft-coin planner's refusal of practice, LAN, bot-assisted or unattested matches. | Exercise the real API and wallet writer in isolated staging, including transport-level access decisions. |
| S13-W01-T03 | Headless fixtures check Persian/English HUD formatting and responsive mirroring. A development-only Unity recorder and an offline four-device verifier capture an FPS/lifecycle/reachability/battery review cohort. | Device capture, visual review, approved performance and battery criteria, and independent attestation. |

## Opt-in local suite

The suite runs only when explicitly selected and opens no listeners or
external connections. The online fixture asserts replay-independent gameplay
invariants under the real shuffler. The LAN fixture uses one fixed synthetic
deal for comparison. Console summaries contain no hands, keys or account IDs.
The bot outcome is a captured authority event, and economy checks are pure
policy proposals. No wallet transaction or live season is created.

```sh
dotnet run --project backend/tests/Hokmnameh.SmokeTests -- --s13-qa
```

## Record a four-device cohort later

1. Prepare an authorized QA-only Android artifact with the custom
   `HOKM_QA_DEVICE_CAPTURE` symbol and `DEVELOPMENT_BUILD`. Add
   `DeviceQaCapture` to the QA scene alongside the gameplay launcher. The
   component is opt-in and excluded from ordinary retail compilation. Editor
   captures are available for rehearsal and are rejected by the device verifier.
2. Use the same candidate commit, installed-artifact SHA-256 and Unity version
   on four physical devices. For v2 captures, independently inspect installation
   and confirm a standalone, single QA APK (not split packages or an OBB). Enter
   its digest and select **Verify installed APK**. The QA overlay reads and hashes
   the platform-provided Android `Application.dataPath` APK outside measured
   windows. If the path is not a readable standalone APK or the digest differs,
   stop that capture rather than substituting a manual assertion. Editor captures
   remain rehearsal-only. The device verifier requires the Android match flag;
   v1 manual-hash captures are historical, not current cohort evidence. Select a distinct `device-a` through `device-d`
   alias per device. Do not use a device serial, model string, phone, account,
   IP address, or LAN invitation as an identifier.
3. Measure both 30 and 60 FPS targets with the device unplugged and in the
   foreground. Each window excludes its first second and collects at least
   30 seconds. The overlay hides during capture and restores the previous
   frame target. The sample records observed p95 frame duration rather than
   assuming the target was sustained.
4. Inspect Persian and English layout in-game. Hide the QA overlay, send the
   app to the background, resume, and perform a network interruption and
   reconnection against the authorized QA environment. Confirm that the
   current seat and turn survive. Use the overlay's reviewer checkboxes only
   after observing each behavior. Unity's reachability changes represent
   transport hints, which do not establish server reachability or successful
   reconnect by themselves.
5. Export local JSON from each device. Each export writes both S13 and S06 JSON files in a fresh `hokm-qa-evidence/<alias>-<random>/` directory under the app's persistent data path. Collect both from the same completed directory; never collect a `.partial` directory or mix files from different exports. Re-exporting the same alias does not replace previous evidence. If either measurement is repeated, review checkboxes, physical confirmation and tier selection reset, and must be recorded again after both windows complete. The portable local fixture verifies exact byte binding and preservation of old exports; Android storage and review flows are still untested. The capture retains aggregate frame
   timing, battery level/status at the ends of the cohort session, pause/resume
   counts, reachability-change counts and explicit reviewer statements. Battery
   percent is a coarse observation, and charging or unavailable measurements
   leave the cohort incomplete. Keep raw device receipts and binaries outside Git.

```sh
node tools/verify-s13-device-cohort.mjs "$CANDIDATE_SHA" /secure/qa/hokmnameh.apk \
  /secure/qa/hokm-qa-device-a.json /secure/qa/hokm-qa-device-b.json \
  /secure/qa/hokm-qa-device-c.json /secure/qa/hokm-qa-device-d.json
```

`CAPTURE_SHAPE_VALID` binds four bounded observations to the same APK hash
and source candidate. It does not independently verify the app signature, split-package status,
physical identity, actual installation or the truth of the runtime match flag.
Future capture timestamps are rejected; freshness and performance thresholds
remain under independent review. A development QA APK is not the distribution
AAB-derived candidate; a development capture may supplement review, but cannot
substitute for actual release-candidate evidence. An independent reviewer checks provenance
and performance/battery criteria and separately verifies installation, LAN,
online play, reconnect and resume. Their reviewed receipt may contribute to
the [S12 signed release evidence](../qa/S12_RELEASE_EVIDENCE.md). The
capture verifier does not emit a signed approval or create a release.
No suite, Android build, physical-device session or deployment was executed
for this work.

## Follow-up: observed battery continuity
Physical Android capture now requires an available discharging battery at start, samples status/level on a one-second monotonic cadence during active foreground processing and rechecks at measurement, focus, pause/resume and export boundaries. Any observed charging/unknown status, unavailable level or invalid clock permanently invalidates that in-memory sample; disabling the QA component also invalidates it. A new explicit sample is required, and no existing export is deleted. This retains v2 capture/sidecar shape and avoids presenting an intervening known charge as a valid unplugged sample. The portable synthetic fixture tests the sticky guard. Polling cannot establish continuous battery status between samples or while the OS suspends execution, device or actual performance acceptance; independent reviewer still confirms the physical drill.

## Follow-up: shared named APK, receipt and profile input set

The offline cohort CLI and UI profile CLI share the same bounded cohort
reader. For S06 profiles the actual APK, four base receipts and four
sidecars are read into one direct named file snapshot before shape-valid
output; there is no separate subprocess result whose input can silently
change while the sidecars are checked. Symbolic/hard-linked aliases and
reused input identities are rejected, every file's byte digest and named
metadata are rechecked at the end. Use ordinary canonical local paths.
This adds a second byte pass, not an atomic snapshot, actual physical
review, continuous device measurement or release attestation. Synthetic
fixtures use disposable real files, including same-byte replacement,
modified bytes, repeated paths and file aliases.
