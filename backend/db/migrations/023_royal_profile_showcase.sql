-- S09-W04: private-by-default selective display of completed Royal artwork.
-- Creates no opt-ins, grants, public routes or shared-vault ownership.
CREATE TABLE royal_showcase_settings_v1 (
    account_id UUID PRIMARY KEY REFERENCES social_profiles_v1(account_id) ON DELETE CASCADE,
    version BIGINT NOT NULL CHECK (version >= 1),
    enabled BOOLEAN NOT NULL,
    consent_profile_version BIGINT CHECK (consent_profile_version >= 1),
    CHECK (enabled = (consent_profile_version IS NOT NULL))
);

CREATE TABLE royal_showcase_items_v1 (
    account_id UUID NOT NULL REFERENCES royal_showcase_settings_v1(account_id) ON DELETE CASCADE,
    position SMALLINT NOT NULL CHECK (position BETWEEN 0 AND 11),
    collection_id TEXT NOT NULL CHECK (char_length(collection_id) BETWEEN 1 AND 128),
    collection_revision TEXT NOT NULL CHECK (char_length(collection_revision) BETWEEN 1 AND 128),
    PRIMARY KEY (account_id, position),
    UNIQUE (account_id, collection_id, collection_revision),
    FOREIGN KEY (account_id,collection_id,collection_revision)
        REFERENCES royal_completions_v1(account_id,collection_id,collection_revision)
);
