-- S08-W06-T05: use the existing audited lifecycle as the only availability authority.
-- An old standalone availability row never implies permission to activate.
-- Preserve the old table/data for audit; backfill only missing canonical rows as paused.
INSERT INTO royal_content_availability_v1(collection_id,collection_revision,published_at,lifecycle_version,lifecycle_status,changed_at)
SELECT collection_id,revision,approved_at,1,2,approved_at FROM royal_collection_registry_v1
ON CONFLICT(collection_id,collection_revision) DO NOTHING;
COMMENT ON TABLE royal_collection_availability_v1 IS 'Legacy pre-lifecycle rehearsal; no longer used to authorize focus or victory.';
