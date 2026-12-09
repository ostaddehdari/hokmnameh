-- S04-W01-T02/T03, S02-W08-T02: transactional public-event chain.
-- Existing matches retain their rows; the first new append records an explicitly
-- local origin for the existing prefix. An origin is not an external attestation.
CREATE TABLE match_event_chain_heads_v1 (
    match_id UUID PRIMARY KEY REFERENCES recorded_matches(id) ON DELETE CASCADE,
    origin_sequence BIGINT NOT NULL CHECK (origin_sequence >= 0),
    origin_hash BYTEA NOT NULL CHECK (octet_length(origin_hash) = 32),
    state_version BIGINT NOT NULL CHECK (state_version >= origin_sequence),
    started_round BIGINT NOT NULL CHECK (started_round BETWEEN 0 AND 2147483647),
    last_round BIGINT NOT NULL CHECK (last_round BETWEEN 1 AND 2147483647),
    last_hash BYTEA NOT NULL CHECK (octet_length(last_hash) = 32),
    created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    CHECK (last_round >= started_round AND last_round <= started_round + 1)
);

CREATE TABLE match_event_chain_links_v1 (
    match_id UUID NOT NULL REFERENCES match_event_chain_heads_v1(match_id) ON DELETE CASCADE,
    sequence BIGINT NOT NULL CHECK (sequence > 0),
    round_number BIGINT NOT NULL CHECK (round_number BETWEEN 1 AND 2147483647),
    prev_hash BYTEA NOT NULL CHECK (octet_length(prev_hash) = 32),
    event_hash BYTEA NOT NULL CHECK (octet_length(event_hash) = 32),
    PRIMARY KEY (match_id, sequence),
    FOREIGN KEY (match_id, sequence) REFERENCES match_events_v1(match_id, sequence) ON DELETE CASCADE
);
