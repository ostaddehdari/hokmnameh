-- Internal cross-domain settlement identity; no policy or public activation.
CREATE TABLE IF NOT EXISTS ranked_settlement_batches_v1 (
    match_id uuid PRIMARY KEY REFERENCES recorded_matches(id),
    result_id uuid NOT NULL UNIQUE,
    request_sha256 bytea NOT NULL CHECK (octet_length(request_sha256)=32),
    wallet_posts integer NOT NULL CHECK (wallet_posts BETWEEN 0 AND 4),
    royal_awards integer NOT NULL CHECK (royal_awards BETWEEN 0 AND 2),
    committed_at timestamptz NOT NULL DEFAULT now()
);
