# S12-W03-T02 — Incident, restore and rollback runbook

## Signals and first response

Use the existing `hokmnameh-health.timer` on the authorized host. The probe
checks liveness before readiness and delivers a redacted alert. Exit 0 means
both checks were HTTP 2xx. Exit 1 means a probe failed and the receiver returned
2xx. Exit 2 means the alert was undelivered or misconfigured. Configure an
independent alert for probe silence or repeated delivery failure. The receiver
deduplicates by service, environment, and check. CI loopback is the only
HTTP receiver exception. Operational receiver URLs use HTTPS and stay in the
protected `.monitoring.env` file.

| Signal | Investigation and containment |
|---|---|
| Liveness failed | Confirm process and loopback service health. Compare proxy and API observations. Check the last authorized code/image deployment and container exits. Leave the shared Nginx virtual host and unrelated sites untouched. |
| Readiness failed while liveness passed | Check PostgreSQL availability, saturation, storage and recent migration receipt. Hold release activity and preserve evidence. A code rollback alone cannot reverse a migration. |
| Elevated classified 5xx, slow requests, or 429 | Plot `hokmnameh.request.count` by operation/outcome. Use the HTTP duration histogram for p95 and plot socket lifetime separately. Compare in-flight pressure and suppressed-log counts. Correlate a sampled failure with its generated request ID. |
| Backup or isolated restore evidence missing | Block the next release. Check off-host encrypted artifact custody, SHA-256 sidecar, recipient/key access, and restore ledger. Escalate to the backup owner. |
| Private data suspected in diagnostics | Restrict the destination and stop collection of the affected source. Retain only access-controlled evidence, tell the incident owner, and verify precise redaction before resuming. |

Use separate dashboards by environment. Track alerts against the approved
release's thresholds, dependencies and ownership; the runbook does not assign
unapproved SLOs or page a real responder. Record UTC onset, classification,
candidate/image digest, safe metrics, request ID where relevant, owner, recovery
and next review. Omit account, match, card/deck data, URL queries, credentials,
full log dumps, and backups from incident posts.

## Controlled recovery

1. The incident owner identifies the affected deployment, confirms incident
   authority, and freezes further promotion. Pin the running and last known
   compatible image digests. Avoid changing live data during diagnosis.
2. For an approved code-only rollback, follow the existing
   [server runbook](S01_SERVER_RUNBOOK.md) and use
   `deploy/scripts/rollback.sh` with the recorded image and its explicit
   operator confirmation. Confirm liveness/readiness and the intended public
   route after rollback. The script preserves database schema and attempts to
   restore the original image if rollback readiness fails.
3. Establish an encrypted, off-host recoverable artifact with
   `deploy/scripts/backup.sh` under the approved backup policy. Keep the
   decryption identity outside the host's repository. Follow the
   [restore drill](RESTORE_DRILL.md) and verify its checksum, network-isolated
   disposable database, migration ledger, and selected-record assertions for
   the approved synthetic or redacted dataset. Capture measured elapsed time
   and recoverable data point for the release evidence.
4. Escalate database restoration to a separately authorized recovery plan with
   scoped targets and verified backups. Keep the live database out of drills.
   Require a post-recovery read-only check and a confirmed recovery point.
5. Record recovery and alert acknowledgement. Carry redacted receipt digests to
   [release evidence](../qa/S12_RELEASE_EVIDENCE.md). Track follow-up work and
   retain the failing stage separately from a successful redeployment.

No production changes or drills result from installing the API middleware or
running the offline evidence verifier.
