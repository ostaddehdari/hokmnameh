-- S12-W05-T03: settlement-bound review evidence and revision journal. No sanctions.
CREATE TABLE ranked_integrity_match_receipts_v1 (
    match_id UUID PRIMARY KEY REFERENCES ranked_settlement_batches_v1(match_id),
    result_id UUID NOT NULL UNIQUE REFERENCES ranked_settlement_batches_v1(result_id),
    finished_at TIMESTAMPTZ NOT NULL,
    team0_first UUID NOT NULL REFERENCES accounts(id),
    team0_second UUID NOT NULL REFERENCES accounts(id),
    team1_first UUID NOT NULL REFERENCES accounts(id),
    team1_second UUID NOT NULL REFERENCES accounts(id),
    winning_team SMALLINT NOT NULL CHECK(winning_team IN (0,1)),
    eligible BOOLEAN NOT NULL,
    CHECK(team0_first<>team0_second AND team0_first<>team1_first AND team0_first<>team1_second
      AND team0_second<>team1_first AND team0_second<>team1_second AND team1_first<>team1_second)
);
CREATE INDEX ranked_integrity_receipt_time_v1 ON ranked_integrity_match_receipts_v1(finished_at);
CREATE INDEX ranked_integrity_ready_decline_v1 ON ranked_ready_answers_v1(account_id,answered_at) WHERE decision=1;

CREATE TABLE ranked_integrity_cases_v1 (
    case_id UUID PRIMARY KEY,
    subject_id UUID NOT NULL REFERENCES accounts(id),
    policy_version TEXT NOT NULL CHECK(length(policy_version) BETWEEN 1 AND 64),
    window_start TIMESTAMPTZ NOT NULL,
    window_end TIMESTAMPTZ NOT NULL CHECK(window_end>window_start),
    evidence JSONB NOT NULL CHECK(jsonb_typeof(evidence)='object'),
    revision INTEGER NOT NULL DEFAULT 0 CHECK(revision BETWEEN 0 AND 3),
    UNIQUE(subject_id,policy_version,window_start,window_end)
);
CREATE TABLE ranked_integrity_case_events_v1 (
    case_id UUID NOT NULL REFERENCES ranked_integrity_cases_v1(case_id),
    revision INTEGER NOT NULL CHECK(revision BETWEEN 1 AND 3),
    request_id UUID NOT NULL,
    actor_id UUID NOT NULL REFERENCES accounts(id),
    operation SMALLINT NOT NULL CHECK(operation BETWEEN 0 AND 4),
    created_at TIMESTAMPTZ NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(case_id,revision), UNIQUE(case_id,request_id)
);
