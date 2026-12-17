-- S08-W07: internal, empty, additive schema. No content, approval, answer,
-- achievement, grant or scheduled consumer is installed by the migration.
CREATE TABLE royal_story_registry_v1 (
    content_id TEXT NOT NULL CHECK (length(btrim(content_id)) BETWEEN 1 AND 128),
    revision TEXT NOT NULL CHECK (length(btrim(revision)) BETWEEN 1 AND 128),
    kind SMALLINT NOT NULL CHECK (kind BETWEEN 1 AND 3),
    definition JSONB NOT NULL CHECK (jsonb_typeof(definition) = 'object'),
    approval_id UUID NOT NULL,
    published_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (content_id, revision)
);

-- The actual answer is stored in a trusted private database only, never in
-- source or a public DTO. An approved policy binds all four exact revisions.
CREATE TABLE royal_hall_policies_v1 (
    puzzle_id TEXT NOT NULL CHECK (length(btrim(puzzle_id)) BETWEEN 1 AND 128),
    puzzle_revision TEXT NOT NULL CHECK (length(btrim(puzzle_revision)) BETWEEN 1 AND 128),
    approval_id UUID NOT NULL,
    approved_at TIMESTAMPTZ NOT NULL,
    requirements JSONB NOT NULL CHECK (jsonb_typeof(requirements) = 'array' AND jsonb_array_length(requirements) = 4),
    answer SMALLINT[] NOT NULL CHECK (cardinality(answer) = 3 AND array_position(answer, NULL) IS NULL
        AND answer @> ARRAY[0,1,2]::smallint[]),
    cosmetic_id TEXT NOT NULL CHECK (length(btrim(cosmetic_id)) BETWEEN 1 AND 128),
    cosmetic_revision TEXT NOT NULL CHECK (length(btrim(cosmetic_revision)) BETWEEN 1 AND 128),
    cosmetic_kind SMALLINT NOT NULL CHECK (cosmetic_kind BETWEEN 1 AND 7),
    asset_key TEXT NOT NULL CHECK (length(btrim(asset_key)) BETWEEN 1 AND 128),
    gate_id TEXT NOT NULL CHECK (length(btrim(gate_id)) BETWEEN 1 AND 128),
    gate_revision TEXT NOT NULL CHECK (length(btrim(gate_revision)) BETWEEN 1 AND 128),
    PRIMARY KEY (puzzle_id, puzzle_revision),
    UNIQUE (puzzle_id,puzzle_revision,cosmetic_id,cosmetic_revision,gate_id,gate_revision)
);

CREATE TABLE royal_hall_clues_v1 (
    account_id UUID NOT NULL REFERENCES accounts(id),
    puzzle_id TEXT NOT NULL,
    puzzle_revision TEXT NOT NULL,
    symbol SMALLINT NOT NULL CHECK (symbol BETWEEN 0 AND 2),
    evidence_id UUID NOT NULL,
    discovered_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (account_id,puzzle_id,puzzle_revision,symbol),
    UNIQUE (account_id,evidence_id),
    FOREIGN KEY (puzzle_id,puzzle_revision) REFERENCES royal_hall_policies_v1(puzzle_id,puzzle_revision)
);

CREATE TABLE royal_hall_unlocks_v1 (
    account_id UUID NOT NULL REFERENCES accounts(id),
    achievement_id TEXT NOT NULL CHECK (achievement_id = 'hall-secret-keeper'),
    puzzle_id TEXT NOT NULL,
    puzzle_revision TEXT NOT NULL,
    cosmetic_id TEXT NOT NULL,
    cosmetic_revision TEXT NOT NULL,
    gate_id TEXT NOT NULL,
    gate_revision TEXT NOT NULL,
    unlocked_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (account_id,achievement_id),
    FOREIGN KEY (puzzle_id,puzzle_revision,cosmetic_id,cosmetic_revision,gate_id,gate_revision)
      REFERENCES royal_hall_policies_v1(puzzle_id,puzzle_revision,cosmetic_id,cosmetic_revision,gate_id,gate_revision),
    UNIQUE (account_id,achievement_id,gate_id,gate_revision),
    UNIQUE (account_id,achievement_id,cosmetic_id,cosmetic_revision)
);

CREATE TABLE royal_hall_gate_entitlements_v1 (
    account_id UUID NOT NULL,
    achievement_id TEXT NOT NULL,
    gate_id TEXT NOT NULL,
    gate_revision TEXT NOT NULL,
    PRIMARY KEY (account_id,achievement_id),
    FOREIGN KEY (account_id,achievement_id,gate_id,gate_revision)
      REFERENCES royal_hall_unlocks_v1(account_id,achievement_id,gate_id,gate_revision)
);

CREATE TABLE royal_hall_cosmetic_outbox_v1 (
    account_id UUID NOT NULL,
    achievement_id TEXT NOT NULL,
    cosmetic_id TEXT NOT NULL,
    cosmetic_revision TEXT NOT NULL,
    enqueued_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (account_id,achievement_id),
    FOREIGN KEY (account_id,achievement_id,cosmetic_id,cosmetic_revision)
      REFERENCES royal_hall_unlocks_v1(account_id,achievement_id,cosmetic_id,cosmetic_revision),
    UNIQUE (account_id,achievement_id,cosmetic_id,cosmetic_revision)
);
CREATE INDEX royal_hall_pending_cosmetics_v1 ON royal_hall_cosmetic_outbox_v1(enqueued_at,account_id);

CREATE TABLE royal_hall_cosmetic_settlements_v1 (
    account_id UUID NOT NULL,
    achievement_id TEXT NOT NULL,
    cosmetic_id TEXT NOT NULL,
    cosmetic_revision TEXT NOT NULL,
    settled_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (account_id,achievement_id),
    FOREIGN KEY (account_id,achievement_id,cosmetic_id,cosmetic_revision)
      REFERENCES royal_hall_cosmetic_outbox_v1(account_id,achievement_id,cosmetic_id,cosmetic_revision),
    FOREIGN KEY (account_id,cosmetic_id,cosmetic_revision)
      REFERENCES royal_cosmetic_inventory_v1(account_id,reward_id,reward_revision)
);
