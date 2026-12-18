-- S07-W04-T04: server-observed bounded WebSocket probes; no device/IP identifiers.
CREATE TABLE ranked_network_probe_v1 (
    probe_id UUID PRIMARY KEY,
    account_id UUID NOT NULL REFERENCES accounts(id),
    region TEXT NOT NULL CHECK(region ~ '^[a-z0-9-]{1,32}$'),
    policy_version TEXT NOT NULL CHECK(length(policy_version) BETWEEN 1 AND 64),
    observed_at TIMESTAMPTZ NOT NULL,
    sent_count INTEGER NOT NULL CHECK(sent_count BETWEEN 2 AND 20),
    sample_count INTEGER NOT NULL CHECK(sample_count BETWEEN 0 AND sent_count),
    rtt_ms DOUBLE PRECISION CHECK(rtt_ms>=0 AND rtt_ms<=10000),
    jitter_ms DOUBLE PRECISION CHECK(jitter_ms>=0 AND jitter_ms<=10000),
    loss_ratio DOUBLE PRECISION NOT NULL CHECK(loss_ratio BETWEEN 0 AND 1),
    CHECK((sample_count=0)=(rtt_ms IS NULL)),
    CHECK((sample_count<2)=(jitter_ms IS NULL))
);
CREATE INDEX ranked_network_probe_latest_v1 ON ranked_network_probe_v1(account_id,region,policy_version,observed_at DESC,probe_id DESC);
