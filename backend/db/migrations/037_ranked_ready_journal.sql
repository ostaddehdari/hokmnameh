-- S07-W06: persistent pre-allocation reservations and fenced Ready journals.
CREATE TABLE ranked_ready_reservations_v1 (
  reservation_id UUID PRIMARY KEY, candidate_id UUID NOT NULL UNIQUE, server_id UUID NOT NULL,
  fence BIGINT GENERATED ALWAYS AS IDENTITY UNIQUE,
  lineup_kind SMALLINT NOT NULL CHECK (lineup_kind BETWEEN 0 AND 2),
  policy_version TEXT NOT NULL CHECK (length(policy_version) BETWEEN 1 AND 64),
  opened_at TIMESTAMPTZ NOT NULL, deadline TIMESTAMPTZ NOT NULL CHECK(deadline>opened_at),
  revision INTEGER NOT NULL DEFAULT 0 CHECK (revision BETWEEN 0 AND 5),
  status SMALLINT NOT NULL DEFAULT 0 CHECK (status BETWEEN 0 AND 3),
  expired_at TIMESTAMPTZ,
  fingerprint BYTEA NOT NULL CHECK (octet_length(fingerprint)=32),
  CHECK ((status=3 AND expired_at IS NOT NULL) OR (status<>3 AND expired_at IS NULL))
);
ALTER TABLE ranked_queue_tickets_v1 DROP CONSTRAINT ranked_queue_tickets_v1_state_check;
ALTER TABLE ranked_queue_tickets_v1 ADD COLUMN reservation_id UUID REFERENCES ranked_ready_reservations_v1(reservation_id);
ALTER TABLE ranked_queue_tickets_v1 ADD CONSTRAINT ranked_queue_ticket_reservation_state_v1
  CHECK ((state='reserved' AND reservation_id IS NOT NULL) OR (state IN ('queued','cancelled') AND reservation_id IS NULL));
CREATE TABLE ranked_ready_members_v1 (
  reservation_id UUID NOT NULL REFERENCES ranked_ready_reservations_v1(reservation_id),
  slot SMALLINT NOT NULL CHECK (slot BETWEEN 0 AND 3),
  account_id UUID NOT NULL, ticket_id UUID NOT NULL,
  PRIMARY KEY(reservation_id,slot), UNIQUE(reservation_id,account_id),
  UNIQUE(reservation_id,account_id,ticket_id),
  FOREIGN KEY(ticket_id,account_id) REFERENCES ranked_queue_members_v1(ticket_id,account_id)
);
CREATE TABLE ranked_ready_answers_v1 (
  reservation_id UUID NOT NULL, revision INTEGER NOT NULL CHECK(revision BETWEEN 1 AND 4),
  account_id UUID NOT NULL, ticket_id UUID NOT NULL, receipt_id UUID NOT NULL UNIQUE,
  decision SMALLINT NOT NULL CHECK(decision IN(0,1)), answered_at TIMESTAMPTZ NOT NULL,
  PRIMARY KEY(reservation_id,revision), UNIQUE(reservation_id,account_id),
  FOREIGN KEY(reservation_id,account_id,ticket_id) REFERENCES ranked_ready_members_v1(reservation_id,account_id,ticket_id)
);
CREATE INDEX ranked_ready_pending_deadline_v1 ON ranked_ready_reservations_v1(deadline,reservation_id) WHERE status IN(0,1);
