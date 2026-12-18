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

Provider release failures detach the handle reference before invoking Dispose, reject further attachments on retired tickets, and invalidate an undisclosed outer navigation ticket without discarding a newer reentrant navigation. Publication and cleanup failures are both preserved. Portable tests exercise throwing release, retry/duplicate transfer, dual failure and reentrant navigation; still no live Addressables provider tested.

## Read-only resolved package inventory

With Unity **6000.3.0f1** in settled Edit Mode, after an operator has intentionally resolved the candidate package versions in a separate clean checkout, choose **Hokmnameh → QA → Capture S06 Package Inventory**. The menu records the actually registered relevant package names/version/source and whether the uGUI, TMP and Addressables type names can resolve, with SHA-256 digests of the exact on-disk manifest and lock. It writes only `unity/Library/HokmnamehQA/s06-package-inventory.json`. It does not import, install or generate a package lock, modify the active project, create bundle groups or load art. The Unity [registered packages API](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/PackageManager.PackageInfo.GetAllRegisteredPackages.html) and [6000.3 manifest documentation](https://docs.unity.com/en-us/engine/6000.3/manual/packages-list/managing-packages-manifest/upm-manifest-prj) describe the source data. Addressables 2.10.3 is documented as released for 6000.3; no version is activated here.

From the repository root, against that same resolved checkout:

```bash
node tools/verify-s06-package-inventory.mjs unity unity/Library/HokmnamehQA/s06-package-inventory.json
```

The structural verifier checks target package versions, lock depth/source, official registry, actual Editor version, exact manifest/lock byte hashes and type availability observations. A separate TMP package is optional when the observed TMP type is provided by uGUI. It blocks missing lock, unpinned versions, alternate source and mismatched inventory. `PACKAGE_INVENTORY_SHAPE_VALID` is package inventory shape only, not a signed reviewer attestation, package-content integrity check, actual installed dependency graph verification, actual local bundle lifecycle, font/RTL visual inspection, physical device or final acceptance. The menu itself is uncompiled/unrun in the available headless environment; fixtures use disposable synthetic files and never change the active manifest.

## Follow-up: recorded lock graph preflight

The same exact manifest/lock byte binding now audits all recorded lock entries
and edges, with Unity-registry/builtin sources and the optional exact embedded
`com.hokmnameh.core` root allowed by this checkout. Other local/git/embedded
sources, absent dependency edges, orphan nodes, depth discrepancies, cycles,
downgrades and changed major versions require review (blocked preflight).
Higher same-major resolutions are explicitly reported as differences, not
approved compatibility. The embedded rules package is checked only if present
in the lock: exact known local folder, regular manifest, bounded version and
no dependencies. The preflight does not create, edit or resolve any lock.
The report `recordedGraph` is a structural audit of the recorded file, not a
Unity Package Manager resolver, package content/provenance verification,
actual registered non-target package list or a renderer/bundle/device PASS.

## Follow-up: candidate resolved local bundle graph policy

`LocalBundleGraphPolicy` checks a detached, bounded snapshot of the exact
asset location and every reachable bundle dependency against one reviewed
asset ID and a complete reviewed set of relative bundle paths. It accepts
canonical local StreamingAssets/aa desktop paths or Android's local APK
StreamingAssets form; alternate/encoded paths, remote descendants, foreign
provider identifiers, duplicate bundle identity, extra/orphan nodes or cycles
fail closed. The lease and graph share the same reviewed local key policy.
The portable fixture uses only symbolic filenames, provider IDs and cloned
edge arrays; it does not fetch files, catalog or assets.

The future **real Editor/player adapter must still** independently verify its
actual provider instances/types, use the trusted Unity StreamingAssets root,
translate the exact resolved locations (no second resolution), verify that
bundle bytes match the reviewed local build, disable remote catalog updates
and any custom internal-ID transforms or web request overrides, and retain
that guarantee throughout acquisition. It must attach the actual one-shot
handle to LocalScreenAssetLease before completion and dispose on hide/exit.
The policy is not installed or wired to an active loader; a fixture string
cannot attest the actual package/provider, local filesystem/jar bytes,
catalog, transport, or actual Unity/Android/RTL/device acceptance.

## Follow-up: complete registered metadata snapshot (v2)
The Editor capture now emits a v2 receipt: all registered package names, source/version and declared direct dependencies, plus the exact embedded Core manifest digest. Manifest, lock and Core manifest are hashed before and after the synchronous capture; changes or unsettled Edit Mode block the capture. The offline verifier compares the exact registered name set and metadata to every recorded lock entry, and the Core package to its local manifest (including when the embedded root is omitted from the lock). Additional/missing registrations, source/version or edge differences block preflight, rather than silently accepting a target-only sample. Older v1 receipts remain readable but explicitly report `fullRegisteredMetadataObserved:false` and no registered graph. v2 only reports metadata reconciliation, not package bytes, actual provider identity, package compatibility, bundle contents, actual renderer or device acceptance. Capture is uncompiled/unrun in the available headless workspace; synthetic Node fixtures verify the reader.

## Follow-up: portable file identity fence
The reviewed bundle set still matches resolved catalog paths exactly, but also rejects case-insensitive duplicates and file/directory collisions across the complete allowlist, including when a candidate was made on Android or Linux. Reserved device segments are prohibited in portable asset/bundle paths and Windows local roots. The detached synthetic graph fixtures cover these cases and ordinary distinct portable paths. This is intentionally a conservative naming policy, not proof of actual filesystem identity (symlinks, short names, provider transforms, installed package/bundle bytes); a real local provider adapter and Editor/device acceptance remain required.

## Follow-up: named metadata snapshot integrity
The structural CLI requires ordinary project, Packages and ProjectSettings directories and regular manifest, lock, editor-version and inventory receipt files; terminal symbolic aliases are rejected. The known embedded Core folder is also checked when its metadata is required. Each bounded file read compares the path and descriptor identities before and after reading, uses no-follow where available, and rechecks the full named file set and directory identities before reporting. This is a conservative consistency check, not an atomic filesystem snapshot, signed evidence, installed package content attestation or Unity import. Real disposable filesystem symlink fixtures demonstrate rejection; no active package manifest, Editor lock or provider is changed.

## Follow-up: independent reviewed local build byte preflight

After the real Editor has built a reviewed local-only candidate, an operator
can check its **exported desktop** `StreamingAssets/aa` directory before
attempting a load. Use a separate independently reviewed JSON inventory
outside that directory; do not generate or approve a ledger from the build
under test. Schema `hokmnameh-s06-local-bundle-build-v1` has exactly
`schemaVersion`, `sourceCommit` (40-char candidate Git SHA), and `files`.
Each file has exactly `path` (case-exact relative portable name), `role`
(`bundle`: .bundle; `catalog`: .json/.bin; `metadata`: .json/.hash),
`sizeBytes` and lowercase `sha256`. Include all files in the exported
directory, at least one catalog and one bundle; no source .meta files,
extra empty directories, links, or unreviewed content. A separate reviewer
supplies the exact digest of the approved inventory and the candidate SHA.

```bash
node tools/verify-s06-local-bundle-build.mjs /reviewed/export/StreamingAssets/aa \
  /reviewed/independent-inventory.json "$REVIEWED_INVENTORY_SHA256" "$CANDIDATE_COMMIT"
```

The read-only tool enforces bounded sizes (256 files, 256 MiB/file,
512 MiB total), a complete exact directory set including portable
case/prefix consistency, no symbolic/hard-linked path aliases, SHA-256
of each file through its regular descriptor, and a second whole-tree
read/recheck of named identities and byte hashes. The actual manifest
digest and claimed source SHA must match the independent inputs; this
is not a signature, build provenance, package compatibility, verified
catalog semantics, provider identity, atomic snapshot or runtime load
guarantee. Direct canonical paths are required; Android APK/jar
contents and runtime provider transformations are explicitly outside
this desktop preflight. There is no package installation, active
manifest or live provider change. `LOCAL_BUNDLE_BUILD_BYTES_MATCH`
only reports exact bytes of the inspected export; real Editor build,
independent approval, local-only catalog/dependency resolution and
continuous runtime assurance still required. CI runs real disposable
filesystem fixtures with opaque synthetic contents, not Unity bundles.

## Follow-up: same portable ancestor contract as reviewed desktop bytes
The detached graph gate now enforces the same naming rule as the independent desktop byte preflight on every ancestor, not just leaf bundle paths. Differently spelled case-insensitive directories (including nested directories with distinct leaves) and file/directory conflicts in either insertion order fail closed for desktop and Android roots. A shared directory with one exact spelling remains allowed. Portable synthetic graph fixtures exercise both conflicts and successful shared paths. This reconciles structural path policy only; it is not an actual Unity provider, Android archive, installed package, catalog, bundle load or display acceptance.
