# S12-W01-T02 isolated Valkey TTL and service-loss
No production access is required. The CI job starts a disposable loopback Valkey,
verifies the newest-first cap (128 wake hints), both TTL bounds and actual expiry,
stops the service and verifies a null/no-throw hint fallback, then restarts a
fresh process and verifies delivery. The PostgreSQL actor fixture separately
proves authoritative ownership and expired-lease scanning even when a hint is lost.
Valkey stores only ephemeral match identifiers and worker presence, never a
game state or authority token. This does not test live cluster promotion, latency
at scale, cross-region availability or credentials. Production rollout remains deferred.
