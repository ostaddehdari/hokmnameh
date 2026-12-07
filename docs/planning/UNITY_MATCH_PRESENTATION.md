# S06-W03: match-table foundation

The first table pass is a responsive 2D composition in the safe-area match view. The local seat stays at the bottom, partner opposite, and public cards appear near the seats that played them. Hakem, active seat, trump, score and tricks stay visible. A compact result shows the final score.

The hand is always private to the local player. The existing snapshot freshness/turn capability is required alongside shared Classic follow-suit rules. Tapping selects; a separate confirmation dispatches via the existing launcher command. Selection clears when freshness or legality is lost, the trick changes, a cut starts, or the user leaves. The renderer never advances rules, publishes rewards, or changes the server deadline.

A final 75-degree art/camera treatment, mobile acceptance, Persian match copy, deal animation/speed options, and history/replay are out of this slice.

## Cut interaction (S06-W04-T01)

Online and LAN displays share a decorative deck and a local cut draft. Only an authorized, current cutter sees drag/step controls; selected position is not announced to the other seats. Sending uses the existing versioned server or LAN command. The UI does not claim confirmation or reveal cards before the authoritative phase advances. The draft resets for a new live version/commitment or when leaving the room.

Privacy acceptance S02-W07-T04 remains deferred, as do the staged deal animation, speed modes, and skin presentation. No new transport, rules, or public proof fields were added.
