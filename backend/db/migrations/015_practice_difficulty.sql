-- Existing rooms retain the historical intermediate policy.
ALTER TABLE match_room_checkpoints_v1
    ADD COLUMN practice_difficulty integer NOT NULL DEFAULT 1,
    ADD CONSTRAINT ck_room_practice_difficulty_v1 CHECK (
        practice_difficulty BETWEEN 0 AND 2
        AND (game_mode = 'practice' OR practice_difficulty = 1)
    );
