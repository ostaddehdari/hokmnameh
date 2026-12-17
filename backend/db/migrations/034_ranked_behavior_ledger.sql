-- S07-W03-T01: additive internal ranked behavior evidence ledger, no sanctions or admission state.
CREATE TABLE ranked_behavior_origins_v1 (
  is_report BOOLEAN NOT NULL,
  source_id UUID NOT NULL CHECK(source_id <> '00000000-0000-0000-0000-000000000000'),
  key_account_id UUID NOT NULL,
  match_id UUID NOT NULL REFERENCES recorded_matches(id),
  account_id UUID NOT NULL REFERENCES accounts(id),
  seat INTEGER NOT NULL CHECK(seat BETWEEN 0 AND 3),
  fact INTEGER NOT NULL CHECK(fact BETWEEN 1 AND 4),
  evidence_id UUID NOT NULL CHECK(evidence_id <> '00000000-0000-0000-0000-000000000000'),
  terminal_sequence BIGINT,
  leave_sequence BIGINT,
  reviewer_id UUID,
  created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
  PRIMARY KEY(is_report,source_id,key_account_id),
  CHECK(
    (is_report AND key_account_id='00000000-0000-0000-0000-000000000000' AND fact=4
      AND terminal_sequence IS NULL AND leave_sequence IS NULL AND reviewer_id IS NOT NULL
      AND reviewer_id<>account_id AND reviewer_id<>'00000000-0000-0000-0000-000000000000')
    OR
    (NOT is_report AND source_id=match_id AND key_account_id=account_id AND reviewer_id IS NULL
      AND terminal_sequence IS NOT NULL AND terminal_sequence>0
      AND ((fact=1 AND leave_sequence IS NOT NULL AND leave_sequence>0 AND leave_sequence<terminal_sequence)
        OR (fact IN (2,3) AND leave_sequence IS NULL)))
  )
);
CREATE INDEX ranked_behavior_origin_account_v1_idx ON ranked_behavior_origins_v1(account_id);

CREATE TABLE ranked_behavior_corrections_v1 (
  is_report BOOLEAN NOT NULL,
  source_id UUID NOT NULL,
  key_account_id UUID NOT NULL,
  reviewer_id UUID NOT NULL CHECK(reviewer_id<>'00000000-0000-0000-0000-000000000000'),
  decision_id UUID NOT NULL UNIQUE CHECK(decision_id<>'00000000-0000-0000-0000-000000000000'),
  reason INTEGER NOT NULL CHECK(reason BETWEEN 1 AND 3),
  created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
  PRIMARY KEY(is_report,source_id,key_account_id),
  FOREIGN KEY(is_report,source_id,key_account_id) REFERENCES ranked_behavior_origins_v1(is_report,source_id,key_account_id)
);
