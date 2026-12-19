# S09-W02 — outside-match social chat

## T01 — moderation before delivery

The internal PostgreSQL adapter accepts private messages between confirmed, unblocked friends. It locks the same account pair as social consent and friendship writes. Each sender request ID binds its recipient and exact keyed fingerprint. A retry in the retained period returns the recorded outcome for the same payload and conflicts on a different payload. The per-sender attempt limit caps storage within the moderation window. The repeat limit counts the same normalized text sent to the same recipient.

Persian and Arabic equivalents, diacritics, script format marks, repeated letters, split tokens, and configured mixed-alphabet substitutions are folded before the approved versioned lexicon runs. The matcher joins bounded whole-token sequences. Inbox reads recheck friendship and blocks, select accepted records only, and use an ordered cursor. Rejected text cannot reach the inbox. The service accepts a trusted account identity and resolves keys through server authority. The API adapter must derive the account from authentication and resolve the friend alias server-side.

## T02 — reports, restrictions and appeal

A recipient may report an accepted message. A sender may challenge their own rejected content while the encrypted record is retained. The actor can open at most one case for that message. Case transitions update by revision and record the actor and time in the same transaction. Staff evidence reads and decisions require separate authoritative grants. Participants cannot moderate their own cases. Review evidence is the single relevant encrypted message and bounded decision metadata. The initial reviewer cannot resolve an appeal.

Only independently confirmed recipient reports escalate from a warning to time-limited chat restrictions. An overturned decision immediately drops out of restriction and escalation reads. Incorrect-filter review remains separate from sanctions. The policy sets all windows and durations, applying to chat only.

## T03 — privacy and filter quality

Evidence uses AES-GCM with message ID and both account IDs bound into authenticated data. A separate key generates keyed fingerprints. The server key ring retains old keys for authorized reads and replay checks through applicable retention windows. The bounded retention sweep keeps live case evidence and deletes expired records with dependent case and audit rows. A separate legal-erasure operator grant allows a bounded per-account sweep after the authoritative account lifecycle marks the account deleted. The filter-quality evaluator emits aggregate true/false positive and negative counts from an authorized labeled corpus.

Migration 021 creates the storage schema. Service registration, authenticated social UI and routes, approved policy and lexicon, key lifecycle, staff role binding, retention scheduling, and acceptance runs remain open. No labeled corpus or runtime verification was used in this implementation.
