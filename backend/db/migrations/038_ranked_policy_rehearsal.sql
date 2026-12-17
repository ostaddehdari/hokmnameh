-- S07-W07 internal rehearsal registry. No production ranked pointer is created.
CREATE TABLE ranked_policy_rehearsal_versions_v1 (
  version TEXT PRIMARY KEY CHECK (length(version) BETWEEN 1 AND 64),
  body TEXT NOT NULL CHECK (length(body) BETWEEN 1 AND 32768),
  author_id UUID NOT NULL,
  body_hash BYTEA NOT NULL CHECK(octet_length(body_hash)=32),
  dry_run_id UUID UNIQUE,
  dry_run_cases INTEGER CHECK(dry_run_cases>0),
  CHECK((dry_run_id IS NULL)=(dry_run_cases IS NULL))
);
CREATE TABLE ranked_policy_rehearsal_pointer_v1 (
  singleton BOOLEAN PRIMARY KEY CHECK(singleton),
  version TEXT REFERENCES ranked_policy_rehearsal_versions_v1(version),
  revision BIGINT NOT NULL CHECK(revision>=0)
);
INSERT INTO ranked_policy_rehearsal_pointer_v1(singleton,version,revision) VALUES(true,NULL,0);
CREATE TABLE ranked_policy_rehearsal_transitions_v1 (
  receipt_id UUID PRIMARY KEY, revision BIGINT NOT NULL UNIQUE CHECK(revision>0),
  from_version TEXT REFERENCES ranked_policy_rehearsal_versions_v1(version),
  to_version TEXT NOT NULL REFERENCES ranked_policy_rehearsal_versions_v1(version),
  action TEXT NOT NULL CHECK(action IN('publish-rehearsal','rollback-rehearsal')),
  reviewer_id UUID NOT NULL
);
