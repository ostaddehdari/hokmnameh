-- Off by default. Only explicitly consented Development subjects have rows.
CREATE TABLE development_beta_funnel_consent_v1 (
    subject BYTEA PRIMARY KEY CHECK (octet_length(subject)=32),
    policy_revision TEXT NOT NULL CHECK (policy_revision='development-funnel-v1'),
    granted_at TIMESTAMPTZ NOT NULL DEFAULT now()
);

CREATE TABLE development_beta_funnel_days_v1 (
    subject BYTEA NOT NULL REFERENCES development_beta_funnel_consent_v1(subject) ON DELETE CASCADE,
    observed_day DATE NOT NULL DEFAULT (now() AT TIME ZONE 'UTC')::date,
    step TEXT NOT NULL CHECK (step IN ('session-start','tutorial-finished','connect-attempt','connect-ok','connect-failed','hand-finished')),
    PRIMARY KEY (subject, observed_day, step)
);
CREATE INDEX development_beta_funnel_day_v1 ON development_beta_funnel_days_v1(observed_day);
