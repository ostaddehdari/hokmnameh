# S09-W04 — Royal profile showcase

| Task | Implementation |
| --- | --- |
| S09-W04-T01 | The internal PostgreSQL adapter uses explicit ordered selection bound to the exact showcase and profile privacy versions. A hide operation requires the active owner and clears the selection atomically, advances its version, and takes no reason. |
| S09-W04-T02 | The immutable story registry provides published fictional artwork and titles. Fixed Persian and English badges distinguish fiction from separately reviewed historical content. |
| S09-W04-T03 | The design evaluator rejects proposals with shared progress, transfers, economic effects or Ranked effects. Compatible club and vault designs still require independent P3 approval. |

## API integration contract

The store accepts an authenticated account identifier from a trusted server adapter. Public reads take the viewer and an opaque social profile alias. Each read samples current profile privacy and both directions of blocking, then checks the exact selected collection revision, committed completion, current effective pieces and review clearance. A changed social privacy version invalidates the previous showcase consent, even if the player restores the earlier settings. Missing authorization, unknown review status and excluded artwork fail closed. Empty and unavailable views return the same result. A future endpoint must disable caching for these projections.

The view contains the profile alias and the selected artwork's localized title, opaque bundle key and classification. Historic completion dates, claims, inventory, awards, audit records, private account identifiers and review evidence stay in the underlying stores. Account-row locking serializes selection and revocation with social privacy writes and Royal ownership changes. The owner adapter exposes selection versions for conflict recovery. Migration 023 creates empty settings and item tables.

The historical presentation lane requires an independent committed review and refuses to relabel an existing fictional story, character or artwork. The current store draws only from the fictional catalog. Unity has a bounded bilingual presentation helper for authorized artwork. Content publication, route and screen wiring, the independent historical approval source, and release decisions remain pending. No P3 club or vault runtime is enabled. No new test or deployment ran during this code pass.
