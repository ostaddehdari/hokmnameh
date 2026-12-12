-- S11-W01: metadata-only post-match jobs and summaries. No private observations,
-- card identities, seed, deck order, account tokens or authoritative results.
CREATE TABLE decision_report_models_v1 (
    model_version TEXT PRIMARY KEY,
    observation_version TEXT NOT NULL,
    card_model TEXT NOT NULL,
    trump_model TEXT NOT NULL,
    decision_budget SMALLINT NOT NULL CHECK (decision_budget BETWEEN 1 AND 32)
);

INSERT INTO decision_report_models_v1
    (model_version,observation_version,card_model,trump_model,decision_budget)
VALUES ('classic-seat-baseline-report-v1','hokmnameh-decision-observation-v2',
        'classic-round-uniform-low-rank-v1','classic-match-uniform-first-five-low-rank-v1',8);

CREATE TABLE decision_report_jobs_v1 (
    id UUID PRIMARY KEY,
    match_id UUID NOT NULL REFERENCES recorded_matches(id) ON DELETE CASCADE,
    owner_id UUID NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
    seat SMALLINT NOT NULL CHECK (seat BETWEEN 0 AND 3),
    game_mode TEXT NOT NULL CHECK (game_mode IN ('free','practice')),
    final_sequence BIGINT NOT NULL CHECK (final_sequence BETWEEN 1 AND 2048),
    model_version TEXT NOT NULL REFERENCES decision_report_models_v1(model_version),
    status TEXT NOT NULL DEFAULT 'queued' CHECK (status IN ('queued','running','done','unavailable')),
    attempts SMALLINT NOT NULL DEFAULT 0 CHECK (attempts BETWEEN 0 AND 3),
    claim_token UUID,
    lease_until TIMESTAMPTZ,
    created_at TIMESTAMPTZ NOT NULL DEFAULT transaction_timestamp(),
    expires_at TIMESTAMPTZ NOT NULL CHECK (expires_at > created_at),
    UNIQUE (match_id,seat,model_version),
    FOREIGN KEY (match_id,seat) REFERENCES match_participants(match_id,seat) ON DELETE CASCADE,
    FOREIGN KEY (match_id,final_sequence) REFERENCES match_events_v1(match_id,sequence) ON DELETE CASCADE,
    CHECK ((status = 'running') = (claim_token IS NOT NULL AND lease_until IS NOT NULL)),
    CHECK ((claim_token IS NULL) = (lease_until IS NULL))
);
CREATE INDEX decision_report_pending_v1 ON decision_report_jobs_v1(created_at,id)
    WHERE status IN ('queued','running');
CREATE INDEX decision_report_owner_pending_v1 ON decision_report_jobs_v1(owner_id)
    WHERE status IN ('queued','running');
CREATE INDEX decision_report_expiry_v1 ON decision_report_jobs_v1(expires_at,id);

CREATE TABLE decision_report_results_v1 (
    job_id UUID PRIMARY KEY REFERENCES decision_report_jobs_v1(id) ON DELETE CASCADE,
    observed INTEGER NOT NULL CHECK (observed >= 0),
    inspected INTEGER NOT NULL CHECK (inspected BETWEEN 0 AND 8 AND inspected <= observed),
    summaries JSONB NOT NULL CONSTRAINT decision_report_summaries_size_v1 CHECK (
        jsonb_typeof(summaries) = 'array' AND octet_length(summaries::text) <= 8192),
    completed_at TIMESTAMPTZ NOT NULL DEFAULT transaction_timestamp()
);
