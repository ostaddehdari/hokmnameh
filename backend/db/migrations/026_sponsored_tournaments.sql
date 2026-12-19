-- S10-W03: immutable campaign and tournament terms, independent review, free registration.
-- No roles, campaign, event, or participant eligibility are seeded.
CREATE TABLE sponsor_tournament_campaigns_v1 (
    campaign_id UUID NOT NULL,
    revision INT NOT NULL CHECK (revision > 0),
    name TEXT NOT NULL CHECK (char_length(name) BETWEEN 1 AND 100),
    starts_at TIMESTAMPTZ NOT NULL,
    ends_at TIMESTAMPTZ NOT NULL CHECK (ends_at > starts_at),
    budget_minor BIGINT NOT NULL CHECK (budget_minor BETWEEN 0 AND 1000000000000),
    budget_currency TEXT NOT NULL CHECK (budget_currency ~ '^[A-Z]{3}$'),
    proposed_by UUID NOT NULL REFERENCES accounts(id),
    proposed_at TIMESTAMPTZ NOT NULL DEFAULT clock_timestamp(),
    approved_by UUID REFERENCES accounts(id),
    approved_at TIMESTAMPTZ,
    PRIMARY KEY (campaign_id, revision),
    CHECK ((approved_at IS NULL AND approved_by IS NULL)
        OR (approved_at IS NOT NULL AND approved_by IS NOT NULL AND approved_by <> proposed_by))
);

CREATE UNIQUE INDEX sponsor_tournament_approved_campaign_revision_v1
    ON sponsor_tournament_campaigns_v1(campaign_id) WHERE approved_at IS NOT NULL;

CREATE TABLE sponsor_tournament_terms_v1 (
    tournament_id UUID NOT NULL,
    revision INT NOT NULL CHECK (revision > 0),
    campaign_id UUID NOT NULL,
    campaign_revision INT NOT NULL,
    name TEXT NOT NULL CHECK (char_length(name) BETWEEN 1 AND 100),
    jurisdiction TEXT NOT NULL CHECK (jurisdiction ~ '^[A-Z]{2}$'),
    opens_at TIMESTAMPTZ NOT NULL,
    closes_at TIMESTAMPTZ NOT NULL,
    starts_at TIMESTAMPTZ NOT NULL,
    ends_at TIMESTAMPTZ NOT NULL,
    capacity INT NOT NULL CHECK (capacity BETWEEN 4 AND 10000),
    minimum_level INT NOT NULL CHECK (minimum_level >= 1),
    minimum_fair_play_credit INT NOT NULL CHECK (minimum_fair_play_credit >= 0),
    allocated_budget_minor BIGINT NOT NULL CHECK (allocated_budget_minor BETWEEN 0 AND 1000000000000),
    proposed_prize_plan_sha256 TEXT CHECK (proposed_prize_plan_sha256 ~ '^[a-f0-9]{64}$'),
    proposed_by UUID NOT NULL REFERENCES accounts(id),
    proposed_at TIMESTAMPTZ NOT NULL DEFAULT clock_timestamp(),
    published_by UUID REFERENCES accounts(id),
    published_at TIMESTAMPTZ,
    withdrawn_by UUID REFERENCES accounts(id),
    withdrawn_at TIMESTAMPTZ,
    seats_reserved INT NOT NULL DEFAULT 0 CHECK (seats_reserved BETWEEN 0 AND capacity),
    PRIMARY KEY (tournament_id, revision),
    UNIQUE (tournament_id, revision, jurisdiction),
    FOREIGN KEY (campaign_id, campaign_revision)
      REFERENCES sponsor_tournament_campaigns_v1(campaign_id, revision),
    CHECK (opens_at < closes_at AND closes_at <= starts_at AND starts_at < ends_at),
    CHECK ((published_at IS NULL AND published_by IS NULL AND seats_reserved = 0)
        OR (published_at IS NOT NULL AND published_by IS NOT NULL AND proposed_prize_plan_sha256 IS NULL)),
    CHECK ((withdrawn_at IS NULL AND withdrawn_by IS NULL) OR
        (withdrawn_at IS NOT NULL AND withdrawn_by IS NOT NULL AND withdrawn_at >= published_at
            AND published_at IS NOT NULL))
);

CREATE UNIQUE INDEX sponsor_tournament_published_revision_v1
    ON sponsor_tournament_terms_v1(tournament_id) WHERE published_at IS NOT NULL;
CREATE INDEX sponsor_tournament_campaign_terms_v1
    ON sponsor_tournament_terms_v1(campaign_id, campaign_revision) WHERE published_at IS NOT NULL;

-- This is a receipt of an independently verified decision; it stores no review document.
CREATE TABLE sponsor_tournament_legal_reviews_v1 (
    tournament_id UUID NOT NULL,
    revision INT NOT NULL,
    jurisdiction TEXT NOT NULL,
    evidence_sha256 TEXT NOT NULL UNIQUE CHECK (evidence_sha256 ~ '^[a-f0-9]{64}$'),
    approved BOOLEAN NOT NULL,
    reviewed_by UUID NOT NULL REFERENCES accounts(id),
    recorded_at TIMESTAMPTZ NOT NULL,
    valid_until TIMESTAMPTZ NOT NULL CHECK (valid_until > recorded_at),
    PRIMARY KEY (tournament_id, revision),
    FOREIGN KEY (tournament_id, revision, jurisdiction)
      REFERENCES sponsor_tournament_terms_v1(tournament_id, revision, jurisdiction)
);

CREATE TABLE sponsor_tournament_eligibility_v1 (
    evidence_id UUID PRIMARY KEY,
    ordinal BIGINT GENERATED ALWAYS AS IDENTITY UNIQUE,
    tournament_id UUID NOT NULL,
    revision INT NOT NULL,
    jurisdiction TEXT NOT NULL,
    account_id UUID NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
    attested_by UUID NOT NULL REFERENCES accounts(id),
    attested_at TIMESTAMPTZ NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL CHECK (expires_at > attested_at),
    age_eligible BOOLEAN NOT NULL,
    region_eligible BOOLEAN NOT NULL,
    FOREIGN KEY (tournament_id, revision, jurisdiction)
      REFERENCES sponsor_tournament_terms_v1(tournament_id, revision, jurisdiction),
    CHECK (account_id <> attested_by)
);

CREATE INDEX sponsor_tournament_current_attestation_v1
    ON sponsor_tournament_eligibility_v1(tournament_id, revision, account_id, ordinal DESC);

CREATE TABLE sponsor_tournament_registrations_v1 (
    registration_id UUID PRIMARY KEY,
    tournament_id UUID NOT NULL,
    revision INT NOT NULL,
    account_id UUID NOT NULL REFERENCES accounts(id),
    registered_at TIMESTAMPTZ NOT NULL,
    UNIQUE (tournament_id, account_id),
    FOREIGN KEY (tournament_id, revision)
      REFERENCES sponsor_tournament_terms_v1(tournament_id, revision)
);
