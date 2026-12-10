# S06-W01 / S06-W02: Unity lobby foundation

- PlayerLobbyView owns Home/Academy visibility and normalized safe-area layout. Launcher still owns routes, API configuration, sessions and game authority. Offline and online practice use their existing paths. Free Play opens guest entry and the existing casual room controls. Local Play & Options opens the established LAN and account tools.
- Ranked and sponsored cards are visible but non-interactive until their actual flows exist. No fake ranks, currency or rewards are rendered. Entry has no coin charge.
- The prototype uses an existing uGUI package, one overlay canvas and a lightweight solid-color palette: dark teal, warm brass and ivory. Decorative layers do not receive input. Only the active page is drawn; safe-area anchors update only when screen metrics change.
- Lobby and Academy default to Persian, with a persistent FA / EN switch and mirrored table order for Persian. Fixed labels use a single 1024×512 shaped atlas generated with Pillow/libraqm and [Vazirmatn Bold v33.003](https://github.com/rastikerdar/vazirmatn/tree/v33.003). The SIL OFL notice ships with the Unity assets; the font itself is not bundled.
- To regenerate, obtain the pinned upstream font and run **python tooling/ui/build_lobby_fa.py /path/to/Vazirmatn-Bold.ttf unity/Assets/Hokmnameh/Resources/Hokmnameh** with Pillow/libraqm installed. The generator verifies the font hash and atlas bounds. See the [Pillow ImageDraw text documentation](https://pillow.readthedocs.io/en/stable/reference/ImageDraw.html) for the shaping options.
- Dynamic names and other screens still need a native Persian text path, and TMP/Addressables and player-economy widgets are not included. Atlas labels are visual only; full screen-reader semantics remain open.
- Unity Editor and device acceptance, including cutouts/orientation, text fit, frame time and accessibility, is deferred. No backend deployment is required.

### Lucky Card lobby preview (S08-W02-T03)

The Dashboard opens a bilingual, read-only Lucky Card preview with a
bundled shaped Persian atlas. Touch, keyboard navigation, Escape, and
the Back button have no reward effects; closing restores focus to the
Dashboard card. No balances, timer, progress count, purchase, draw,
claim, or network request is implemented by this preview. It states
that charging and rewards are not active.

### Ranked Solo/Duo format preview (S06-W05-T01)

The Ranked tile opens a bilingual format preview. Solo and Duo can be
selected locally; Duo explains that a partner must accept an invitation.
Selection is clearly named and resets to Solo each time. Arrow navigation
mirrors the Persian layout; Back and Escape return focus to the Ranked tile.
No account choices, invitations, identity data, queue action, Ready timer,
or mixed match are simulated or activated. The queue stays closed.

### Crown reconstruction preview (S06-W06-T03)

The Broken Crown panel has an explicitly started, skippable decorative
assembly with Persian and English controls. The final pose can be shown
without motion, and leaving the panel resets the animation. All pieces
are anonymous decoration, not a catalog, match result, earned inventory,
progress statistic, or Claim action. No backend command is sent.
