-- S07-W07-T03: append-only trusted dashboard receipts. No player identifiers or public writer.
CREATE TABLE ranked_queue_kpi_receipts_v1 (
    ticket_id UUID PRIMARY KEY,
    observed_at TIMESTAMPTZ NOT NULL,
    body JSONB NOT NULL CHECK (jsonb_typeof(body)='object')
);
CREATE INDEX ranked_queue_kpi_observed_v1 ON ranked_queue_kpi_receipts_v1(observed_at,ticket_id);
CREATE TABLE ranked_calibration_kpi_receipts_v1 (
    match_id UUID PRIMARY KEY,
    observed_at TIMESTAMPTZ NOT NULL,
    body JSONB NOT NULL CHECK (jsonb_typeof(body)='object')
);
CREATE INDEX ranked_calibration_kpi_observed_v1 ON ranked_calibration_kpi_receipts_v1(observed_at,match_id);
