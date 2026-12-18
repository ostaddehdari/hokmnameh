-- S12-W06-T04: append-only independent quality observations. The source of
-- verified review, delivery and consent must be supplied by a trusted host.
-- Public HTTP cannot write these rows. No raw feedback, account data in notices,
-- device identifiers or unconsented notification events are stored here.
CREATE TABLE royal_health_award_reviews_v1 (
    evidence_id UUID NOT NULL UNIQUE,
    match_id UUID NOT NULL,
    account_id UUID NOT NULL,
    reviewer_id UUID NOT NULL CHECK (reviewer_id<>account_id),
    accurate BOOLEAN NOT NULL,
    observed_at TIMESTAMPTZ NOT NULL,
    source_version TEXT NOT NULL CHECK (length(btrim(source_version)) BETWEEN 1 AND 128),
    PRIMARY KEY (match_id,account_id),
    FOREIGN KEY (match_id,account_id) REFERENCES royal_piece_awards_v1(match_id,account_id)
);
CREATE TABLE royal_health_claim_reviews_v1 (
    evidence_id UUID NOT NULL UNIQUE,
    account_id UUID NOT NULL,
    collection_id TEXT NOT NULL,
    collection_revision TEXT NOT NULL,
    reviewer_id UUID NOT NULL CHECK (reviewer_id<>account_id),
    held BOOLEAN NOT NULL,
    observed_at TIMESTAMPTZ NOT NULL,
    source_version TEXT NOT NULL CHECK (length(btrim(source_version)) BETWEEN 1 AND 128),
    PRIMARY KEY (account_id,collection_id,collection_revision),
    FOREIGN KEY (account_id,collection_id,collection_revision)
        REFERENCES royal_grant_outbox_v1(account_id,collection_id,collection_revision)
);
CREATE TABLE royal_health_notice_deliveries_v1 (
    evidence_id UUID PRIMARY KEY,
    consent_evidence_id UUID NOT NULL CHECK (consent_evidence_id<>evidence_id),
    observed_at TIMESTAMPTZ NOT NULL,
    source_version TEXT NOT NULL CHECK (length(btrim(source_version)) BETWEEN 1 AND 128)
);
CREATE INDEX royal_health_notice_cohort_v1 ON royal_health_notice_deliveries_v1(observed_at);
CREATE TABLE royal_health_notice_feedback_v1 (
    evidence_id UUID NOT NULL UNIQUE,
    delivery_id UUID PRIMARY KEY REFERENCES royal_health_notice_deliveries_v1(evidence_id),
    annoyed BOOLEAN NOT NULL,
    observed_at TIMESTAMPTZ NOT NULL,
    source_version TEXT NOT NULL CHECK (length(btrim(source_version)) BETWEEN 1 AND 128),
    CHECK (delivery_id<>evidence_id)
);
