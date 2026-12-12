-- S10-W02. An empty snapshot is final too. The snapshot and placements are
-- inserted together before the first public game transition.
CREATE TABLE sponsored_skin_snapshots_v1 (
    match_id UUID PRIMARY KEY REFERENCES recorded_matches(id) ON DELETE CASCADE,
    frozen_at TIMESTAMPTZ NOT NULL DEFAULT clock_timestamp()
);

CREATE TABLE sponsored_skin_placements_v1 (
    match_id UUID NOT NULL REFERENCES sponsored_skin_snapshots_v1(match_id) ON DELETE CASCADE,
    seat SMALLINT NOT NULL CHECK (seat BETWEEN 0 AND 3),
    campaign_id UUID NOT NULL CHECK (campaign_id <> '00000000-0000-0000-0000-000000000000'),
    skin_id TEXT NOT NULL CHECK (skin_id ~ '^[A-Za-z0-9._-]{1,64}$'),
    PRIMARY KEY (match_id, seat),
    UNIQUE (match_id, seat, campaign_id, skin_id),
    FOREIGN KEY (match_id, seat) REFERENCES match_participants(match_id, seat) ON DELETE CASCADE
);

CREATE TABLE sponsored_skin_receipts_v1 (
    match_id UUID NOT NULL,
    seat SMALLINT NOT NULL,
    campaign_id UUID NOT NULL,
    skin_id TEXT NOT NULL,
    evidence_id UUID NOT NULL UNIQUE CHECK (evidence_id <> '00000000-0000-0000-0000-000000000000'),
    observed_at TIMESTAMPTZ NOT NULL,
    recorded_at TIMESTAMPTZ NOT NULL CHECK (observed_at <= recorded_at),
    PRIMARY KEY (match_id, seat),
    FOREIGN KEY (match_id, seat, campaign_id, skin_id) REFERENCES
        sponsored_skin_placements_v1(match_id, seat, campaign_id, skin_id) ON DELETE CASCADE
);

CREATE INDEX sponsored_skin_receipts_campaign_time_v1
    ON sponsored_skin_receipts_v1(campaign_id, recorded_at);
