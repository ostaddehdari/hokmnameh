# S06-W01 design system — candidate v1

Scope: presentation only, independent from deck, RNG, score, state_version, wallet, and network. The existing authoritative paths remain in Launcher and the shared rules engine.

## Typography and visual language

- Reference canvas 640 x 960; safe-area anchors rather than physical device assumptions. Existing Persian atlas is pre-shaped using the pinned Vazirmatn font, English fallback remains explicit. Original palette: midnight teal #0C181B, deep tile #183233, brass #F1CA7E, ivory #F8F2E2, muted #B3C9CA. Text/foreground contrast target >= 4.5:1; non-color indicators and explicit state labels are required.
- Use existing Iranian tilework medallions and classic legible suit/rank cues. No copied commercial game art, no imported logos. Use directional RTL layout and retain Latin/numeric strings in logical order. Dynamic Persian nicknames and arbitrary mixed-direction content must be shaped by a proven bidi/shaping path with a licensed font; do not reverse arbitrary strings or pretend the static atlas is a dynamic text implementation.
- Typography target in logical dp: caption >= 12, body >= 16, primary controls >= 16, heading >= 24. Touch hit target >= 48 dp; verify on actual device, do not equate canvas pixels and dp. Reduced motion, clear focus, and accessible names needed.
- Unity 6000.3: current uGUI 2.0.0 and built-in text fallback remain. TMP font material/atlas, dynamic Persian shaping and Addressables catalog/asset lifecycle require an actual Editor import/build. Candidate architecture: local-only bootstrap labels/cards always available; per-screen handles acquired once while visible and released on exit; cancellation/late callbacks ignored by screen generation; no remote catalog required for offline LAN or practice. Do not activate remote bundles without artifact, integrity, offline/fallback and lifecycle tests.

## Screen state contract

Home and Academy are mutually exclusive; Dashboard, Rules, Ranked Preview, Legacy, Crown/Hall/Lucky previews are modal states. CanvasGroups disable underlying interaction; close modal restores focus. Launcher retains Menu/Practice/Host/Client/Online routing. A bad or zero safe rectangle hides interaction and recoverable geometry restores it; same-resolution system-bar changes are detected. No UI state transition changes authority. Incomplete Ranked/Sponsored previews must never simulate live match/coins.

## Target budgets (engineering assumptions, not results)

| Tier | Target FPS | Frame target | UI batches max | UI texture allocation target |
|---|---:|---:|---:|---:|
| Low | 30 | 33.3 ms | 40 | 16 MiB |
| Medium/high | 60 | 16.7 ms | 60 | 32 MiB |

Target stable memory after repeated navigation (no unbounded growth), no sustained per-frame allocations originating from a stable lobby, limited overdraw and no layout rebuild for unchanged safe area. Actual FPS, batch counts, GPU memory, power, thermal behavior and screen-reader acceptance require device profiling. Do not mark them PASS from headless geometry or contrast.

## QA checklist / S06-W01-T03

Physical low, mid and high Android cohorts, record candidate commit/APK SHA, resolution/density/cutouts, Unity version, OS, profiler frame p95, batches, peak and post-loop memory, battery start/end over equal 15-minute foreground play at fixed brightness/connection type, and observed RTL/EN touch/focus/readability. Use existing QA capture for foreground 30/60 frame timing as a starting point; use Unity Profiler or ADB for memory/GPU metrics. Run home->academy->dashboard->match->result->home 20 times, rotate/return from background and change system bars. Accessibility: focus order, font scaling, contrast, TalkBack, reduced motion. Record failures separately. Synthetic screen geometry and palette checks do not satisfy this physical gate.

See Unity's [Addressables overview](https://docs.unity3d.com/6000.0/Documentation/Manual/com.unity.addressables.html) for package architecture; choose and lock the actual package version only at verified Editor import.

## QA-only S06 local profile sidecar (candidate)

The existing QA overlay keeps its S13 v2 receipt unchanged and exports a separate
`hokm-qa-ui-device-*.json` profile with the SHA-256 of those exact receipt bytes.
During each 30/60 FPS capture it records the viewport and safe rectangle, and
flags a geometry change. Memory counters are sampled outside the frame window
at its boundaries. The counters are Unity allocator allocated/reserved bytes
([allocated](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/Profiling.Profiler.GetTotalAllocatedMemoryLong.html),
[reserved](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/Profiling.Profiler.GetTotalReservedMemoryLong.html));
they are not peak, PSS, GPU texture budget or system memory consumption.
Reported RAM/DPI are OS estimates; a zero DPI is unknown, not a measured density.
A reviewer assigns low/mid/high and checks safe-area/touch, screen reader, reduced
motion and 20 navigation returns. An unclassified or unavailable memory receipt
is rejected by the profile shape verifier. Keep an independent cohort rationale,
physical measurements, profiler frame/batch/texture and loop records, and reviewer
notes; the sidecar does not prove any of these by itself.

After collecting all four existing S13 receipts and their four S06 sidecars:

```bash
node tools/verify-s06-ui-profile.mjs <candidate-commit> <standalone-qa-apk> capture-a.json capture-b.json capture-c.json capture-d.json profile-a.json profile-b.json profile-c.json profile-d.json
```

The verifier first invokes the existing S13 cohort validation, then binds each
sidecar to the exact receipt hash, alias, artifact, source and Unity version.
Four distinct aliases and coverage of all three reviewer tiers are required.
`UI_PROFILE_SHAPE_VALID` is not a pass against performance/accessibility targets
or independent device acceptance. All supplied automated fixtures are synthetic;
actual Unity compilation/import, approved cohort, device runs and GPU/profile
acceptance remain open. No user ID, device serial, private telemetry or credentials
are captured in the sidecar.

## Follow-up: impossible touch viewport

A positive safe-area sliver still counts as measured geometry, but cannot enable
interaction when even a single existing 48dp target is physically impossible.
The IMGUI route checks the scaled hand width (including its reserved gaps) and
height and cancels local drag/selection/hot control while hidden. The uGUI lobby
hides when the clipped rectangle is smaller than one target and reevaluates
visibility under a DPI-only change. The prior bounded DPI estimate/fallback is
unchanged. This is a conservative necessary condition, not proof that all
controls meet 48dp or that real Android geometry/visual acceptance passed.

## Follow-up: physical touch viewport evidence preflight

The S06/S13 local sidecar verifier now rejects even a stable, positive safe
rectangle if the existing runtime single-target guard would hide it (raw
lobby bounds and scaled IMGUI content/gaps). This uses the same bounded DPI
estimate and float arithmetic, without introducing new performance targets.
The output explicitly distinguishes zero/unknown reported DPI from reported
but out-of-range DPI that uses the reference-pixel fallback; each window
includes its derived necessary touch target. Capture JSON stays unchanged so
failed geometry can still be recorded as raw evidence. A valid profile still
requires actual device testing of all controls, text fit, TalkBack, GPU,
thermal and performance; the synthetic checks are not device acceptance.
