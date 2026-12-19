# S07-W07-T03: receipt-backed admin dashboard
Migration 049 adds immutable terminal telemetry receipts with exact replay, conflicting replay rejection and indexed UTC report windows. Read uses one repeatable-read transaction, refuses incomplete reports above the existing 10,000-row bound, and exposes only aggregate queue/calibration groups. Queue waits, Mixed share, Ready acceptance and prediction percentiles retain null for absent denominators. The calibration table includes sample counts, probability bins, forecasts, observed outcome and Brier score.
The Persian admin dashboard and aggregate JSON are GET-only and use the existing AdminPortal session, no-store headers and explicit Development flag Hokm:Ranked:DevelopmentDashboardEnabled. A host without the flag or Production has no route. No operator upload route, real-player identifiers, default synthetic data, policy approval or live collector activation is implied. Trusted receipt producers must supply terminal adjudicated evidence and official league dimensions before real operational coverage can be claimed. Isolated PostgreSQL and HTTP fixtures cover replay, time window, auth boundary, no private IDs and rendering; fixture admin predicate is not the actual login mechanism.

## Follow-up: calibration cohort provenance

New trusted in-process calibration receipts require both a bounded exact
policy version and model version. Aggregate groups include both immutable
identifiers in addition to lineup, skill band and probability bin; different
versions are not pooled. Pre-existing JSON receipts with neither version
remain immutable and counted as unversioned, outside calibration aggregates.
Partial/invalid version identifiers and conflicting match replays fail closed.
The dashboard exposes total, unversioned count and version columns without
player/match identifiers. No SQL schema migration is necessary for the JSONB
body extension; no old data is updated or deleted. Version labels are trusted
producer metadata, not proof of actual model provenance, approval or accuracy.
Isolated synthetic data/DB/HTTP tests are not the required real adjudicated
cohort, calibration or policy approval.

### Durable receipt integrity (candidate)
The read window binds each JSON receipt ID to its database primary key and each queue terminal timestamp to `observed_at`. Required non-null fields must be present before deserialization, so an absent adjudicated outcome or probability cannot become a default observation. A malformed, misbound or semantically invalid receipt rejects the entire selected window with a non-cacheable `503 telemetry_invalid`; no partial aggregate or row identity is exposed. Calibration observation time is trusted database metadata: there is no corresponding payload field to compare. Existing unversioned receipts with complete historical core fields remain counted separately, not rewritten or treated as versioned. Isolated PostgreSQL/HTTP fixtures do not prove genuine adjudication or calibration.
