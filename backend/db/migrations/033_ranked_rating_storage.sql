-- S07-W02-T02: additive ranked season/ladder/history storage. No initial rows or active seasons.
CREATE TABLE ranked_rating_seasons_v1 (
  season_id TEXT PRIMARY KEY CHECK (season_id ~ '^[0-9]{4}-Q[1-4]$'),
  starts_at TIMESTAMPTZ NOT NULL,
  ends_before TIMESTAMPTZ NOT NULL,
  policy_version TEXT NOT NULL CHECK (length(policy_version) BETWEEN 1 AND 128),
  UNIQUE (season_id,policy_version),
  CHECK (timezone('UTC',starts_at) = date_trunc('quarter',timezone('UTC',starts_at))),
  CHECK (timezone('UTC',ends_before) = timezone('UTC',starts_at) + interval '3 months'),
  CHECK (season_id = to_char(timezone('UTC',starts_at),'YYYY') || '-Q' ||
         extract(quarter FROM timezone('UTC',starts_at))::int::text)
);

CREATE TABLE ranked_rating_ladders_v1 (
  season_id TEXT NOT NULL REFERENCES ranked_rating_seasons_v1(season_id),
  account_id UUID NOT NULL REFERENCES accounts(id),
  cups INTEGER NOT NULL CHECK (cups >= 0),
  version BIGINT NOT NULL DEFAULT 1 CHECK (version >= 1),
  PRIMARY KEY (season_id,account_id)
);

CREATE TABLE ranked_rating_batches_v1 (
  match_id UUID PRIMARY KEY REFERENCES recorded_matches(id),
  result_id UUID NOT NULL UNIQUE,
  season_id TEXT NOT NULL,
  policy_version TEXT NOT NULL,
  created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
  FOREIGN KEY (season_id,policy_version) REFERENCES ranked_rating_seasons_v1(season_id,policy_version),
  UNIQUE (match_id,result_id,season_id,policy_version)
);

CREATE TABLE ranked_rating_history_v1 (
  match_id UUID NOT NULL,
  result_id UUID NOT NULL,
  season_id TEXT NOT NULL,
  policy_version TEXT NOT NULL,
  account_id UUID NOT NULL,
  cups_before INTEGER NOT NULL CHECK (cups_before >= 0),
  cups_after INTEGER NOT NULL CHECK (cups_after >= 0),
  PRIMARY KEY (match_id,account_id),
  FOREIGN KEY (match_id,result_id,season_id,policy_version)
    REFERENCES ranked_rating_batches_v1(match_id,result_id,season_id,policy_version),
  FOREIGN KEY (season_id,account_id) REFERENCES ranked_rating_ladders_v1(season_id,account_id)
);
CREATE INDEX ranked_rating_history_account_season_v1_idx ON ranked_rating_history_v1(account_id,season_id);
