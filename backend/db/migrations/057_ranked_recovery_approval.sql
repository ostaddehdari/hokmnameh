-- S07-W03-T01/T02: only a separately approved, canonical behavior
-- origin can bind a recovery decision to the Development queue gate.
-- Legacy unbound decisions stay inert. A corrected origin releases its bound
-- restriction without erasing the decision, receipt or appeal.
ALTER TABLE ranked_behavior_origins_v1 ADD CONSTRAINT uq_ranked_behavior_subject_v1
    UNIQUE(is_report,source_id,key_account_id,account_id);
CREATE TABLE ranked_recovery_approved_bindings_v1 (
    decision_id UUID PRIMARY KEY,
    account_id UUID NOT NULL,
    is_report BOOLEAN NOT NULL,
    source_id UUID NOT NULL,
    key_account_id UUID NOT NULL,
    approval_evidence_id UUID NOT NULL UNIQUE,
    FOREIGN KEY(decision_id,account_id) REFERENCES ranked_recovery_decisions_v1(decision_id,account_id),
    FOREIGN KEY(is_report,source_id,key_account_id,account_id)
        REFERENCES ranked_behavior_origins_v1(is_report,source_id,key_account_id,account_id),
    UNIQUE(is_report,source_id,key_account_id),
    UNIQUE(decision_id,account_id)
);
CREATE TABLE ranked_recovery_appeals_v1 (
    decision_id UUID PRIMARY KEY,
    account_id UUID NOT NULL,
    request_id UUID NOT NULL UNIQUE,
    reason TEXT NOT NULL CHECK(reason IN ('evidence','identity','other')),
    requested_at TIMESTAMPTZ NOT NULL,
    FOREIGN KEY(decision_id,account_id) REFERENCES ranked_recovery_approved_bindings_v1(decision_id,account_id)
);
