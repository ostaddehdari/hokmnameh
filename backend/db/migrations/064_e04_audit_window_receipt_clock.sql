-- Preserve unknown receipt clocks on existing rows. Only new inserts receive a clock.
-- Legacy rows remain readable but cannot establish strict preallocation completeness.
ALTER TABLE e04_independent_audit_windows_v1 ADD COLUMN received_at TIMESTAMPTZ;
ALTER TABLE e04_independent_audit_windows_v1 ALTER COLUMN received_at SET DEFAULT statement_timestamp();
