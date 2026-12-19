-- S08-W07-T04: explicit approved immutable schedule for an exact published collection revision.
CREATE TABLE royal_collection_schedules_v1 (
  collection_id TEXT NOT NULL, collection_revision TEXT NOT NULL,
  policy_id TEXT NOT NULL, policy_revision TEXT NOT NULL,
  period SMALLINT NOT NULL CHECK(period IN (0,1)),
  season_id TEXT, starts_at TIMESTAMPTZ, ends_before TIMESTAMPTZ, archive_policy SMALLINT,
  approval_id UUID NOT NULL UNIQUE, approved_at TIMESTAMPTZ NOT NULL,
  PRIMARY KEY(collection_id,collection_revision),
  FOREIGN KEY(collection_id,collection_revision) REFERENCES royal_collection_registry_v1(collection_id,revision),
  CHECK((period=0 AND season_id IS NULL AND starts_at IS NULL AND ends_before IS NULL AND archive_policy IS NULL)
     OR (period=1 AND season_id IS NOT NULL AND starts_at IS NOT NULL AND ends_before IS NOT NULL AND ends_before>starts_at AND archive_policy IS NOT NULL AND archive_policy IN (0,1)))
);
CREATE TRIGGER royal_collection_schedule_immutable_v1 BEFORE UPDATE OR DELETE ON royal_collection_schedules_v1
FOR EACH ROW EXECUTE FUNCTION royal_reject_revision_change_v1();
