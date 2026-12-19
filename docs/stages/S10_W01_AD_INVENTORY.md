# S10-W01 — Inline ad inventory and measurement

## S10-W01-T01 — Approved inventory and durable receipts

The internal PostgreSQL adapter publishes immutable campaign revisions with an explicit approval receipt. A placement is issued only for a live account-bound session and a recent observation from the trusted navigation authority. The results slot also requires a participant in a recently completed Free or Ranked match with a committed end time and winning team. The database serializes issuance and recording through the account row. Match-scoped operations acquire the match lock first, in the same order as the award writer. An expired or superseded unbilled placement can be replaced. Billing keeps one durable receipt per placement scope: campaign and slot per account/session for nonmatch surfaces, or campaign and slot per account/match for results across renewed sessions. A campaign revision change does not reset that scope.

The recorder checks exact campaign, creative, placement, session and match attribution, continuous foreground, approved safe surface throughout exposure, the visibility threshold and the time window. Identical retries return Duplicate. Changed attribution or an evidence identifier reused for a different receipt cannot bill again. Expired and invalid observations create no receipt. The internal billing read returns campaign/revision/slot counts by time window, with no user-level events. Account deletion removes placements while the independent accounting receipts retain only campaign fields, opaque receipt identifiers, digest and recording time. Operational access, data lifecycle and billing export require an approved integration before launch.

## S10-W01-T02 — Consent-scoped targeting

Missing consent defaults to all targeting dimensions disabled. Changes use a compare-and-swap revision under the account lock. A targeted issue checks each enabled dimension independently. It reads the authoritative profile level only when the campaign needs it and consent permits it. The live adapter must supply a consented coarse region and device class, never raw coordinates, IP-derived location, fingerprint, or device identifier. No region observation, user level or device class is written to the impression ledger. A changed consent revision prevents an outstanding targeted placement from being billed.

## S10-W01-T03 — Reserved inline surface

The server permits Lobby, Tournament Directory and completed Results only. Any other surface, background state, overlay interaction or stale observation denies issuance. Unity's `InlineAdSlotView` displays an approved texture inside an existing reserved banner area, clears it on a context change, focus loss or expiry, and leaves tap handling to the host layout. The view produces no playback or billing event.

These are internal source contracts. Release requires a trusted layout/navigation and continuous visibility adapter, authoritative publication of final match summaries, approved content, consent UX, and acceptance evidence for billing concurrency and Unity transition behavior. No tests or deployment were run for this code pass.
