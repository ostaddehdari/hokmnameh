-- Explicit Development club pilot: no backfill, no live club activation.
CREATE TABLE development_social_club_optins_v1 (
    account_id UUID PRIMARY KEY REFERENCES accounts(id) ON DELETE CASCADE,
    opted_in_at TIMESTAMPTZ NOT NULL
);

CREATE TABLE development_social_club_ids_v1 (
    club_id UUID PRIMARY KEY REFERENCES social_clubs_v1(club_id) ON DELETE CASCADE
);
