-- S09-W02: private social chat, bounded encrypted evidence, authorized review.
-- All new tables are empty; no default lexicon, policy, staff grant or chat route.
CREATE TABLE social_chat_messages_v1 (
    message_id UUID PRIMARY KEY,
    sender_id UUID NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
    recipient_id UUID NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
    request_id UUID NOT NULL,
    policy_version TEXT NOT NULL CHECK (char_length(policy_version) BETWEEN 1 AND 64),
    disposition SMALLINT NOT NULL CHECK (disposition BETWEEN 0 AND 3),
    rule_id TEXT CHECK (rule_id IS NULL OR char_length(rule_id) BETWEEN 1 AND 64),
    key_id TEXT NOT NULL CHECK (char_length(key_id) BETWEEN 1 AND 64),
    exact_fingerprint BYTEA NOT NULL CHECK (octet_length(exact_fingerprint)=32),
    repeat_fingerprint BYTEA NOT NULL CHECK (octet_length(repeat_fingerprint)=32),
    evidence_cipher BYTEA NOT NULL CHECK (octet_length(evidence_cipher) BETWEEN 29 AND 4124),
    submitted_at TIMESTAMPTZ NOT NULL,
    retain_until TIMESTAMPTZ NOT NULL CHECK (retain_until>submitted_at),
    UNIQUE(sender_id,request_id),
    CHECK(sender_id<>recipient_id),
    CHECK(disposition<>0 OR rule_id IS NULL)
);
CREATE INDEX social_chat_sender_window_v1 ON social_chat_messages_v1(sender_id,submitted_at DESC);
CREATE INDEX social_chat_recipient_v1 ON social_chat_messages_v1(recipient_id);
CREATE INDEX social_chat_inbox_v1 ON social_chat_messages_v1(recipient_id,sender_id,submitted_at,message_id)
    WHERE disposition=0;
CREATE INDEX social_chat_retention_v1 ON social_chat_messages_v1(retain_until,message_id);

CREATE TABLE social_chat_cases_v1 (
    case_id UUID PRIMARY KEY,
    message_id UUID NOT NULL UNIQUE REFERENCES social_chat_messages_v1(message_id) ON DELETE CASCADE,
    opened_by UUID NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
    reason SMALLINT NOT NULL CHECK(reason BETWEEN 0 AND 2),
    state SMALLINT NOT NULL CHECK(state BETWEEN 0 AND 6),
    version BIGINT NOT NULL CHECK(version>=1),
    created_at TIMESTAMPTZ NOT NULL,
    review_deadline TIMESTAMPTZ NOT NULL CHECK(review_deadline>created_at),
    reviewer_id UUID,
    decided_at TIMESTAMPTZ,
    appeal_until TIMESTAMPTZ,
    appeal_reviewer_id UUID,
    resolved_at TIMESTAMPTZ,
    sanction_policy_version TEXT,
    sanction_tier SMALLINT CHECK(sanction_tier BETWEEN 1 AND 3),
    restricted_until TIMESTAMPTZ,
    CHECK ((state=0 AND reviewer_id IS NULL AND decided_at IS NULL AND appeal_until IS NULL) OR
           (state<>0 AND reviewer_id IS NOT NULL AND decided_at IS NOT NULL AND appeal_until IS NOT NULL)),
    CHECK ((state IN (4,5) AND appeal_reviewer_id IS NOT NULL AND appeal_reviewer_id<>reviewer_id AND resolved_at IS NOT NULL) OR
           (state NOT IN (4,5) AND appeal_reviewer_id IS NULL AND resolved_at IS NULL)),
    CHECK (reason <> 2 OR state IN (0,2,6)),
    CHECK (reason = 2 OR state <> 6),
    CHECK ((state IN (1,3,4,5) AND sanction_tier IS NOT NULL AND sanction_policy_version IS NOT NULL) OR
           (state IN (0,2,6) AND sanction_tier IS NULL AND sanction_policy_version IS NULL)),
    CHECK ((sanction_tier IN (2,3) AND restricted_until IS NOT NULL) OR
           ((sanction_tier=1 OR sanction_tier IS NULL) AND restricted_until IS NULL))
);
CREATE INDEX social_chat_cases_review_v1 ON social_chat_cases_v1(state,review_deadline);

CREATE TABLE social_chat_case_events_v1 (
    case_id UUID NOT NULL REFERENCES social_chat_cases_v1(case_id) ON DELETE CASCADE,
    version BIGINT NOT NULL CHECK(version>=1),
    actor_id UUID NOT NULL,
    state SMALLINT NOT NULL CHECK(state BETWEEN 0 AND 6),
    occurred_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY(case_id,version)
);
