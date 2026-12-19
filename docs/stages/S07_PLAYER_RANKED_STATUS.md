# S07-W02-T03 and S06-W05-T01/T02/T03: own player rank status

The gated Development queue pilot exposes a repeatable-read own-account status (no peer identifiers or hidden MMR, no wallet). Queue type, elapsed sample, READY count/deadline and own answer, authoritative cancel permission, party state, addressed invitations, persisted cups, profile league badge and four prior season reports are independent. Own admission RTT is historical, and local observed HTTP response latency is distinguished. Undefined cups/league/policy are never invented. No client-chosen thresholds or public activation. 

OnlineClient uses account/bearer/generation fencing, monotonic freshness, stale-disable and no optimistic decisions. Explicit user commands are restricted to the existing local test pilot; pending responses refresh authoritative status. Duo creates/invites/accepts/declines/leaves and leader queue; Solo and pre-Ready cancellation; versioned READY/decline. The account panel includes an explicit match-start status but does not launch ranked gameplay or enable a production queue. 

Tests use disposable PostgreSQL and loopback authenticated HTTP, plus linked engine-neutral Unity DTO/reader logic. The actual Unity Editor, physical RTL/layout, mobile accessibility, touch, network device latency and production rollout are not asserted.
