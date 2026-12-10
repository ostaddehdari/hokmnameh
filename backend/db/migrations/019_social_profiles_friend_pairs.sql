-- S09-W01-T01: private-by-default social settings and one unordered account pair.
-- The adapter locks the accounts in a consistent order before checking visibility
-- or friend state; no migration backfills public visibility or relationships.
CREATE TABLE social_profiles_v1 (
    account_id UUID PRIMARY KEY REFERENCES accounts(id) ON DELETE CASCADE,
    public_profile_id UUID NOT NULL UNIQUE DEFAULT gen_random_uuid(),
    visibility SMALLINT NOT NULL DEFAULT 0 CHECK (visibility BETWEEN 0 AND 2),
    allow_friend_requests BOOLEAN NOT NULL DEFAULT FALSE,
    allow_leaderboard BOOLEAN NOT NULL DEFAULT FALSE,
    region_disclosure SMALLINT NOT NULL DEFAULT 0 CHECK (region_disclosure BETWEEN 0 AND 3),
    version BIGINT NOT NULL DEFAULT 1 CHECK (version >= 1),
    CHECK (public_profile_id <> account_id),
    CHECK (NOT allow_leaderboard OR visibility = 2)
);

CREATE TABLE social_friend_pairs_v1 (
    first_account_id UUID NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
    second_account_id UUID NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
    connection SMALLINT NOT NULL CHECK (connection BETWEEN 0 AND 2),
    requested_by UUID,
    first_blocks BOOLEAN NOT NULL,
    second_blocks BOOLEAN NOT NULL,
    version BIGINT NOT NULL CHECK (version >= 1),
    changed_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (first_account_id, second_account_id),
    CHECK (first_account_id < second_account_id),
    CHECK ((connection = 1 AND requested_by IS NOT NULL AND requested_by IN (first_account_id, second_account_id))
           OR (connection <> 1 AND requested_by IS NULL)),
    CHECK (NOT (first_blocks OR second_blocks) OR connection = 0)
);

CREATE TABLE social_friend_events_v1 (
    event_id UUID PRIMARY KEY,
    first_account_id UUID NOT NULL,
    second_account_id UUID NOT NULL,
    actor_id UUID NOT NULL,
    action SMALLINT NOT NULL CHECK (action BETWEEN 0 AND 6),
    version BIGINT NOT NULL CHECK (version >= 1),
    occurred_at TIMESTAMPTZ NOT NULL,
    UNIQUE (first_account_id, second_account_id, version),
    FOREIGN KEY (first_account_id, second_account_id)
        REFERENCES social_friend_pairs_v1(first_account_id, second_account_id) ON DELETE CASCADE,
    CHECK (actor_id IN (first_account_id, second_account_id))
);
CREATE INDEX social_friend_pairs_second_account_v1 ON social_friend_pairs_v1(second_account_id);

-- S09-W01-T02: internal clubs, immutable membership audit and quarterly score.
CREATE TABLE social_clubs_v1 (
    club_id UUID PRIMARY KEY,
    name TEXT NOT NULL CHECK (char_length(name) BETWEEN 1 AND 64),
    version BIGINT NOT NULL CHECK (version >= 1),
    closed BOOLEAN NOT NULL,
    changed_at TIMESTAMPTZ NOT NULL
);

CREATE TABLE social_club_members_v1 (
    club_id UUID NOT NULL REFERENCES social_clubs_v1(club_id) ON DELETE CASCADE,
    account_id UUID NOT NULL REFERENCES accounts(id),
    role SMALLINT NOT NULL CHECK (role BETWEEN 0 AND 1),
    joined_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (club_id, account_id)
);
CREATE UNIQUE INDEX social_club_single_leader_v1 ON social_club_members_v1(club_id) WHERE role=1;
CREATE INDEX social_club_members_account_v1 ON social_club_members_v1(account_id);

CREATE TABLE social_club_invites_v1 (
    invitation_id UUID PRIMARY KEY,
    club_id UUID NOT NULL REFERENCES social_clubs_v1(club_id) ON DELETE CASCADE,
    invitee_id UUID NOT NULL REFERENCES accounts(id),
    issued_by UUID NOT NULL,
    expires_before TIMESTAMPTZ NOT NULL,
    UNIQUE(club_id, invitee_id),
    FOREIGN KEY(club_id, issued_by) REFERENCES social_club_members_v1(club_id, account_id),
    CHECK(invitee_id <> issued_by)
);

CREATE TABLE social_club_audit_v1 (
    event_id UUID PRIMARY KEY,
    club_id UUID NOT NULL REFERENCES social_clubs_v1(club_id) ON DELETE CASCADE,
    action SMALLINT NOT NULL CHECK(action BETWEEN 0 AND 7),
    actor_id UUID NOT NULL REFERENCES accounts(id),
    subject_id UUID NOT NULL REFERENCES accounts(id),
    invitation_id UUID,
    previous_version BIGINT NOT NULL CHECK(previous_version >= 0),
    version BIGINT NOT NULL CHECK(version = previous_version + 1),
    occurred_at TIMESTAMPTZ NOT NULL,
    UNIQUE(club_id, version)
);

CREATE TABLE social_club_scores_v1 (
    match_id UUID NOT NULL REFERENCES recorded_matches(id),
    account_id UUID NOT NULL REFERENCES accounts(id),
    club_id UUID NOT NULL REFERENCES social_clubs_v1(club_id),
    result_id UUID NOT NULL,
    membership_audit_id UUID NOT NULL REFERENCES social_club_audit_v1(event_id),
    season_id TEXT NOT NULL CHECK(season_id <> ''),
    policy_version TEXT NOT NULL CHECK(policy_version <> ''),
    started_at TIMESTAMPTZ NOT NULL,
    adjudicated_at TIMESTAMPTZ NOT NULL,
    points INTEGER NOT NULL CHECK(points > 0),
    PRIMARY KEY(match_id, account_id),
    CHECK(adjudicated_at > started_at)
);
CREATE INDEX social_club_scores_season_v1 ON social_club_scores_v1(club_id, season_id);

CREATE TABLE social_club_season_closes_v1 (
    club_id UUID NOT NULL REFERENCES social_clubs_v1(club_id),
    season_id TEXT NOT NULL CHECK(season_id <> ''),
    closing_event_id UUID NOT NULL UNIQUE,
    points BIGINT NOT NULL CHECK(points >= 0),
    contributions INTEGER NOT NULL CHECK(contributions >= 0),
    closed_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY(club_id, season_id)
);
