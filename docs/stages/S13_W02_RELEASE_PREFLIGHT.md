# S13-W02 — Closed Beta candidate preflight

| Task | Code or document | Evidence still required |
| --- | --- | --- |
| S13-W02-T01 | A read-only Unity Editor menu validates distinct HTTPS staging and production hosts and matches the explicit candidate URL to its selected channel. | Approval of both real endpoints, runtime binding verification, an approved signed build and its artifact receipt. |
| S13-W02-T02 | Signing inputs must come from the current process. The menu verifies that the keystore is a readable, nonempty local file outside Git worktrees and requires backup and privacy review references. | Independent verification of the signing key, secure backup and recovery drill, and privacy consent behavior on the exact release candidate. |
| S13-W02-T03 | [Draft Closed Beta release notes](../qa/S13_CLOSED_BETA_RELEASE_NOTES.md) record open gates without publishing a release. | The signed review and approved thresholds for the exact candidate. |

## Operator input contract

Once an operator has approved the environment, set the following in the process
that launches Unity from a clone or Git worktree. Choose **Hokmnameh → Release →
Check Android Candidate Inputs**. The menu reads inputs only and prints stable
reason codes without values. Unity Play Mode requires none of these inputs and
retains its existing defaults.

| Environment variable | Input |
| --- | --- |
| `HOKM_ANDROID_CHANNEL` | Explicit `staging` or `production`. |
| `HOKM_ANDROID_STAGING_API`, `HOKM_ANDROID_PRODUCTION_API` | Corresponding HTTPS base URLs on distinct DNS hosts. Each must use `/hokmnameh` without credentials, query, fragment, or a loopback host. |
| `HOKM_ANDROID_CANDIDATE_COMMIT` | Exact candidate Git SHA, supplied and independently verified by build operator. |
| `HOKM_ANDROID_CANDIDATE_API` | Exact host and port of the selected channel, with the same HTTPS base path. Supplied by the eventual build operator. |
| `HOKM_ANDROID_KEYSTORE_PATH` | Absolute local path outside Git. Linked files and reparse-point paths are rejected. |
| `HOKM_ANDROID_KEYSTORE_PASSWORD`, `HOKM_ANDROID_KEY_ALIAS`, `HOKM_ANDROID_KEY_PASSWORD` | Nonempty inputs from approved secret injection. Use the correct signing identity for the selected environment. Keep them out of arguments, Git, and Unity project settings. |
| `HOKM_ANDROID_SIGNING_BACKUP_RECEIPT_SHA256` | A lowercase SHA-256 reference to the secured backup/recovery review receipt. Keep the backup and receipt outside Git. |
| `HOKM_ANDROID_CONSENT_MODE` | `explicit-opt-in-v1`. Optional collection requires affirmative consent and must remain disabled before consent and after withdrawal. |
| `HOKM_ANDROID_PRIVACY_POLICY_REVISION`, `HOKM_ANDROID_PRIVACY_REVIEW_RECEIPT_SHA256` | Revision of the applicable privacy policy and a lowercase SHA-256 reference to its reviewed candidate consent evidence. |

The menu verifies local input shape and readability without using credentials.
The reference digests require separate review of the underlying evidence. The
menu does not contact the URLs, sign or package anything or claim an approved
release. The separate build callback checks the current PlayerSettings custom
keystore, configured local path, key alias and transient passwords against the
approved process values; it never writes or logs these inputs. Configure these
in memory through the approved build process before starting the build. Staging
can produce a signed QA APK or AAB; production must produce an AAB with no
development, debugging or profiling options. Inspect the actual output and
signing certificate independently; this check is not a signature verification. Per-device, security, stability and recovery evidence is
reviewed using the [signed release evidence contract](../qa/S12_RELEASE_EVIDENCE.md).
An APK-only check is staging QA only. Distribution of an AAB requires the
reviewer-signed binding of that exact AAB to its exact tested derived APK,
`CANDIDATE_PAIR_EVIDENCE_ACCEPTED` and the separate release authorization.

No preflight execution, Unity test, signing operation, artifact generation or
distribution was performed in this work.

## Follow-up: reviewed release input identity

The offline signed evidence verifier now rechecks the complete named
ordinary file set (including the public trust root, signatures and both
artifact digests when applicable) before reporting an accepted evidence
shape. Read-only checks reject path aliases, same-byte file replacement
and changed bytes. Freshness is evaluated after the second hash pass.
Use direct canonical paths and independently retain and review the exact
artifacts. CI uses disposable synthetic signatures and opaque fixture
bytes, not an owner keystore, actual APK/AAB or release review. No
signing, staging/production activation or distribution occurred.
