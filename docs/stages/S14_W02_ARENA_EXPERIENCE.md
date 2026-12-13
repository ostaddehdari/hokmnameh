# S14-W02 · Editor-local Arena experience

Open **Local options → Arena practice · Editor** in Unity Editor Play Mode.
The selection screen teaches the four provisional powers and offers two
repeatable teaching hands. **Train as Hakem** exercises initial selection,
delegation and the opening lead decision. **Train against the Hakem** exercises
the opponent veto window. Both hands allow ordinary cards and conditional
break-suit play. The remaining seats are local bots.

| Task | Implementation |
| --- | --- |
| S14-W02-T01 | Fully separate Arena round, role choices, Persian/English teaching guide and tactical action screen. The screen shows the current phase, time remaining, actor seat, own charges and tricks. Legal actions come from the selected ruleset's viewer projection. Card, trump and power selections require confirmation and reset on a revision change. |
| S14-W02-T02 | Brief, optional feedback for a public committed power receipt. Arena effects can be switched off, and the existing Reduced Motion preference suppresses the transient tint. Feedback never blocks input or changes a timer. The presentation receives only the actor's hand and public plays. A practice bot receives its own seat projection. |
| S14-W02-T03 | The existing safe-area transformation and scroll container handle small viewports. Shaped Persian labels, right-to-left card order, suit glyphs and touch-sized selection/confirmation controls ship with the Editor view. Device, user, contrast and accessibility acceptance remain pending. |

Arena authority and controls are compiled into this view only in the Editor.
The cards are deterministic synthetic teaching fixtures. They do not represent
sealed online deals. The local view creates no network session, ranking, reward
or Classic command. The approval status of the tactical parameters is covered
by the separate Arena rules document. No Unity run, Android build, device check
or test was initiated for this work.

The versioned Persian text resources use the existing Noto Sans Arabic atlas
generator with the `arena-practice` selector.
