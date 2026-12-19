-- S08-W05-T04 versioned, authority-approved participation threshold;
-- no default 85 percent policy and no player-provided telemetry.
CREATE TABLE royal_participation_policies_v1 (
    version TEXT PRIMARY KEY CHECK(length(btrim(version)) BETWEEN 1 AND 128),
    minimum_basis_points INTEGER NOT NULL CHECK(minimum_basis_points BETWEEN 1 AND 10000),
    approval_id UUID NOT NULL UNIQUE,
    approved_at TIMESTAMPTZ NOT NULL
);
CREATE TABLE royal_participation_receipts_v1 (
    match_id UUID PRIMARY KEY REFERENCES recorded_matches(id),
    result_id UUID NOT NULL UNIQUE,
    evidence_id UUID NOT NULL UNIQUE,
    policy_version TEXT NOT NULL REFERENCES royal_participation_policies_v1(version),
    audit_sequence BIGINT NOT NULL CHECK(audit_sequence>0),
    audit_checksum TEXT NOT NULL CHECK(length(btrim(audit_checksum))>0),
    body JSONB NOT NULL,
    body_sha256 BYTEA NOT NULL CHECK(octet_length(body_sha256)=32)
);
