-- S04-W01-T02: public room metadata and roster checkpoint; hands and seed remain in sealed replay.
-- The migration runner owns the transaction and checksum. No existing data is modified.
CREATE TABLE match_room_checkpoints_v1 (
  match_id UUID PRIMARY KEY REFERENCES recorded_matches(id) ON DELETE CASCADE,
  state_version BIGINT NOT NULL CHECK (state_version >= 0),
  invite_code CHAR(8) NOT NULL,
  game_mode TEXT NOT NULL CHECK (game_mode IN ('free','practice')),
  requires_cut BOOLEAN NOT NULL,
  seat0 UUID NOT NULL REFERENCES accounts(id),
  seat1 UUID REFERENCES accounts(id),
  seat2 UUID REFERENCES accounts(id),
  seat3 UUID REFERENCES accounts(id),
  turn_deadline TIMESTAMPTZ NOT NULL,
  updated_at TIMESTAMPTZ NOT NULL DEFAULT now()
);
CREATE INDEX idx_room_checkpoints_updated ON match_room_checkpoints_v1(updated_at);
