-- S07-W04: internal durable Party and queued ticket claims. No live queue endpoint.
CREATE TABLE ranked_duo_parties_v1 (
  party_id UUID PRIMARY KEY, leader_id UUID NOT NULL REFERENCES accounts(id),
  partner_id UUID REFERENCES accounts(id), party_version BIGINT NOT NULL CHECK (party_version>0),
  closed BOOLEAN NOT NULL, invite_id UUID, invitee UUID REFERENCES accounts(id), invite_expires TIMESTAMPTZ,
  updated_at TIMESTAMPTZ NOT NULL,
  CHECK (partner_id IS NULL OR partner_id<>leader_id),
  CHECK ((invite_id IS NULL AND invitee IS NULL AND invite_expires IS NULL) OR
         (invite_id IS NOT NULL AND invitee IS NOT NULL AND invite_expires IS NOT NULL AND invite_expires>updated_at AND invitee<>leader_id AND partner_id IS NULL)),
  CHECK (NOT closed OR (partner_id IS NULL AND invite_id IS NULL))
);
CREATE TABLE ranked_duo_members_v1 (
  account_id UUID PRIMARY KEY REFERENCES accounts(id),
  party_id UUID NOT NULL REFERENCES ranked_duo_parties_v1(party_id)
);
CREATE INDEX ranked_duo_member_party_v1 ON ranked_duo_members_v1(party_id);
CREATE TABLE ranked_queue_tickets_v1 (
  ticket_id UUID PRIMARY KEY, party_id UUID REFERENCES ranked_duo_parties_v1(party_id),
  party_version BIGINT CHECK (party_version>0),
  enqueued_at TIMESTAMPTZ NOT NULL, may_mix BOOLEAN NOT NULL,
  region TEXT NOT NULL CHECK (region ~ '^[a-z0-9-]{1,32}$'),
  network_policy_version TEXT NOT NULL CHECK (length(network_policy_version) BETWEEN 1 AND 64),
  state TEXT NOT NULL CHECK (state IN ('queued','cancelled')),
  fingerprint BYTEA NOT NULL CHECK (octet_length(fingerprint)=32),
  CHECK ((party_id IS NULL)=(party_version IS NULL))
);
CREATE INDEX ranked_queue_region_age_v1 ON ranked_queue_tickets_v1(region,enqueued_at,ticket_id) WHERE state='queued';
CREATE TABLE ranked_queue_members_v1 (
  ticket_id UUID NOT NULL REFERENCES ranked_queue_tickets_v1(ticket_id),
  account_id UUID NOT NULL REFERENCES accounts(id),
  member_index SMALLINT NOT NULL CHECK (member_index IN (0,1)),
  skill_mean DOUBLE PRECISION NOT NULL CHECK (skill_mean BETWEEN -1000000 AND 1000000),
  skill_uncertainty DOUBLE PRECISION NOT NULL CHECK (skill_uncertainty>0 AND skill_uncertainty<=1000000),
  observed_at TIMESTAMPTZ NOT NULL, sample_count INTEGER NOT NULL CHECK (sample_count>0),
  rtt_ms DOUBLE PRECISION NOT NULL CHECK (rtt_ms>=0 AND rtt_ms<=10000),
  jitter_ms DOUBLE PRECISION NOT NULL CHECK (jitter_ms>=0 AND jitter_ms<=10000),
  loss_ratio DOUBLE PRECISION NOT NULL CHECK (loss_ratio>=0 AND loss_ratio<=1),
  PRIMARY KEY(ticket_id,account_id), UNIQUE(ticket_id,member_index)
);
CREATE TABLE ranked_queue_claims_v1 (
  account_id UUID PRIMARY KEY,
  ticket_id UUID NOT NULL,
  FOREIGN KEY(ticket_id,account_id) REFERENCES ranked_queue_members_v1(ticket_id,account_id)
);
CREATE INDEX ranked_queue_claim_ticket_v1 ON ranked_queue_claims_v1(ticket_id);
