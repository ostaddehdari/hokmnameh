-- S08-W05-T01: immutable, audit-bound final ranked adjudication receipt.
CREATE TABLE ranked_match_adjudications_v1 (
    match_id UUID PRIMARY KEY REFERENCES ranked_match_starts_v1(match_id),
    result_id UUID NOT NULL UNIQUE REFERENCES royal_participation_receipts_v1(result_id),
    approval_evidence_id UUID NOT NULL UNIQUE,
    participation_policy TEXT NOT NULL REFERENCES royal_participation_policies_v1(version),
    audit_sequence BIGINT NOT NULL CHECK(audit_sequence>0),
    audit_checksum TEXT NOT NULL CHECK(length(audit_checksum)=64),
    body JSONB NOT NULL,
    body_sha256 BYTEA NOT NULL CHECK(octet_length(body_sha256)=32)
);
