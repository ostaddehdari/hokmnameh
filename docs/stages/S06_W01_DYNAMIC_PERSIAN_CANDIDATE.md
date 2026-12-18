# S06-W01-T01: offline dynamic Persian presentation candidate

The original static Persian PNG atlases remain authoritative for fixed labels.
A renamed **60,012-byte** subset of DejaVu Sans 2.37, with its redistribution
license included, supplies Latin, Persian digits, and common Persian/Arabic
presentation forms. SHA-256: `49629b9ee856c6c5e695f27fd628c24ac17f6193fa809b0edb397bd9d66b0474`.
Subset generated with fontTools (Latin/basic Arabic and presentation-form
ranges, layout features removed, family renamed). This does not replace the
existing art/atlas typography.

LegacyPersianVisual supports a conservative space-delimited grammar and preserves
digit/Latin run order, common joining forms, lam-alef, and internal ZWNJ. It is
not general Unicode bidi or a text-input engine; unhandled complex marks, emoji mixed
with Persian, punctuation adjacent to Persian, ZWJ and unsupported script
combinations fail closed. For approved Royal translations, retain the approved
English fallback; for dynamic identity labels, show unknown instead of a
misleading partial label. Accessibility and source records keep logical text.

Runtime use: player lobby metrics/profile, lucky lines, social dynamic labels,
Royal collection/showcase/archive metadata. No changes to server data.
The font is local Resources data; it does not fetch a font from a device or
network. Import, glyph appearance, clipping, editor/native accessibility and
mixed-direction rendering acceptance remain Unity/device gates. An Editor
must verify the font import and inspect real text at all target resolutions.
No claim of full Persian support or S06-W01-T01 completion.


## Follow-up canonical composition and fallback routing

The bounded shaper composes canonical Unicode equivalents (NFC) only after
validating the original logical text and its length. It supports the four
contextual forms of hamza on yeh (ئ), including canonically decomposed yeh
plus hamza and common Persian words such as رئیس and مسئول. The exact
bundled font cmap includes all four glyphs; the Editor font menu also checks
them. Unsupported Arabic Extended-B/C and mathematical Arabic supplementary
characters and malformed UTF-16 route to the existing unknown/approved
fallback, not straight through the legacy font. Unhandled combining marks
remain rejected. Dynamic uGUI labels explicitly restore their intended
fallback font style when leaving the local shaped font. This does not change
logical records, identity, accessibility strings or general bidi support.
Actual Editor import, typography, wrapping and Android acceptance remain.

## Follow-up: keep shaped uGUI runs whole

The bounded shaper assumes a complete visual-order line, not arbitrary line
wrapping. Dynamic lobby text now uses a Text subclass that checks the actual
canvas generator's visible character count, line count and local mesh bounds
on each geometry rebuild for shaped runs. A wrapped or partially displayed
run becomes a distinct ellipsis in the same local font, or an empty mesh if
even the marker cannot fit; the original visual text and logical model are
not replaced. Ordinary fallback text and atlas labels are unchanged. The
headless test covers the shared decision predicate using synthetic layout
observations. The component and generator behaviour, geometry under actual
scaling, screen reader and readable Persian typography remain uncompiled and
unverified in an actual Unity Editor or phone. No visual acceptance claimed.

## Follow-up: executable Editor geometry diagnostic

After the actual local font import check, run **Hokmnameh → QA → Check S06
Persian Geometry** in settled Edit Mode from the approved clean candidate
checkout. The diagnostic creates only temporary preview-scene objects,
uses the real imported local font, the actual bounded Text component and
its mesh-generation path for a synthetic Persian nickname, Persian numeric
label and an explicit fallback. It obtains width from real font metrics:
checks complete wide geometry, omission-marker geometry at narrow width,
empty mesh at an unfittable rect, intact visual string and restoration at
wide width; then checks the normal fallback path. The preview scene is
closed without saving it. The Editor Console reports a blocked diagnostic
or `S06_PERSIAN_GEOMETRY_EDITOR_CHECK`; no acceptance receipt or artifact
is issued automatically. It does not activate TextMeshPro or Addressables,
test an installed APK, reproduce a real screen layout, or verify visual
reading/accessibility. The diagnostic itself is not compiled or run in
the current headless environment; human execution and visual/device
review remain mandatory.
