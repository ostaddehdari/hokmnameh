-- S08-W05: additive, inactive transaction storage for official ranked piece awards.
-- Neither publishing a collection nor activating ranked rewards is implied.
CREATE TABLE royal_award_results_v1 (
    match_id UUID PRIMARY KEY REFERENCES recorded_matches(id),
    result_id UUID NOT NULL UNIQUE,
    adjudicated_at TIMESTAMPTZ NOT NULL,
    evidence_fingerprint BYTEA NOT NULL CHECK (octet_length(evidence_fingerprint) = 32),
    UNIQUE (match_id,result_id)
);

CREATE TABLE royal_piece_awards_v1 (
    match_id UUID NOT NULL,
    account_id UUID NOT NULL REFERENCES accounts(id),
    result_id UUID NOT NULL,
    collection_id TEXT NOT NULL CHECK (length(collection_id) BETWEEN 1 AND 128),
    collection_revision TEXT NOT NULL CHECK (length(collection_revision) BETWEEN 1 AND 128),
    piece_id TEXT NOT NULL CHECK (length(piece_id) BETWEEN 1 AND 128),
    focus_version BIGINT NOT NULL CHECK (focus_version > 0),
    created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (match_id,account_id),
    UNIQUE (match_id,account_id,collection_id,collection_revision,piece_id),
    FOREIGN KEY (match_id,result_id) REFERENCES royal_award_results_v1(match_id,result_id)
);

CREATE TABLE royal_award_compensations_v1 (
    match_id UUID NOT NULL,
    account_id UUID NOT NULL,
    decision_id UUID NOT NULL UNIQUE,
    reviewer_id UUID NOT NULL CHECK (reviewer_id <> account_id),
    reason TEXT NOT NULL CHECK (reason IN ('voided-result','misattributed-award','participation-overturned')),
    corrected_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (match_id,account_id),
    UNIQUE (match_id,account_id,decision_id),
    FOREIGN KEY (match_id,account_id) REFERENCES royal_piece_awards_v1(match_id,account_id)
);

-- A historical ownership row is never deleted. Explicit compensation marks it
-- inactive; a subsequent eligible win can earn the missing piece again.
CREATE TABLE royal_player_pieces_v1 (
    match_id UUID NOT NULL,
    account_id UUID NOT NULL,
    collection_id TEXT NOT NULL,
    collection_revision TEXT NOT NULL,
    piece_id TEXT NOT NULL,
    compensation_id UUID,
    PRIMARY KEY (match_id,account_id),
    FOREIGN KEY (match_id,account_id,collection_id,collection_revision,piece_id)
        REFERENCES royal_piece_awards_v1(match_id,account_id,collection_id,collection_revision,piece_id),
    FOREIGN KEY (match_id,account_id,compensation_id)
        REFERENCES royal_award_compensations_v1(match_id,account_id,decision_id)
);
CREATE UNIQUE INDEX royal_active_piece_v1 ON royal_player_pieces_v1
    (account_id,collection_id,collection_revision,piece_id) WHERE compensation_id IS NULL;

CREATE TABLE royal_collection_progress_v1 (
    account_id UUID NOT NULL REFERENCES accounts(id),
    collection_id TEXT NOT NULL,
    collection_revision TEXT NOT NULL,
    active_pieces INTEGER NOT NULL CHECK (active_pieces >= 0),
    version BIGINT NOT NULL CHECK (version > 0),
    PRIMARY KEY (account_id,collection_id,collection_revision)
);

-- Stable event identity = match + account + kind. Only a future authorized consumer
-- may acknowledge delivery. The claim service must re-read active ownership.
CREATE TABLE royal_award_outbox_v1 (
    match_id UUID NOT NULL,
    account_id UUID NOT NULL,
    kind TEXT NOT NULL CHECK (kind IN ('piece-awarded','piece-compensated')),
    compensation_id UUID,
    created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    delivered_at TIMESTAMPTZ,
    PRIMARY KEY (match_id,account_id,kind),
    FOREIGN KEY (match_id,account_id) REFERENCES royal_piece_awards_v1(match_id,account_id),
    FOREIGN KEY (match_id,account_id,compensation_id)
        REFERENCES royal_award_compensations_v1(match_id,account_id,decision_id),
    CHECK ((kind = 'piece-compensated') = (compensation_id IS NOT NULL))
);
CREATE INDEX royal_award_outbox_pending_v1 ON royal_award_outbox_v1(created_at,match_id,account_id,kind)
    WHERE delivered_at IS NULL;

CREATE TABLE royal_award_appeals_v1 (
    match_id UUID NOT NULL,
    account_id UUID NOT NULL,
    compensation_id UUID NOT NULL,
    reason TEXT NOT NULL CHECK (reason IN ('result','participation','ownership','other')),
    requested_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (match_id,account_id),
    FOREIGN KEY (match_id,account_id,compensation_id)
        REFERENCES royal_award_compensations_v1(match_id,account_id,decision_id)
);
