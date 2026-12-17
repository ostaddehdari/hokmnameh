-- S08-W02: trusted match charge, immutable cycle policy and limited cosmetic pool.
CREATE TABLE lucky_card_cycles_v1 (
  cycle_id UUID PRIMARY KEY, account_id UUID NOT NULL REFERENCES accounts(id),
  policy_version TEXT NOT NULL CHECK(length(policy_version) BETWEEN 1 AND 128),
  required_charges INTEGER NOT NULL CHECK(required_charges BETWEEN 1 AND 1000),
  charged INTEGER NOT NULL CHECK(charged BETWEEN 0 AND required_charges),
  ready_at TIMESTAMPTZ, claimed_at TIMESTAMPTZ,
  UNIQUE(cycle_id,account_id),
  CHECK((charged=required_charges)=(ready_at IS NOT NULL)),
  CHECK(claimed_at IS NULL OR (ready_at IS NOT NULL AND claimed_at>=ready_at))
);
CREATE UNIQUE INDEX lucky_card_active_account_v1 ON lucky_card_cycles_v1(account_id) WHERE claimed_at IS NULL;
CREATE TABLE lucky_card_charges_v1 (
  account_id UUID NOT NULL, match_id UUID NOT NULL REFERENCES recorded_matches(id),
  cycle_id UUID NOT NULL, result_id UUID NOT NULL, adjudicated_at TIMESTAMPTZ NOT NULL,
  PRIMARY KEY(account_id,match_id),
  FOREIGN KEY(cycle_id,account_id) REFERENCES lucky_card_cycles_v1(cycle_id,account_id)
);
CREATE INDEX lucky_card_cycle_charges_v1 ON lucky_card_charges_v1(cycle_id);
CREATE TABLE lucky_card_pools_v1 (
  pool_id UUID PRIMARY KEY, opens_at TIMESTAMPTZ NOT NULL UNIQUE,
  revision TEXT NOT NULL, item_id TEXT NOT NULL, kind TEXT NOT NULL,
  capacity INTEGER NOT NULL CHECK(capacity BETWEEN 1 AND 10000),
  CHECK((opens_at AT TIME ZONE 'UTC')::time='00:00:00'::time),
  FOREIGN KEY(revision,item_id,kind) REFERENCES cosmetic_catalog_versions_v1(revision,item_id,kind)
);
CREATE TABLE lucky_card_claims_v1 (
  cycle_id UUID PRIMARY KEY, account_id UUID NOT NULL, pool_id UUID NOT NULL REFERENCES lucky_card_pools_v1(pool_id),
  cosmetic_id TEXT NOT NULL, claimed_at TIMESTAMPTZ NOT NULL, expires_before TIMESTAMPTZ NOT NULL,
  entitlement_evidence_id UUID NOT NULL UNIQUE REFERENCES cosmetic_entitlements_v1(evidence_id),
  FOREIGN KEY(cycle_id,account_id) REFERENCES lucky_card_cycles_v1(cycle_id,account_id),
  CHECK(expires_before=claimed_at+interval '24 hours')
);
CREATE INDEX lucky_card_pool_claims_v1 ON lucky_card_claims_v1(pool_id);
