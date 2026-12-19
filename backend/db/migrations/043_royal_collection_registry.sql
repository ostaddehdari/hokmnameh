-- S08-W04: immutable approved collection and reward revisions; separate availability and focus snapshots.
CREATE TABLE royal_collection_reward_defs_v1 (
    reward_id TEXT NOT NULL, reward_revision TEXT NOT NULL,
    kind SMALLINT NOT NULL CHECK(kind BETWEEN 1 AND 7), asset_key TEXT NOT NULL,
    PRIMARY KEY(reward_id,reward_revision)
);
CREATE TABLE royal_collection_registry_v1 (
    collection_id TEXT NOT NULL, revision TEXT NOT NULL,
    pieces TEXT[] NOT NULL CHECK(cardinality(pieces) BETWEEN 1 AND 64 AND array_position(pieces,NULL) IS NULL),
    story_id TEXT NOT NULL, story_revision TEXT NOT NULL, reward_id TEXT NOT NULL, reward_revision TEXT NOT NULL,
    approval_id UUID NOT NULL UNIQUE, approved_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY(collection_id,revision),
    FOREIGN KEY(story_id,story_revision) REFERENCES royal_story_registry_v1(content_id,revision),
    FOREIGN KEY(reward_id,reward_revision) REFERENCES royal_collection_reward_defs_v1(reward_id,reward_revision)
);
CREATE TABLE royal_collection_availability_v1 (
    collection_id TEXT NOT NULL, revision TEXT NOT NULL, paused BOOLEAN NOT NULL DEFAULT false,
    version BIGINT NOT NULL DEFAULT 1 CHECK(version>0),
    PRIMARY KEY(collection_id,revision),
    FOREIGN KEY(collection_id,revision) REFERENCES royal_collection_registry_v1(collection_id,revision)
);
CREATE TABLE royal_active_focus_v1 (
    account_id UUID PRIMARY KEY REFERENCES accounts(id), collection_id TEXT NOT NULL, revision TEXT NOT NULL,
    version BIGINT NOT NULL CHECK(version>0), selected_at TIMESTAMPTZ NOT NULL,
    FOREIGN KEY(collection_id,revision) REFERENCES royal_collection_registry_v1(collection_id,revision)
);
CREATE TABLE royal_match_focus_v1 (
    match_id UUID NOT NULL REFERENCES recorded_matches(id), account_id UUID NOT NULL REFERENCES accounts(id),
    collection_id TEXT, revision TEXT, focus_version BIGINT, locked_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY(match_id,account_id),
    CHECK((collection_id IS NULL AND revision IS NULL AND focus_version IS NULL)
        OR (collection_id IS NOT NULL AND revision IS NOT NULL AND focus_version>0)),
    FOREIGN KEY(collection_id,revision) REFERENCES royal_collection_registry_v1(collection_id,revision)
);
-- Content revisions and match-start snapshots never mutate; pause changes a separate row.
CREATE FUNCTION royal_reject_revision_change_v1() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'royal immutable revision/snapshot' USING ERRCODE='check_violation';
END;
$$;
CREATE TRIGGER royal_collection_immutable_v1 BEFORE UPDATE OR DELETE ON royal_collection_registry_v1
FOR EACH ROW EXECUTE FUNCTION royal_reject_revision_change_v1();
CREATE TRIGGER royal_reward_definition_immutable_v1 BEFORE UPDATE OR DELETE ON royal_collection_reward_defs_v1
FOR EACH ROW EXECUTE FUNCTION royal_reject_revision_change_v1();
CREATE TRIGGER royal_match_focus_immutable_v1 BEFORE UPDATE OR DELETE ON royal_match_focus_v1
FOR EACH ROW EXECUTE FUNCTION royal_reject_revision_change_v1();
