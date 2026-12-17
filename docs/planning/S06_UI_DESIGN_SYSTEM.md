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
