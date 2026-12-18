# S06-W01-T01 local asset ownership and import acceptance

Implemented a driver-independent main-thread lease for reviewed local art keys:
one open screen owns one handle, obsolete completion is discarded, failure
and navigation release the handle once, duplicate completion is inert.
The fixture uses no downloads, catalog, gameplay or monetization. The new
font remains a bootstrap Resources dependency and is tested from the exact
embedded source bytes (SHA-256 and BMP cmap coverage).

Unity Editor menu **Hokmnameh → QA → Check Local Persian Font Import**
checks actual import, dynamic-font availability, resource identity, checksum
and representative glyph availability. It has not been run here.

Addressables: Unity 6000.3 documentation lists package 2.10.3 as released for
this editor series. Consistent with S06_UI_DESIGN_SYSTEM.md, do not modify
the active manifest or fabricate packages-lock before a working Editor import.
In the real Editor, choose/lock the compatible package and create a reviewed
local-only bundle group. The adapter must verify the resolved location and
all bundle dependencies are local, disable remote catalog updates, transfer
one handle to LocalScreenAssetLease, and release on screen hide/exit.
No art IDs/bundles are activated by this change; no remote transport is
implemented. Local lease tests do not establish Addressables or device PASS.

## Follow-up ownership and glyph fence

A provider acquisition must transfer a distinct one-shot handle object, never reuse the same `IDisposable` instance. Repeated delivery (including rejected second/foreign tickets or across screens) is ignored rather than disposing the same object twice. A weak-key transfer fence does not retain abandoned assets. Navigation triggered synchronously during old-handle disposal wins over the outer request; that outer `Begin` returns no current ticket. The portable fixtures cover these cases, every supported contextual letter and lam-alef form, and the complete bounded LTR glyph vocabulary. Actual Unity import and Addressables adapter acceptance remain open.
