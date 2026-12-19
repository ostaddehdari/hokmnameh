-- S07-W03-T02: authorized recovery decisions and immutable eligible free-game receipts.
-- No account status updates, queue enablement, automatic sanctions, or currency changes.
CREATE TABLE ranked_recovery_decisions_v1 (
  decision_id UUID PRIMARY KEY,
  account_id UUID NOT NULL REFERENCES accounts(id),
  reviewer_id UUID NOT NULL CHECK (reviewer_id <> account_id),
  policy_version TEXT NOT NULL CHECK (length(policy_version) BETWEEN 1 AND 64),
  reason TEXT NOT NULL CHECK (reason IN ('explicit_leave','verified_report')),
  begins_at TIMESTAMPTZ NOT NULL,
  ends_before TIMESTAMPTZ NOT NULL CHECK (ends_before > begins_at),
  required_completions INTEGER NOT NULL CHECK (required_completions BETWEEN 1 AND 10000),
  UNIQUE(decision_id,account_id)
);
CREATE INDEX ranked_recovery_account_window_v1 ON ranked_recovery_decisions_v1(account_id,begins_at,ends_before);
CREATE TABLE ranked_recovery_completions_v1 (
  decision_id UUID NOT NULL,
  account_id UUID NOT NULL,
  match_id UUID NOT NULL REFERENCES recorded_matches(id),
  adjudication_id UUID NOT NULL UNIQUE,
  completed_at TIMESTAMPTZ NOT NULL,
  PRIMARY KEY(decision_id,match_id),
  UNIQUE(account_id,match_id),
  FOREIGN KEY(decision_id,account_id) REFERENCES ranked_recovery_decisions_v1(decision_id,account_id)
);
