-- S11-W02: versioned ordinal-only paired evidence, sharing the W01 job ACL.
INSERT INTO decision_report_models_v1
    (model_version,observation_version,card_model,trump_model,decision_budget)
VALUES ('classic-seat-quality-report-v2','hokmnameh-decision-observation-v2',
        'classic-round-uniform-low-rank-v1','classic-match-uniform-first-five-low-rank-v1',8);

ALTER TABLE decision_report_results_v1
    DROP CONSTRAINT decision_report_summaries_size_v1,
    ADD CONSTRAINT decision_report_summaries_size_v2 CHECK (
        jsonb_typeof(summaries) = 'array' AND octet_length(summaries::text) <= 32768);
