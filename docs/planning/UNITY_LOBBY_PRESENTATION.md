# S06-W01 / S06-W02: Unity lobby foundation

- PlayerLobbyView owns Home/Academy visibility and normalized safe-area layout. Launcher still owns routes, API configuration, sessions and game authority. Offline and online practice use their existing paths. Free Play opens guest entry and the existing casual room controls. Local Play & Options opens the established LAN and account tools.
- Ranked and sponsored cards are visible but non-interactive until their actual flows exist. No fake ranks, currency or rewards are rendered. Entry has no coin charge.
- The prototype uses an existing uGUI package, one overlay canvas and a lightweight solid-color palette: dark teal, warm brass and ivory. Decorative layers do not receive input. Only the active page is drawn; safe-area anchors update only when screen metrics change.
- The first slice uses Unity's built-in font and English labels. The Persian font asset, shaping, RTL order, TextMeshPro/Addressables and player-economy widgets are explicitly not included in this slice. Target for the localized pass: Persian-first type hierarchy, independently mirrored reading order, large touch targets, and no new textures in the initial lobby until the low-end GPU pass.
- Unity Editor and device acceptance, including cutouts/orientation, text fit, frame time and accessibility, is deferred. No backend deployment is required.
