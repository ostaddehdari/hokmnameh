# S03-W02-T03 / S03-W03-T01 — Android acceptance run

This run closes only the Unity device evidence gap. It does not approve a production release.

## Build

1. Check out the exact source commit under test. Open `unity/` with Unity **6000.3.0f1** and Android Build Support, including SDK/NDK/OpenJDK. Use a disposable QA workstation with an activated Editor; do not commit license files or build output.
2. Select Android in Build Profiles. From the Editor menu run **Hokmnameh → Build Android QA APK**. The build creates an empty bootstrap scene if needed and writes `unity/Builds/Android/hokmnameh-qa.apk` (ignored by Git). The QA APK uses IL2CPP and ARM64 in development mode with both portrait and landscape-left enabled; the previous Editor build settings are restored afterward.
3. For a command-line build, launch the installed Unity Editor with `-batchmode -quit -projectPath <absolute-path-to-unity> -buildTarget Android -executeMethod HokmnamehAndroidQaBuild.Build -logFile <local-qa-log>`; do not paste activation details or a full unredacted Editor log into GitHub. A successful .NET CI job does not prove this APK builds.
4. Record the source commit, Unity Editor version, device model/Android version, APK SHA-256, build result and test time. Do not upload bearer tokens, private keys or device identifiers to the repository.

## S03-W02-T03: profile HUD

| Check | Action and expected result | Evidence |
|---|---|---|
| Portrait safe area | Open online mode on a phone with a notch or cutout; name, avatar, Level and reputation each appear in a separate badge and none overlap the cutout or navigation area. | Portrait screenshot after profile loads. |
| RTL Persian | Save a test nickname such as «آزمایش حکم». The letters must join and be readable, the name must not be clipped, and the four badges must follow the expected RTL order. | Close screenshot of the entire header. |
| Landscape | Rotate left with the game open; the same four badges remain visible within the safe area without overlap. | Landscape screenshot. |
| Data independence | After a valid practice result, reload the HUD. A change in XP/Level must not invent a reputation change; delayed earlier responses must not replace newer values. | Before/after screenshots and observed API values, without bearer token. |
| Accessibility | Check readable contrast, touch target size and text visibility at the device's larger font/display setting. Record any failure rather than guessing from a screenshot. | Device settings and observation. |

## S03-W03-T01: guest to practice

| Check | Action and expected result | Evidence |
|---|---|---|
| Quick start | From a fresh launch enter online mode. A guest profile appears without phone login. | Screenshot of ready profile. |
| Profile and avatar | Choose one of eight starter avatars, enter the test nickname, save, and verify the selected avatar/name remain visible. | Screenshot after successful save. |
| Practice | Tap **Start bot practice** twice quickly. One room starts only after profile save succeeds; the game screen appears without a registration gate. | Screenshot of room/game and observation of room count. |
| Failure/retry | Temporarily disconnect networking before profile save; no practice room may start. Restore networking and use retry/save to start one practice. | Redacted status screenshots, then successful room. |
| Navigation | Leave the online menu while a request is pending; a late callback must not open a room on the previous screen. | Observation and screenshot if it fails. |

For each check record **PASS/FAIL/NOT RUN**, a short observation and screenshot name. A failed Persian shaping, tap flow, or APK build keeps the task `in_progress`/`blocked` and requires a fix; screenshots alone do not assert server-side room count. The installed public API is a staging target, so use test guest data and avoid a real phone number.
