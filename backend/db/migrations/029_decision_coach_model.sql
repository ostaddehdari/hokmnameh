-- S11-W03: separate opt-in model revision for validated own-decision labels.
INSERT INTO decision_report_models_v1
    (model_version,observation_version,card_model,trump_model,decision_budget)
VALUES ('classic-seat-coach-report-v3','hokmnameh-decision-observation-v2',
        'classic-round-uniform-low-rank-v1','classic-match-uniform-first-five-low-rank-v1',8);
