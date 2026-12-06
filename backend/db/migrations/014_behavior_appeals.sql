-- S04-W03: requests for review are separate from ranking and currency.
CREATE TABLE behavior_appeals_v1 (
  match_id UUID NOT NULL,
  event_sequence BIGINT NOT NULL,
  account_id UUID NOT NULL REFERENCES accounts(id),
  reason TEXT NOT NULL CHECK (reason IN ('connection','accidental','other')),
  requested_at TIMESTAMPTZ NOT NULL DEFAULT now(),
  PRIMARY KEY (match_id,event_sequence,account_id),
  FOREIGN KEY (match_id,event_sequence) REFERENCES match_events_v1(match_id,sequence)
);
CREATE INDEX idx_behavior_appeals_account ON behavior_appeals_v1(account_id,requested_at DESC);
