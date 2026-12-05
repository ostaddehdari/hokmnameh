-- Academy starter credit is an award ledger, not a spendable wallet.
-- Only the service derives eligibility from an authoritative practice round.
CREATE TABLE academy_starter_credits_v1 (
  account_id UUID PRIMARY KEY REFERENCES accounts(id),
  match_id UUID NOT NULL,
  event_sequence BIGINT NOT NULL,
  amount INTEGER NOT NULL DEFAULT 200 CHECK (amount = 200),
  granted_at TIMESTAMPTZ NOT NULL DEFAULT now(),
  UNIQUE(match_id,event_sequence,account_id),
  FOREIGN KEY(match_id,event_sequence) REFERENCES round_results_v1(match_id,event_sequence)
);

CREATE FUNCTION validate_academy_starter_credit_v1() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF NOT EXISTS (
    SELECT 1 FROM round_results_v1 r
    JOIN match_events_v1 e ON e.match_id=r.match_id AND e.sequence=r.event_sequence AND e.kind='round-closed'
    JOIN recorded_matches m ON m.id=r.match_id AND m.game_mode='practice'
    JOIN match_participants p ON p.match_id=r.match_id AND p.account_id=NEW.account_id
    WHERE r.match_id=NEW.match_id AND r.event_sequence=NEW.event_sequence
      AND (r.eligible_seats::integer & (1 << p.seat::integer)) <> 0
  ) THEN
    RAISE EXCEPTION 'Starter credit requires an eligible audited practice round' USING ERRCODE='23514';
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER enforce_academy_starter_credit_v1 BEFORE INSERT ON academy_starter_credits_v1
FOR EACH ROW EXECUTE FUNCTION validate_academy_starter_credit_v1();
