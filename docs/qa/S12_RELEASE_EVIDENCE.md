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
Only one signed APK is accepted for the candidate and device cohort. An APK-only pass is scoped to staging QA; it is not sufficient for production or Closed Beta distribution of an AAB.

### Exact production bundle binding envelope

For distribution of an AAB, a second document signed by the authorized reviewer
must bind the exact AAB bytes to the exact tested installable APK bytes and the
reviewed evidence document. The permitted JSON fields are:

| Field | Required value |
|---|---|
| `schemaVersion` | `hokmnameh-release-bundle-binding-v1` |
| `candidateCommit`, `policySha256`, `evidenceSha256` | Exact candidate commit, policy byte digest and reviewed evidence byte digest |
| `apkSha256`, `aabSha256` | Exact separate artifact digests, unequal |
| `applicationId`, `versionCode`, `versionName`, `targetApi`, `unityEditor` | Same values as the signed Android evidence |
| `reviewedAt` | UTC, at or after evidence issuance but not in the future, within current policy and freshness limits |
| `bundleSignatureVerified`, `installedApkDerivedFromBundle`, `approvedEndpointBindingVerified`, `sourceMatchVerified` | All true, following independent inspection |
| `bindingReceiptSha256` | Distinct receipt digest describing bundle inspection, derivation, exact installed bytes, approved endpoint binding and source verification |

The four-device cohort and crash measurement must cover the tested APK
actually derived from the pinned AAB under the distribution signing process.
The reviewer independently checks AAB and installed APK signatures and
derivation (e.g. using approved bundletool/installation artifacts), and verifies
the exact candidate source, version and endpoint. A separately compiled staging
APK with a different endpoint cannot substitute for the production candidate.
Where the exact derived installable artifact cannot be tested in a controlled,
nonpublic acceptance environment, distribution stays blocked. Do not change
endpoint binding or substitute synthetic receipts to pass. The verifier checks
signed assertions and file digests, not actual bundle structure, Play signing,
receipt truthfulness, or the independence of a reviewer. It does not contact a
store, sign a package, or approve deployment.

## Operator invocation

After evidence has been reviewed, the signer for each role can create a raw
Ed25519 signature offline with `openssl pkeyutl -sign -rawin -inkey <private-pem>
-in <document.json> -out <document.sig>`. Run the verifier without private keys:

```sh
node tools/verify-release-evidence.mjs "$CANDIDATE_SHA" \
  /secure/release/policy.json /secure/release/policy.sig /secure/trust/policy-public.pem \
  /secure/release/evidence.json /secure/release/evidence.sig /secure/build/hokmnameh.apk
```

Exit 0 in the seven-argument mode produces `EVIDENCE_ACCEPTED` with
`scope: staging-apk-only`. It must not be accepted by a release approver
as evidence for a distribution AAB.

For the distribution candidate, the release approver must require the full
ten-argument invocation and verify `status: CANDIDATE_PAIR_EVIDENCE_ACCEPTED`
and `scope: exact-aab-with-tested-derived-apk`:

```sh
node tools/verify-release-evidence.mjs "$CANDIDATE_SHA" \
  /secure/release/policy.json /secure/release/policy.sig /secure/trust/policy-public.pem \
  /secure/release/evidence.json /secure/release/evidence.sig /secure/build/tested-derived.apk \
  /secure/build/hokmnameh.aab /secure/release/binding.json /secure/release/binding.sig
```

Both modes return redacted policy, evidence, commit and APK digests, elapsed
failure-to-restore seconds and a conservative `usableBeforeUtc`; the pair mode
also returns the AAB and binding digests. Nonzero produces `BLOCKED` with a fixed
reason. Pin the exact candidate, policy, evidence and artifact digests before
distribution and reject expired evidence. Require a separate deployment and
publication authorization. No real approved policy, signed APK/AAB, independent
review, device matrix or crash measurement was created by this work.

## Acceptance definition versus execution

S12-W03-T03 defines the mandatory crash, four-device, Android and security
release conditions, plus recovery and exact artifact identity. The signed
policy provides controlled thresholds; the verifier fails closed on missing or
unacceptable input. CI uses ephemeral keys and synthetic bytes solely to test
the contract. Real approved policy, actual Android artifacts, four-device
results, measured stability and independent release authorization remain
S13-W01 and S13-W02 acceptance work, not passed by synthetic CI.

## Named input-set consistency follow-up

Both invocation modes require ordinary, direct canonical local file paths
for the policy, public trust key, signatures, evidence, APK and optional
AAB/binding. Symbolic/hard-linked aliases and reused local input identity
are rejected rather than silently following a changed target. All inspected
files are captured by descriptor and named identity, hashed again as one
input set before the decision, followed by final named metadata checks.
Freshness is checked after the final byte pass. This adds read I/O (including
a second complete hash of large APK/AAB files) but no writes, signing or
network. If a previously inspected input is replaced even by the same
bytes or changes during verification, the gate rejects it. This is a
conservative consistency check, not an atomic filesystem snapshot or
guarantee that paths will remain unchanged afterwards; the operator must
retain/review the exact approved artifacts and actual signatures.
