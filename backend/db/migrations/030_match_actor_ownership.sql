-- S12-W01: only opted-in rooms acquire a fence. Once present, a fence
-- protects even against an older API writer. The migration runner owns the
-- transaction. Replay, wallet and checkpoint records are never pruned here.
CREATE TABLE match_actor_leases_v1 (
    match_id UUID PRIMARY KEY REFERENCES recorded_matches(id) ON DELETE CASCADE,
    worker_id UUID NOT NULL,
    epoch BIGINT NOT NULL CHECK (epoch > 0),
    acquired_at TIMESTAMPTZ NOT NULL,
    lease_expires_at TIMESTAMPTZ NOT NULL,
    retry_after TIMESTAMPTZ NOT NULL DEFAULT '-infinity',
    completed_at TIMESTAMPTZ,
    CHECK (lease_expires_at >= acquired_at)
);

CREATE INDEX idx_actor_leases_expiry_v1 ON match_actor_leases_v1(lease_expires_at, match_id)
    WHERE completed_at IS NULL;
CREATE INDEX idx_actor_checkpoints_mode_age_v1
    ON match_room_checkpoints_v1(game_mode, updated_at DESC, match_id);
CREATE INDEX idx_match_participant_account_v1 ON match_participants(account_id, match_id, seat)
    WHERE account_id IS NOT NULL;

-- The journal records ownership changes only, never heartbeats. Each match
-- stays on one partition. Its optional retained history is separate from the
-- monotone fence and the immutable audit chain.
CREATE TABLE match_actor_handoffs_v1 (
    match_id UUID NOT NULL REFERENCES recorded_matches(id) ON DELETE CASCADE,
    epoch BIGINT NOT NULL CHECK (epoch > 0),
    worker_id UUID NOT NULL,
    observed_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (match_id, epoch)
) PARTITION BY HASH (match_id);
CREATE TABLE match_actor_handoffs_v1_p0 PARTITION OF match_actor_handoffs_v1
    FOR VALUES WITH (MODULUS 4, REMAINDER 0);
CREATE TABLE match_actor_handoffs_v1_p1 PARTITION OF match_actor_handoffs_v1
    FOR VALUES WITH (MODULUS 4, REMAINDER 1);
CREATE TABLE match_actor_handoffs_v1_p2 PARTITION OF match_actor_handoffs_v1
    FOR VALUES WITH (MODULUS 4, REMAINDER 2);
CREATE TABLE match_actor_handoffs_v1_p3 PARTITION OF match_actor_handoffs_v1
    FOR VALUES WITH (MODULUS 4, REMAINDER 3);
CREATE INDEX idx_actor_handoffs_retention_v1
    ON match_actor_handoffs_v1(observed_at, match_id, epoch);

CREATE FUNCTION enforce_match_actor_fence_v1() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    actor_match UUID;
    current_lease match_actor_leases_v1%ROWTYPE;
BEGIN
    IF TG_TABLE_NAME = 'recorded_matches' THEN
        -- The UPDATE itself already locks the match row.
        actor_match := NEW.id;
    ELSE
        actor_match := NEW.match_id;
        -- Same lock order as durable transition and lease claim: recorded
        -- match first, then lease, then dependent writes.
        PERFORM 1 FROM recorded_matches WHERE id=actor_match FOR UPDATE;
    END IF;
    SELECT * INTO current_lease FROM match_actor_leases_v1 WHERE match_id=actor_match;
    IF FOUND AND (
        current_lease.completed_at IS NOT NULL OR
        current_lease.lease_expires_at <= clock_timestamp() OR
        current_setting('hokm.match_actor_lease', true) IS DISTINCT FROM
            (actor_match::text || ':' || current_lease.worker_id::text || ':' || current_lease.epoch::text)
    ) THEN
        RAISE EXCEPTION USING ERRCODE='55000', MESSAGE='A current match actor fence is required';
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER enforce_actor_audit_sequence_v1 BEFORE UPDATE OF audit_sequence ON recorded_matches
    FOR EACH ROW EXECUTE FUNCTION enforce_match_actor_fence_v1();
CREATE TRIGGER enforce_actor_events_v1 BEFORE INSERT ON match_events_v1
    FOR EACH ROW EXECUTE FUNCTION enforce_match_actor_fence_v1();
CREATE TRIGGER enforce_actor_roster_v1 BEFORE INSERT OR UPDATE ON match_participants
    FOR EACH ROW EXECUTE FUNCTION enforce_match_actor_fence_v1();
CREATE TRIGGER enforce_actor_checkpoint_v1 BEFORE INSERT OR UPDATE ON match_room_checkpoints_v1
    FOR EACH ROW EXECUTE FUNCTION enforce_match_actor_fence_v1();
