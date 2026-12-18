-- S08-W01: internal game-currency ledger. Empty, no balance backfill or purchase provider.
CREATE TABLE wallet_balances_v1 (
  account_id UUID NOT NULL REFERENCES accounts(id),
  currency SMALLINT NOT NULL CHECK(currency IN(1,2)),
  balance BIGINT NOT NULL DEFAULT 0 CHECK(balance>=0),
  version BIGINT NOT NULL DEFAULT 0 CHECK(version>=0),
  PRIMARY KEY(account_id,currency)
);
CREATE TABLE wallet_ledger_v1 (
  evidence_id UUID NOT NULL,
  is_compensation BOOLEAN NOT NULL,
  account_id UUID NOT NULL,
  currency SMALLINT NOT NULL,
  delta BIGINT NOT NULL CHECK(delta<>0 AND delta<>-9223372036854775808),
  policy_version TEXT NOT NULL CHECK(length(btrim(policy_version)) BETWEEN 1 AND 128),
  correction_evidence_id UUID UNIQUE,
  balance_before BIGINT NOT NULL CHECK(balance_before>=0),
  balance_after BIGINT NOT NULL CHECK(balance_after>=0),
  balance_version BIGINT NOT NULL CHECK(balance_version>0),
  recorded_at TIMESTAMPTZ NOT NULL DEFAULT now(),
  PRIMARY KEY(evidence_id,is_compensation),
  FOREIGN KEY(account_id,currency) REFERENCES wallet_balances_v1(account_id,currency),
  UNIQUE(account_id,currency,balance_version),
  CHECK(balance_after::numeric=balance_before::numeric+delta::numeric),
  CHECK((is_compensation AND correction_evidence_id IS NOT NULL AND correction_evidence_id<>evidence_id)
    OR (NOT is_compensation AND correction_evidence_id IS NULL))
);
