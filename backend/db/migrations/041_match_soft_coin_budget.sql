-- S08-W01-T03: per-account/match soft-coin budget and atomic wallet settlement.
-- No award backfill or automatic consumer.
CREATE TABLE match_soft_coin_budget_v1 (
  account_id UUID NOT NULL REFERENCES accounts(id),
  match_id UUID NOT NULL REFERENCES recorded_matches(id),
  result_id UUID NOT NULL,
  adjudicated_at TIMESTAMPTZ NOT NULL,
  day_utc DATE NOT NULL,
  amount BIGINT NOT NULL CHECK(amount>0),
  daily_limit BIGINT NOT NULL CHECK(daily_limit>0 AND amount<=daily_limit),
  policy_version TEXT NOT NULL CHECK(length(policy_version) BETWEEN 1 AND 128),
  ledger_evidence_id UUID NOT NULL UNIQUE,
  is_compensation BOOLEAN NOT NULL DEFAULT false CHECK(NOT is_compensation),
  PRIMARY KEY(account_id,match_id),
  FOREIGN KEY(ledger_evidence_id,is_compensation) REFERENCES wallet_ledger_v1(evidence_id,is_compensation),
  CHECK(day_utc=(adjudicated_at AT TIME ZONE 'UTC')::date)
);
CREATE INDEX match_soft_coin_day_v1 ON match_soft_coin_budget_v1(account_id,day_utc);
