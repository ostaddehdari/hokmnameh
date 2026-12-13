# S14-W01 — Separate Arena practice authority

`Hokmnameh.Core.Arena.ArenaRound` is a pure C# authority for one local,
unscored practice round. The immutable ruleset ID is `hokm-arena-v1`.
The provisional parameters belong to `arena-editor-synthetic-v1` and
require product approval and a balance review before any rollout. The
practice factory requires an explicit enable flag, that exact Arena
ruleset ID, a valid match ID and a 52-card permutation. It copies the
fixture deck. Classic and Ranked still use their existing authority and
do not dispatch any of these commands. Arena does not create XP, coins,
rank history, rooms, or network messages.

## S14-W01-T01 — Authority and tactical policy

| Phase | Eligible action | Cost and precedence |
| --- | --- | --- |
| Initial trump choice (12 s) | Hakem chooses a suit or delegates once to their partner | Delegation spends one of Hakem's two charges and preserves the original deadline. Only the new chooser can propose a suit. |
| Veto (8 s) | Each opposite-team seat may pass or veto | The first valid command for the active revision wins. A pass is final for that seat. Both passes or timeout confirm the proposal. A veto costs one charge, replaces the window with 12 seconds for the same chooser, and excludes the rejected suit. This second proposal is final. |
| Opening lead (6 s) | Hakem keeps the lead or transfers it to their partner | Transfer costs one charge and immediately starts the partner's play window. Pass and timeout keep the Hakem's lead. This choice occurs only once. |
| Play (20 s per card) | The active seat plays a legal card, or breaks suit with an off-suit card it owns | Following suit is the default. Break costs two charges, requires both following and off-suit options in the hand, and plays exactly one card in the current trick. It gives no additional turn. |

All seats start with two charges. Partners are opposite seats. Initial
cards are dealt in fixed counter-clockwise order from Hakem. The two
remaining four-card packets are issued only when trump is confirmed.
The opening window affects the first trick only. Subsequent tricks open
with the previous trick's winner. The first team with seven tricks ends
the practice round.

The local authority serializes submissions. It requires a seat, request
ID, expected revision, action and payload. An exact retry for the same
seat returns the original acknowledgement. A changed payload on the same
ID conflicts. New commands require a fresh revision and must arrive before
the deadline. The host passes monotonic milliseconds and advances expiry
at the prior authority deadline. The timeout policy chooses the lowest
eligible trump or card, accepts a provisional trump on veto expiry, and
keeps the opening lead on opening expiry.

## S14-W01-T02 — Separate ruleset and privacy boundary

The Arena factory does not accept the Classic ruleset identifier. The
existing live `RoomDirectory` does not accept the Arena identifier.
There is no route, queue, persistence, or migration for this experimental
mode. Any future multiplayer adapter must independently authenticate
the actor seat and establish its own approved deal and replay contract.

`Snapshot(seat, nowMs)` returns only that seat's hand, legal and Break
options, charge count, and copied public trick/receipt information. It
never returns the seed, full deck or another seat's private options.
Only the local host may call it for a seat it has the authority to
project. Presentation receives copies and cannot apply actions by
altering a response. No rules or balance values are approved for online
Arena by this work.

## S14-W01-T03 — Deterministic acceptance source

`ArenaRulesScenarios.Run()` is the opt-in smoke fixture behind
`--s14-arena-rules`. It covers version isolation, deck and projection
ownership, conflicting and repeated commands, exact deadlines,
delegation and veto precedence, charged lead transfer, legal Break
projection, and card conservation across 32 synthetic timeout rounds.
No fixture, build, device test or deployment ran in this work. Actual
balance, player accessibility, fair online dealing and multiplayer
acceptance remain open.
