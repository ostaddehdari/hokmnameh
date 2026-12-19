-- S08-W04-T05: keep exact coordinated victory counts separate from piece awards and wallet posts.
ALTER TABLE ranked_settlement_batches_v1 ADD COLUMN royal_victories INTEGER NOT NULL DEFAULT 0 CHECK(royal_victories BETWEEN 0 AND 2);
ALTER TABLE ranked_settlement_batches_v1 ADD COLUMN victory_policy TEXT REFERENCES royal_victory_policies_v1(revision);
ALTER TABLE ranked_settlement_batches_v1 ADD CHECK(royal_victories=0 OR victory_policy IS NOT NULL);
