-- S07-W07-T01: bind a rehearsal reservation to one immutable published policy transition.
ALTER TABLE ranked_policy_rehearsal_transitions_v1 ADD UNIQUE(revision,to_version);
CREATE TABLE ranked_policy_rehearsal_reservations_v1 (
    reservation_id UUID PRIMARY KEY REFERENCES ranked_ready_reservations_v1(reservation_id),
    pointer_revision BIGINT NOT NULL,
    policy_version TEXT NOT NULL,
    operator_id UUID NOT NULL REFERENCES accounts(id),
    region TEXT NOT NULL CHECK(region ~ '^[a-z0-9-]{1,32}$'),
    candidate_id UUID NOT NULL,
    cursor_age TIMESTAMPTZ,
    cursor_ticket UUID,
    FOREIGN KEY(pointer_revision,policy_version) REFERENCES ranked_policy_rehearsal_transitions_v1(revision,to_version),
    CHECK((cursor_age IS NULL)=(cursor_ticket IS NULL))
);
CREATE FUNCTION ranked_rehearsal_version_immutable_v1() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP='DELETE' THEN RAISE EXCEPTION 'rehearsal version is immutable' USING ERRCODE='23514'; END IF;
    IF NEW.version IS DISTINCT FROM OLD.version OR NEW.body IS DISTINCT FROM OLD.body OR
       NEW.body_hash IS DISTINCT FROM OLD.body_hash OR NEW.author_id IS DISTINCT FROM OLD.author_id OR
       (OLD.dry_run_id IS NOT NULL AND (NEW.dry_run_id IS DISTINCT FROM OLD.dry_run_id OR NEW.dry_run_cases IS DISTINCT FROM OLD.dry_run_cases))
    THEN RAISE EXCEPTION 'rehearsal version is immutable' USING ERRCODE='23514'; END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER ranked_rehearsal_version_immutable_v1 BEFORE UPDATE OR DELETE ON ranked_policy_rehearsal_versions_v1
FOR EACH ROW EXECUTE FUNCTION ranked_rehearsal_version_immutable_v1();
