# S09-W01 — social foundation, code-first

Source contracts and internal profile/friend/club stores are implemented. Acceptance
tests, activation, deployment and Editor testing are intentionally deferred; no
task is marked accepted.

## S09-W01-T01 — profiles and friendship

- `SocialPrivacyPlanning` defaults to Private, no requests, no leaderboard and
  no region sharing. Settings use an expected revision. Leaderboard consent
  requires Public profile visibility. Changing away from Public requires
  clearing leaderboard consent in the same update.
- `SocialFriendPair` has one ordered pair key, an explicit requester, independent
  directional blocks and a revision. Acceptance/decline can only come from
  the invited player; cancellation only from the requester; either friend can
  remove the connection. Blocking clears pending and accepted relationships.
  Unblocking is directional and cannot restore old consent.
- Migration 019 and `SocialProfileStore` persist private defaults, random social
  aliases, versioned pairs and append-only transition events. With the two
  active account rows locked in canonical order, the adapter checks the target
  privacy row and pair revision, writes the pair and audit event atomically.
  Privacy changes use the same account lock. The profile read uses one
  RepeatableRead transaction. Stale writes cannot restore a blocked friendship.
- Public views contain an opaque social alias, display nickname, avatar, and
  at most the explicitly consented geographic granularity; the store currently
  emits no geographic data. They contain no private account IDs, phone, email,
  balance, inventory, MMR, location coordinates, or behavioral evidence.
  An unknown/missing consent read is not an opt-in. Public access is still
  blocked in either direction.
- No controller, public route, discovery API, invitation notification or
  background delivery is enabled. The future authenticated adapter must
  resolve target aliases, apply anti-abuse and rate limits, and map absent,
  blocked and non-consenting targets to indistinguishable public responses.
  It must not serialize internal statuses, pair state or audit rows, and must
  invalidate any cached projections after a privacy/block mutation. The
  directory and user-consent registry for country/province/city are not yet
  installed.

## S09-W01-T02 — club roles and season scoring

- `SocialClub` models a single leader, explicit time-limited invitation and
  acceptance, current roles, revocation, member removal and leave. Leader
  transfer revokes all outstanding invites; a leader must transfer before
  leaving other members, or close a club by leaving its sole membership.
  Accepting is blocked by an intervening block, expired invite, stale club
  revision or failed trusted membership eligibility. Every proposed mutation
  includes a club-scoped audit receipt and a new revision.
- `SocialClubSeasonScores` accepts only externally validated final Ranked
  contribution evidence tied to a match-start membership audit ID, season
  and versioned policy; identical committed evidence replays and changed
  evidence conflicts. A club-quarter closure requires settlement of all
  results, full locked history, and a UTC time after the quarter boundary.
  Closure is immutable; new points cannot be appended after closure.
- Club creation entitlement, name moderation, invitation consent and season
  scoring values must be supplied by approved policies, never client input.
  The additive migration persists clubs, unique leaders, members, invitations,
  append-only audit, unique match/account score receipts and season closures.
  `SocialClubStore` locks the club before checking revisions or closing a season;
  membership and audit changes commit atomically. Invites/acceptance lock the
  relevant account pair and check directional blocks. Score writes additionally
  verify the bound historical join and check for any subsequent leave/removal
  through match start. An all-club unique match/account key prevents duplicate
  score writes even in a cross-club race.
- Authoritative match integration, policy approval (including club creation
  entitlement and atomic economy authorization), membership and invitation
  eligibility, notifications, privacy/retention of club audit/history and
  any later correction policy remain open. No membership fee, currency
  transfer, or competitive advantage is added.

## S09-W01-T03 — geographic leaderboard and presentation

- `SocialLeaderboard` projects a complete viewer-authorized Ranked season
  snapshot, with explicit public/leaderboard consent and disclosed geographic
  scope. It validates country/province/city filters, excludes blocked or hidden
  players, rejects malformed/duplicate evidence, and ranks Cups, Wins or WinRate.
  Ties share rank and use the opaque alias for deterministic display ordering.
  No games means an unknown win percentage; unknown percentage is excluded
  from the WinRate ordering. No non-authoritative match count is accepted.
- Unity `SocialLeaderboardPresentation` supplies Persian/English filter and
  metric labels, display-only cups, wins, games and percentage formatting.
  Unknown/stale samples become dashes, not zero values or an invented rank.
  Actual connected friend, club and leaderboard pages, approved geographic
  directory, pagination/query adapter and device/accessibility review remain
  open. This model is intentionally not a standalone network client.

Verification: no new test or deployment run for this code-first work.
