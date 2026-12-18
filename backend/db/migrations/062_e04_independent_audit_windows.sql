-- Protected metadata only. No PII, match IDs, seeds, card material, or proofs.
-- No keys, account/API permissions or production authority are provisioned.
CREATE TABLE e04_independent_audit_windows_v1 (
    scope_from TIMESTAMPTZ NOT NULL,
    scope_until TIMESTAMPTZ NOT NULL,
    stream TEXT NOT NULL CHECK(stream IN ('intake','anchors')),
    receipt_id UUID NOT NULL UNIQUE,
    key_fingerprint BYTEA NOT NULL CHECK(octet_length(key_fingerprint)=32),
    body BYTEA NOT NULL CHECK(octet_length(body) BETWEEN 1 AND 24000000),
    signature BYTEA NOT NULL CHECK(octet_length(signature)=64),
    body_hash BYTEA NOT NULL CHECK(octet_length(body_hash)=32),
    PRIMARY KEY(scope_from,scope_until,stream),
    CHECK(scope_from<scope_until AND scope_until-scope_from<=INTERVAL '31 days')
);
