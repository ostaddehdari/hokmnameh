-- Development-capable ranked worker start, distinct from free/practice.
-- The authoritative start receipt, sealed first Cut and four humans commit once.
ALTER TABLE match_room_checkpoints_v1 DROP CONSTRAINT match_room_checkpoints_v1_game_mode_check;
ALTER TABLE match_room_checkpoints_v1 ADD CONSTRAINT match_room_checkpoints_v1_game_mode_check
    CHECK (game_mode IN ('free','practice','ranked'));
ALTER TABLE ranked_session_allocations_v1 ADD CONSTRAINT uq_ranked_start_allocation_v1
    UNIQUE(candidate_id,reservation_id,match_id,server_id);
CREATE TABLE ranked_match_starts_v1 (
    match_id UUID PRIMARY KEY REFERENCES recorded_matches(id),
    candidate_id UUID NOT NULL UNIQUE,
    reservation_id UUID NOT NULL UNIQUE,
    server_id UUID NOT NULL,
    approval_evidence_id UUID NOT NULL UNIQUE,
    ready_policy_version TEXT NOT NULL CHECK(length(btrim(ready_policy_version)) BETWEEN 1 AND 64),
    ready_window_seconds INTEGER NOT NULL CHECK(ready_window_seconds BETWEEN 1 AND 600),
    started_at TIMESTAMPTZ NOT NULL,
    first_commitment TEXT NOT NULL CHECK(first_commitment ~ '^[0-9a-f]{64}$'),
    FOREIGN KEY(candidate_id,reservation_id,match_id,server_id)
        REFERENCES ranked_session_allocations_v1(candidate_id,reservation_id,match_id,server_id)
);
