-- S10-W01: approved inline inventory and internal billing receipts.
-- No campaign, consent, active creative or public handler is seeded.
CREATE TABLE ad_campaign_revisions_v1 (
    campaign_id UUID NOT NULL,
    revision INTEGER NOT NULL CHECK (revision > 0),
    creative_asset_id TEXT NOT NULL CHECK (creative_asset_id ~ '^[A-Za-z0-9._-]{1,128}$'),
    slot SMALLINT NOT NULL CHECK (slot BETWEEN 1 AND 3),
    starts_at TIMESTAMPTZ NOT NULL,
    ends_at TIMESTAMPTZ NOT NULL CHECK (ends_at > starts_at),
    region_code TEXT CHECK (region_code ~ '^[A-Z]{2}(-[A-Z0-9]{1,3})?$'),
    minimum_level INTEGER,
    maximum_level INTEGER,
    device_class SMALLINT CHECK (device_class BETWEEN 1 AND 4),
    minimum_visible_ms INTEGER NOT NULL CHECK (minimum_visible_ms BETWEEN 1000 AND 60000),
    minimum_visible_bp INTEGER NOT NULL CHECK (minimum_visible_bp BETWEEN 5000 AND 10000),
    approval_id UUID NOT NULL UNIQUE,
    approved_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (campaign_id, revision),
    UNIQUE (campaign_id, revision, slot),
    CHECK ((minimum_level IS NULL AND maximum_level IS NULL)
        OR (minimum_level IS NOT NULL AND maximum_level IS NOT NULL
            AND minimum_level > 0 AND maximum_level >= minimum_level))
);

CREATE TABLE ad_targeting_consents_v1 (
    account_id UUID PRIMARY KEY REFERENCES accounts(id) ON DELETE CASCADE,
    revision BIGINT NOT NULL CHECK (revision > 0),
    allow_region BOOLEAN NOT NULL,
    allow_level BOOLEAN NOT NULL,
    allow_device BOOLEAN NOT NULL
);

CREATE TABLE ad_placements_v1 (
    placement_id UUID PRIMARY KEY,
    campaign_id UUID NOT NULL,
    revision INTEGER NOT NULL,
    slot SMALLINT NOT NULL,
    account_id UUID NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
    session_id UUID NOT NULL,
    scope_session_id UUID,
    match_id UUID REFERENCES recorded_matches(id) ON DELETE CASCADE,
    consent_revision BIGINT NOT NULL CHECK (consent_revision >= 0),
    issued_at TIMESTAMPTZ NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL CHECK (expires_at > issued_at),
    FOREIGN KEY (campaign_id, revision, slot) REFERENCES ad_campaign_revisions_v1(campaign_id, revision, slot),
    UNIQUE NULLS NOT DISTINCT (campaign_id, slot, account_id, scope_session_id, match_id),
    CHECK ((slot = 3 AND match_id IS NOT NULL AND scope_session_id IS NULL)
        OR (slot IN (1, 2) AND match_id IS NULL AND scope_session_id IS NOT NULL AND scope_session_id = session_id))
);

CREATE TABLE ad_impression_receipts_v1 (
    placement_id UUID PRIMARY KEY,
    campaign_id UUID NOT NULL,
    revision INTEGER NOT NULL,
    slot SMALLINT NOT NULL,
    evidence_id UUID NOT NULL UNIQUE,
    render_digest BYTEA NOT NULL CHECK (octet_length(render_digest) = 32),
    recorded_at TIMESTAMPTZ NOT NULL,
    FOREIGN KEY (campaign_id, revision, slot) REFERENCES ad_campaign_revisions_v1(campaign_id, revision, slot)
);

CREATE INDEX ad_impression_receipts_recorded_at_v1 ON ad_impression_receipts_v1(recorded_at);
