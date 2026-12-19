-- S08-W04-T05: non-spendable append-only victory history, separate from pieces and wallet.
CREATE TABLE royal_victory_policies_v1 (
  revision TEXT PRIMARY KEY, approval_id UUID NOT NULL UNIQUE, approved_at TIMESTAMPTZ NOT NULL
);
CREATE TABLE royal_victory_policy_collections_v1 (
  policy_revision TEXT NOT NULL REFERENCES royal_victory_policies_v1(revision),
  collection_id TEXT NOT NULL CHECK(collection_id IN ('CROWN_GOLD_01','SEA','DESERT','FOREST')),
  collection_revision TEXT NOT NULL,
  PRIMARY KEY(policy_revision,collection_id),
  FOREIGN KEY(collection_id,collection_revision) REFERENCES royal_collection_registry_v1(collection_id,revision)
);
CREATE TABLE royal_victory_records_v1 (
  match_id UUID NOT NULL REFERENCES recorded_matches(id), account_id UUID NOT NULL REFERENCES accounts(id),
  result_id UUID NOT NULL, policy_revision TEXT NOT NULL REFERENCES royal_victory_policies_v1(revision),
  recorded_at TIMESTAMPTZ NOT NULL DEFAULT clock_timestamp(),
  PRIMARY KEY(match_id,account_id)
);
CREATE TRIGGER royal_victory_policy_immutable_v1 BEFORE UPDATE OR DELETE ON royal_victory_policies_v1
FOR EACH ROW EXECUTE FUNCTION royal_reject_revision_change_v1();
CREATE TRIGGER royal_victory_required_immutable_v1 BEFORE UPDATE OR DELETE ON royal_victory_policy_collections_v1
FOR EACH ROW EXECUTE FUNCTION royal_reject_revision_change_v1();
CREATE TRIGGER royal_victory_record_immutable_v1 BEFORE UPDATE OR DELETE ON royal_victory_records_v1
FOR EACH ROW EXECUTE FUNCTION royal_reject_revision_change_v1();
