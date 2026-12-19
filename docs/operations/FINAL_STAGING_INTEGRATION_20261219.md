# Integrated staging candidate — 2026-12-19

Source baseline: `2cdb4309b163c8a8fa5cb57d09b1ff3314bb1d12` plus reviewed PR #369; historical deployed reference: `4fbf11f22961b621fe1f533807c89b8d6a2d605c`.

Inventory: 373 branch heads and 369 PRs; 216 heads in the candidate ancestry and 154 PR merge commits in ancestry. Three additional heads: #369 (reviewed UTC coach correction), #116 (closed and explicitly superseded by #118), #33 (old conflicting room checkpoint prototype superseded by canonical room recovery #35, #226, #295, #309). No wholesale merge of obsolete branches. Main and the historical deployed reference are ancestors of the baseline.

The migration manifest is contiguous 001–064; the historical 001–016 manifest prefix matches exactly. CI now rehearses a legacy-to-candidate upgrade using a disposable PostgreSQL volume, actual guest preservation and code-image-only rollback. No real user records, public rollout, store release, or activation of policy gates is included.

Build from repository root with `HOKM_SOURCE_SHA` and `HOKM_RELEASE_VERSION` set to the selected commit and staging version; `HOKM_API_IMAGE` selects the commit-tagged image. API stays loopback-only, PostgreSQL stays private; runtime remains non-root/read-only. Resource defaults (2 CPUs and 2 GiB per service) are adjustable to the verified host capacity. The readiness health probe is local and unauthenticated. Native GSSAPI library is present for Npgsql; no authentication policy changes.

Physical Unity Editor/Android, signed artifact, approved graphics, calibration, competition/legal approval and live P3 activation remain separate acceptance gates. Staging is not production approval.
