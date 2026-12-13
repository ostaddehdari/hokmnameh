# Synthetic acceptance workflow

`Synthetic acceptance scenarios` is a manual GitHub Actions workflow. Choose
one suite per run. Automatic build checks continue to use the existing smoke
entry without the opt-in flags. The workflow has read-only repository access,
uses generated fixtures, and needs no deployment credentials.

| Input | Scope |
| --- | --- |
| `e04` | Independent verification of the checked-in public vector followed by the E-04 contract fixtures |
| `mm01` | Ranked queue, policy and allocation acceptance scenarios |
| `mm01-load` | Separate bounded, in-process ranked queue profile |
| `rl01` | Royal Legacy award and claim invariants and bounded synthetic recovery cases |
| `s13-qa` | Cross-component gameplay, privacy and economy regression fixtures |
| `arena-rules` | Offline experimental tactical rules, conflict and legal-action fixtures for the separate Arena ruleset |

Run the corresponding flags in the smoke project from the repository root.
The four-device evidence and release checks remain separate from these
synthetic suites. The synthetic outputs do not certify device performance,
a real database failover, a production SLA, or a signed Android candidate.
