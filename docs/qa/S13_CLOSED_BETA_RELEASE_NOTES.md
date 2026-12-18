# Hokmnameh Closed Beta release notes

**Draft.** No Android candidate hash, signing receipt, device cohort or release
approval has been recorded for this work.

The proposed beta scope includes the original four-seat Classic game, a Unity
Editor practice prototype, and local and online play flows. The Android
candidate, its supported devices and its approved operating environment are
pending evidence. The existing Editor workflow remains available separately.

| Gate | Evidence required before distribution | Current status |
| --- | --- | --- |
| Candidate identity | Exact Git commit, signed AAB and tested derived APK hashes, version code and independently reviewed endpoint binding | Open |
| Signing and recovery | Independently confirmed signing certificate, secure backup and successful isolated recovery | Open |
| Privacy | Approved consent copy and revision, optional collection disabled by default, withdrawal verified on the candidate | Open |
| Device and gameplay | Four distinct physical devices on the same signed candidate, installation, pairing, online match, reconnect and background resume | Open |
| Stability, security and operations | Signed stability and security evidence with approved thresholds, backup/restore and rollback readiness; independent E-04 preallocation and anchor custody, actual incident review and proof-retention acceptance | Open |

The repository's synthetic fixtures can support review. Actual device results,
network performance, battery behavior and production capacity require measured
evidence on the intended environment. Beta distribution remains pending
independent approval and the [signed evidence gate](S12_RELEASE_EVIDENCE.md).
An APK-only evidence receipt is staging-only. For distribution of an AAB, the
release approver must verify a current `CANDIDATE_PAIR_EVIDENCE_ACCEPTED` receipt
with `scope: exact-aab-with-tested-derived-apk`, pin the AAB and evidence digests,
and independently authorize distribution.
