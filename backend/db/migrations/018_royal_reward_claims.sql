-- S08-W06-T01..T04. Empty additive schema; no entitlement backfill, grant,
-- public route, consumer scheduling or content publication in this migration.
-- All writes are internal, serialized under the locked account row.
CREATE TABLE royal_completions_v1 (
    account_id UUID NOT NULL REFERENCES accounts(id),
    collection_id TEXT NOT NULL CHECK (length(btrim(collection_id)) > 0),
    collection_revision TEXT NOT NULL CHECK (length(btrim(collection_revision)) > 0),
    completed_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (account_id, collection_id, collection_revision)
);

CREATE TABLE royal_entitlements_v1 (
    account_id UUID NOT NULL,
    collection_id TEXT NOT NULL,
    collection_revision TEXT NOT NULL,
    reward_id TEXT NOT NULL CHECK (length(btrim(reward_id)) > 0),
    reward_revision TEXT NOT NULL CHECK (length(btrim(reward_revision)) > 0),
    reward_kind SMALLINT NOT NULL CHECK (reward_kind BETWEEN 1 AND 7),
    asset_key TEXT NOT NULL CHECK (length(btrim(asset_key)) > 0),
    entitled_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (account_id, collection_id, collection_revision),
    FOREIGN KEY (account_id, collection_id, collection_revision)
        REFERENCES royal_completions_v1(account_id, collection_id, collection_revision),
    UNIQUE (account_id, collection_id, collection_revision, reward_id, reward_revision)
);

CREATE TABLE royal_claims_v1 (
    account_id UUID NOT NULL,
    collection_id TEXT NOT NULL,
    collection_revision TEXT NOT NULL,
    first_request_id UUID NOT NULL,
    requested_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (account_id, collection_id, collection_revision),
    FOREIGN KEY (account_id, collection_id, collection_revision)
        REFERENCES royal_entitlements_v1(account_id, collection_id, collection_revision)
);

CREATE TABLE royal_claim_requests_v1 (
    account_id UUID NOT NULL,
    request_id UUID NOT NULL,
    collection_id TEXT NOT NULL,
    collection_revision TEXT NOT NULL,
    recorded_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (account_id, request_id),
    FOREIGN KEY (account_id, collection_id, collection_revision)
        REFERENCES royal_claims_v1(account_id, collection_id, collection_revision)
);

CREATE TABLE royal_grant_outbox_v1 (
    account_id UUID NOT NULL,
    collection_id TEXT NOT NULL,
    collection_revision TEXT NOT NULL,
    reward_id TEXT NOT NULL,
    reward_revision TEXT NOT NULL,
    enqueued_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (account_id, collection_id, collection_revision),
    FOREIGN KEY (account_id, collection_id, collection_revision)
        REFERENCES royal_claims_v1(account_id, collection_id, collection_revision),
    FOREIGN KEY (account_id, collection_id, collection_revision, reward_id, reward_revision)
        REFERENCES royal_entitlements_v1(account_id, collection_id, collection_revision, reward_id, reward_revision),
    UNIQUE (account_id, collection_id, collection_revision, reward_id, reward_revision)
);
CREATE INDEX idx_royal_grant_outbox_order_v1 ON royal_grant_outbox_v1
    (enqueued_at, account_id, collection_id, collection_revision);

-- Permanent, non-tradable cosmetic ownership; no currency, price, expiry,
-- balance, competitive effects or public transfer field is represented.
CREATE TABLE royal_cosmetic_inventory_v1 (
    account_id UUID NOT NULL REFERENCES accounts(id),
    reward_id TEXT NOT NULL CHECK (length(btrim(reward_id)) > 0),
    reward_revision TEXT NOT NULL CHECK (length(btrim(reward_revision)) > 0),
    reward_kind SMALLINT NOT NULL CHECK (reward_kind BETWEEN 1 AND 7),
    asset_key TEXT NOT NULL CHECK (length(btrim(asset_key)) > 0),
    granted_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (account_id, reward_id, reward_revision)
);

CREATE TABLE royal_grant_settlements_v1 (
    account_id UUID NOT NULL,
    collection_id TEXT NOT NULL,
    collection_revision TEXT NOT NULL,
    reward_id TEXT NOT NULL,
    reward_revision TEXT NOT NULL,
    settled_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (account_id, collection_id, collection_revision),
    FOREIGN KEY (account_id, collection_id, collection_revision, reward_id, reward_revision)
        REFERENCES royal_grant_outbox_v1(account_id, collection_id, collection_revision, reward_id, reward_revision),
    FOREIGN KEY (account_id, reward_id, reward_revision)
        REFERENCES royal_cosmetic_inventory_v1(account_id, reward_id, reward_revision)
);

-- S08-W06-T05: availability is separate from immutable published content.
-- Approved registry initialization starts paused. Only a versioned, authorized
-- lifecycle transition may activate, pause or archive the exact revision.
CREATE TABLE royal_content_availability_v1 (
    collection_id TEXT NOT NULL CHECK (length(btrim(collection_id)) > 0),
    collection_revision TEXT NOT NULL CHECK (length(btrim(collection_revision)) > 0),
    published_at TIMESTAMPTZ NOT NULL,
    lifecycle_version BIGINT NOT NULL CHECK (lifecycle_version > 0),
    lifecycle_status SMALLINT NOT NULL CHECK (lifecycle_status BETWEEN 1 AND 3),
    changed_at TIMESTAMPTZ NOT NULL CHECK (changed_at >= published_at),
    PRIMARY KEY (collection_id, collection_revision),
    CHECK (lifecycle_version > 1 OR (lifecycle_status = 2 AND changed_at = published_at))
);

CREATE TABLE royal_content_audit_v1 (
    evidence_id UUID PRIMARY KEY,
    authorized_admin UUID NOT NULL,
    collection_id TEXT NOT NULL,
    collection_revision TEXT NOT NULL,
    from_version BIGINT NOT NULL CHECK (from_version > 0),
    to_version BIGINT NOT NULL CHECK (to_version > from_version AND to_version - from_version = 1),
    from_status SMALLINT NOT NULL CHECK (from_status IN (1,2)),
    to_status SMALLINT NOT NULL CHECK (to_status BETWEEN 1 AND 3 AND to_status <> from_status),
    reason TEXT NOT NULL CHECK (length(btrim(reason)) BETWEEN 1 AND 500 AND length(reason) <= 500),
    changed_at TIMESTAMPTZ NOT NULL,
    FOREIGN KEY (collection_id, collection_revision)
        REFERENCES royal_content_availability_v1(collection_id, collection_revision),
    UNIQUE (collection_id, collection_revision, to_version),
    UNIQUE (evidence_id, collection_id, collection_revision, to_version, to_status)
);

CREATE TABLE royal_content_notification_outbox_v1 (
    evidence_id UUID PRIMARY KEY,
    collection_id TEXT NOT NULL,
    collection_revision TEXT NOT NULL,
    lifecycle_version BIGINT NOT NULL,
    lifecycle_status SMALLINT NOT NULL,
    enqueued_at TIMESTAMPTZ NOT NULL,
    FOREIGN KEY (evidence_id, collection_id, collection_revision, lifecycle_version, lifecycle_status)
        REFERENCES royal_content_audit_v1(evidence_id, collection_id, collection_revision, to_version, to_status)
);
CREATE INDEX idx_royal_content_notice_order_v1 ON royal_content_notification_outbox_v1
    (enqueued_at, evidence_id);
