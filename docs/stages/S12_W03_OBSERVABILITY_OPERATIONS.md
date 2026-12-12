# S12-W03 — Observability and release operations

| Task | Implementation |
|---|---|
| S12-W03-T01 | API middleware assigns a server-only request ID, emits bounded aggregates with native OpenTelemetry-compatible instrumentation, and writes budgeted structured log events. |
| S12-W03-T02 | The existing watch-health transport accepts only HTTP 2xx, keeps the receiver URL out of curl's arguments and diagnostics, and confines its local HTTP exception to CI. The incident runbook uses the established backup, isolated restore, and code rollback scripts. |
| S12-W03-T03 | The offline verifier requires authorized signed policy and staging evidence for the exact source commit and signed Android artifact, four physical devices, crash-rate thresholds, security review, and recovery/rollback. |

## Telemetry contract

The API assigns an opaque, 32-character `X-Request-ID` on every response that
starts through the middleware. It ignores caller-selected IDs and keeps the
request ID out of metric dimensions. If a trace is collected, this ID is the
new detached span's W3C trace ID. Subscribe the platform OpenTelemetry SDK to
the exact meter and activity source `Hokmnameh.Operations` (instrumentation v1.0.0).
The application does not install an exporter or register a metrics route.

| Instrument | Type | Dimensions |
|---|---|---|
| `hokmnameh.request.count` | Monotonic counter | `hokm.operation`, `http.request.method`, `hokm.outcome` |
| `hokmnameh.request.in_flight` | Up/down counter including open WebSocket scopes | None |
| `hokmnameh.http.request.duration` | Histogram in seconds | Same bounded categories as request count |
| `hokmnameh.websocket.request.lifetime` | Separate WebSocket duration histogram in seconds | Same bounded categories as request count |
| `hokmnameh.operation.log.suppressed` | Monotonic counter | `hokm.log.kind` with only `failure` or `slow` |

Concrete URLs, query strings, headers, IPs, payloads, database strings,
identities, hidden hands, and seeds are outside these instruments. Operation
labels are selected by compiled endpoint template and never include the
template itself. HTTP methods and outcomes are fixed-domain labels. Each
trace adds the same bounded categories and the safe integer HTTP status when
known. The custom log includes only that independent request ID, classified
operation, method, safe status, and elapsed milliseconds. Server failures
have a 60/minute process budget and slow non-WebSocket requests have a
separate 30/minute budget. Aggregate metrics remain available when logs are
suppressed.

The platform's ordinary HTTP, proxy, Npgsql, and Kestrel logs and automatic
instrumentation are separate sources. Export this named source and meter only
until those sources' own redaction has been approved. If platform log scopes
are attached, allowlist this provider's structured fields before forwarding;
proxy and framework scopes may carry request targets. Do not enable HTTP
body/header logging, indiscriminate spans, Npgsql statement logging, or verbose
curl output. Consult [the incident runbook](../operations/S12_INCIDENT_RESPONSE.md)
for dashboard and escalation guidance.

## Acceptance

The release gate consumes externally approved policy and signed evidence and
does not start Docker, request telemetry data, run tests, build Android, or
deploy. See the [evidence contract](../qa/S12_RELEASE_EVIDENCE.md). No release
policy or thresholds are approved by this commit. Collector provisioning,
real alert receiver verification, a separately authorized disaster-recovery
exercise, and artifact/device evidence remain outstanding. No tests or
deployment were initiated for this work.
