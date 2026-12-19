-- S08-W01-T02: immutable cosmetic catalog versions and authorized timed entitlements.
CREATE TABLE cosmetic_catalog_versions_v1 (
  revision TEXT NOT NULL CHECK(length(revision) BETWEEN 1 AND 64),
  item_id TEXT NOT NULL CHECK(length(item_id) BETWEEN 1 AND 64),
  kind TEXT NOT NULL CHECK(kind IN('avatar','card-back','table')),
  asset_key TEXT NOT NULL CHECK(length(asset_key) BETWEEN 1 AND 64),
  available_from TIMESTAMPTZ, available_until TIMESTAMPTZ,
  PRIMARY KEY(revision,item_id), UNIQUE(revision,item_id,kind),
  CHECK(available_from IS NULL OR available_until IS NULL OR available_from<available_until)
);
CREATE TABLE cosmetic_entitlements_v1 (
  evidence_id UUID PRIMARY KEY,
  account_id UUID NOT NULL REFERENCES accounts(id),
  revision TEXT NOT NULL, item_id TEXT NOT NULL, kind TEXT NOT NULL,
  granted_at TIMESTAMPTZ NOT NULL, expires_at TIMESTAMPTZ,
  FOREIGN KEY(revision,item_id,kind) REFERENCES cosmetic_catalog_versions_v1(revision,item_id,kind),
  UNIQUE(evidence_id,account_id,kind),
  CHECK(expires_at IS NULL OR expires_at>granted_at)
);
CREATE INDEX cosmetic_entitlements_account_v1 ON cosmetic_entitlements_v1(account_id,kind,granted_at);
CREATE TABLE cosmetic_equipment_v1 (
  account_id UUID NOT NULL, kind TEXT NOT NULL, evidence_id UUID NOT NULL,
  equipped_at TIMESTAMPTZ NOT NULL,
  PRIMARY KEY(account_id,kind),
  FOREIGN KEY(evidence_id,account_id,kind) REFERENCES cosmetic_entitlements_v1(evidence_id,account_id,kind)
);
