-- S04-W05 internal allocation handoff. No public ranked creation, economy, or existing row changes.
CREATE TABLE ranked_session_allocations_v1 (
  candidate_id UUID PRIMARY KEY,
  reservation_id UUID NOT NULL UNIQUE,
  match_id UUID NOT NULL UNIQUE,
  server_id UUID NOT NULL,
  ruleset_version TEXT NOT NULL CHECK (ruleset_version = 'iranian-hokm-classic-v1'),
  candidate_fingerprint BYTEA NOT NULL CHECK (octet_length(candidate_fingerprint) = 32),
  ready_deadline TIMESTAMPTZ NOT NULL,
  state TEXT NOT NULL DEFAULT 'prepared' CHECK (state IN ('prepared','started','return_pending','returned')),
  return_reason TEXT CHECK (return_reason IN ('server_unavailable','worker_rejected','reservation_expired')),
  return_requested_at TIMESTAMPTZ,
  queue_receipt_id UUID UNIQUE,
  returned_at TIMESTAMPTZ,
  created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
  CHECK ((state IN ('prepared','started') AND return_reason IS NULL AND return_requested_at IS NULL AND queue_receipt_id IS NULL AND returned_at IS NULL)
      OR (state = 'return_pending' AND return_reason IS NOT NULL AND return_requested_at IS NOT NULL AND queue_receipt_id IS NULL AND returned_at IS NULL)
      OR (state = 'returned' AND return_reason IS NOT NULL AND return_requested_at IS NOT NULL AND queue_receipt_id IS NOT NULL AND returned_at IS NOT NULL))
);

CREATE TABLE ranked_session_allocation_seats_v1 (
  candidate_id UUID NOT NULL REFERENCES ranked_session_allocations_v1(candidate_id),
  seat SMALLINT NOT NULL CHECK (seat BETWEEN 0 AND 3),
  account_id UUID NOT NULL REFERENCES accounts(id),
  queue_ticket_id UUID NOT NULL,
  ready_receipt_id UUID NOT NULL UNIQUE,
  ready_at TIMESTAMPTZ NOT NULL,
  PRIMARY KEY (candidate_id,seat),
  UNIQUE (candidate_id,account_id)
);

-- A player may hold at most one active allocation, independent of process or server.
-- Keep claims until the trusted queue adapter durably acknowledges a failed handoff.
CREATE TABLE ranked_active_allocation_claims_v1 (
  account_id UUID PRIMARY KEY,
  candidate_id UUID NOT NULL,
  FOREIGN KEY (candidate_id,account_id) REFERENCES ranked_session_allocation_seats_v1(candidate_id,account_id)
);
CREATE INDEX idx_ranked_active_claims_candidate_v1 ON ranked_active_allocation_claims_v1(candidate_id);
CREATE INDEX idx_ranked_returns_pending_v1 ON ranked_session_allocations_v1(return_requested_at,candidate_id)
  WHERE state = 'return_pending';
