-- Protected pre-allocation receipt journal: opaque metadata, no card, seed,
-- nonce, match/account ID, proof, key material or permissions.
CREATE TABLE e04_preallocation_receipts_v1 (
    attempt_id UUID PRIMARY KEY,
    receipt_id UUID NOT NULL UNIQUE,
    utc_hour TIMESTAMPTZ NOT NULL,
    issued_at TIMESTAMPTZ NOT NULL,
    received_at TIMESTAMPTZ NOT NULL,
    key_fingerprint BYTEA NOT NULL CHECK(octet_length(key_fingerprint)=32),
    body BYTEA NOT NULL CHECK(octet_length(body) BETWEEN 1 AND 4096),
    signature BYTEA NOT NULL CHECK(octet_length(signature)=64),
    body_hash BYTEA NOT NULL CHECK(octet_length(body_hash)=32),
    CHECK(issued_at>=utc_hour AND received_at>=issued_at AND received_at<utc_hour+INTERVAL '1 hour'),
    CHECK(received_at-issued_at<=INTERVAL '2 minutes')
);
CREATE INDEX e04_preallocation_receipts_hour_v1 ON e04_preallocation_receipts_v1(utc_hour);
