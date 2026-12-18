# S12-W03-T03 — Signed, offline release evidence

The verifier checks approval evidence local to an operator. It cannot issue a
production release or assert that evidence describes tests it did not witness.
A policy owner controls a trusted Ed25519 root key outside Git. The signed
policy names a different Ed25519 public key for an authorized reviewer.
The reviewer inspects source-bound evidence and attests to the resulting
envelope. Trust-root custody and independent review are required.

## Evidence files

Use UTF-8 JSON with the exact named fields. Sign the exact file bytes, preserving
line endings. Signatures are raw 64-byte Ed25519 files. UTC timestamps use
`YYYY-MM-DDTHH:mm:ssZ`. SHA-256 values are lowercase hex. Keep detailed receipts,
private keys, signed APKs and monitoring dumps out of Git.

### Policy envelope

| Field | Required value |
|---|---|
| `schemaVersion`, `environment` | `hokmnameh-release-policy-v1`, `production` |
| `validFrom`, `validUntil` | Active approval interval of at most 366 days |
| `unityEditor` | Exact approved Editor version, e.g. `6000.3.0f1` |
| `android` | Object with `applicationId`, `minVersionCode`, `minTargetApi`, and `minDeviceApi` |
| `crash` | Object with `minWindowHours`, `minSessions`, and `maxCrashRateBps` |
| `maxEvidenceAgeHours` | Maximum evidence age in hours |
| `recovery` | Object with `maxRestoreSeconds` (RTO) and `maxRecoveryPointSeconds` (RPO) |
| `evidencePublicKeyPem` | Authorized reviewer public Ed25519 PEM, distinct from the policy root |

Policy thresholds require documented approval. One basis point is 0.01%.
Crash thresholds compare the share of sessions with at least one crash against
the signed limit. Capture earliest recovery data point and the time of simulated
loss to measure RPO. Supply the isolated restore receipt's duration for RTO.

### Reviewed staging evidence envelope

| Field | Required value |
|---|---|
| `schemaVersion`, `environment` | `hokmnameh-release-evidence-v1`, `staging` |
| `candidateCommit`, `policySha256`, `issuedAt` | Exact Git commit and hash of approved policy bytes, plus review timestamp |
| `android` | `applicationId`, `unityEditor`, `versionName`, `versionCode`, `targetApi`, `apkSha256`, `releaseSigningVerified: true`, `signedAt`, `buildReceiptSha256` |
| `crash` | `apkSha256`, `windowStart`, `windowEnd`, `sessions`, `crashedSessions`, `receiptSha256` |
| `devices` | Four objects. Each has an anonymous `alias` such as `device-a`, `platform: "android"`, `physical: true`, `androidApi`, `apkSha256`, `testedAt`, `installLaunch`, `localPair`, `onlineMatch`, `reconnect`, `backgroundResume` and a distinct `receiptSha256`. All five case flags must be true. |
| `security` | `testedAt`, `receiptSha256`, `permissionIsolation`, `replayResistance`, `rateLimits`, `telemetryReview`, `dependencyReview`. All check flags must be true. |
| `recovery` | `backupSha256`, `restoreReceiptSha256`, `rollbackReceiptSha256`, `encryptedOffHostVerified`, `isolatedRestore`, `migrationLedgerVerified`, `rollbackReadinessVerified`, `recoveryPointAt`, `simulatedFailureAt`, `restoredAt`, `rollbackVerifiedAt`, `restoreDurationSeconds`, and `rollbackImageDigest` (sha256-prefixed). All verification flags must be true. |

The reviewer must verify the Android release signature and inspect all
underlying receipts before signing this envelope. A short restore command duration alone never proves the RTO: the full elapsed time from simulated failure to restored state must also fit the signed limit. Duplicate JSON property names, including escaped equivalents, are rejected before field interpretation. Files changing during reads are rejected.

The verifier hashes the APK
locally, verifies both envelope signatures, compares timestamps and thresholds,
and checks that the four distinct device receipts name the precise artifact.
All nine evidence receipt digests (build, crash, four devices, security,
restore and rollback) must be pairwise distinct. An envelope cannot reuse a
receipt for a different acceptance category, even if correctly signed. This
checks receipt identity only, not truthfulness or reviewer independence.
It does not unpack APK signatures or independently verify the underlying test
receipts. Device aliases exclude serial numbers, accounts and fingerprints.
Only one signed APK is accepted for the candidate and device cohort.

## Operator invocation

After evidence has been reviewed, the signer for each role can create a raw
Ed25519 signature offline with `openssl pkeyutl -sign -rawin -inkey <private-pem>
-in <document.json> -out <document.sig>`. Run the verifier without private keys:

```sh
node tools/verify-release-evidence.mjs "$CANDIDATE_SHA" \
  /secure/release/policy.json /secure/release/policy.sig /secure/trust/policy-public.pem \
  /secure/release/evidence.json /secure/release/evidence.sig /secure/build/hokmnameh.apk
```

Exit 0 produces a redacted `EVIDENCE_ACCEPTED` receipt with policy, evidence,
commit, and artifact digests, observed failure-to-restored elapsed seconds, and a conservative `usableBeforeUtc` derived from the shortest remaining validity. Nonzero produces `BLOCKED` with a fixed reason.
Use the receipt only for that exact pinned release artifact before its policy
and evidence expire. A verified envelope still leaves actual deployment
authorization to the existing release process. No approved policy, signed APK,
device matrix, crash result, or test run was created by this work.
