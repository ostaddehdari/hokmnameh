# S06-W06-T05 — runtime Hall player pilot

The runtime Secret room uses only the own-account lobby projection. It exposes locked completion/clue counts, canonical three-symbol input via tap or drag to the sequence, explicit free hint and clear/check actions. The command includes only exact puzzle revision and ordered symbols; it is local Development only, bearer/account/generation scoped, and never retried automatically. Incorrect response clears the sequence and communicates no pieces/coins lost. Solved response does not locally grant or mark completion; a fresh server view must establish Solved and Pending/Claimed. Missing/unapproved publication, malformed projection, expired/account-swapped snapshots fail closed. No private answer or client-side grant is present.

The actual HTTP/PostgreSQL test uses a synthetic trusted publication, then reads its own/locked/solved JSON into the actual runtime DTO and checks canonical ordered input, stale receipt rejection and privacy. The Editor rehearsal remains separate.

Remaining: independent official story/puzzle and clue/publication authority, production release, real Unity build/Play Mode, low-end touch/drag/RTL/accessibility. Static shaped Persian labels are used where available; dynamic approved Persian hint is exposed to screen-reader, with approved English text visually until runtime shaping is accepted. This is not a claim of real-device acceptance or production readiness.

## Follow-up: terminal receipt across refresh and navigation

A validated Solved command receipt seals that exact immutable puzzle key for
the authenticated session. It cannot grant cosmetics, change completion or
show a claim locally. While the authoritative snapshot remains or regresses
to Available, the screen holds inputs and requests/awaits refreshed authority.
Only an authoritative Solved projection displays its reward status. A transient
missing projection or modal close/reopen does not reopen the command; a new
session epoch/logout, different account or valid different puzzle revision
clears the local fence. The authenticated callback carries the exact opaque
session scope, so a delayed receipt cannot seal a new session. Synthetic
portable checks cover scope, stale Available, null refresh, authoritative
Solved and revision change. Actual Unity, drag and release acceptance remain.
