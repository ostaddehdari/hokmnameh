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
not general Unicode bidi or a text-input engine; complex marks, emoji mixed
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
