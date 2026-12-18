-- S08-W06-T03: permanent Royal cosmetics may be selected, never minted,
-- transferred or exchanged by the equipment path. A slot change is CAS versioned.
ALTER TABLE royal_cosmetic_inventory_v1 ADD CONSTRAINT uq_royal_inventory_slot_v1
    UNIQUE (account_id,reward_id,reward_revision,reward_kind);
CREATE TABLE royal_cosmetic_equipment_v1 (
    account_id UUID NOT NULL REFERENCES accounts(id),
    reward_kind SMALLINT NOT NULL CHECK (reward_kind BETWEEN 1 AND 7),
    slot_version BIGINT NOT NULL CHECK (slot_version > 0),
    reward_id TEXT,
    reward_revision TEXT,
    changed_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (account_id,reward_kind),
    CHECK ((reward_id IS NULL) = (reward_revision IS NULL)),
    FOREIGN KEY (account_id,reward_id,reward_revision,reward_kind)
        REFERENCES royal_cosmetic_inventory_v1(account_id,reward_id,reward_revision,reward_kind)
);
