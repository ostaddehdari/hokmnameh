# S06-W02 lobby and dashboard follow-up

The home layout reserves independent, mirrored Cup/League/Coins/Diamonds/Missions widgets above the four game domains. They show a typographic dash for unknown data (not zero); anonymous/local home has no authenticated live wallet or mission response. The existing no-entry-fee notice, Academy/Free routes, context-aware Ranked preview and disabled sponsor route are retained. No mocked balances or claims are exposed.

Persian metric labels use an offline shaped atlas from an OFL Noto Sans Arabic Bold file. The font itself does not ship. Regenerate with tooling/ui/build_lobby_metrics_fa.py and the pinned font hash in that script. Native dynamic Persian text remains an open S06-W01 gate.

Dashboard and nested overlays now have explicit focus scopes in addition to CanvasGroup/raycast shields; a selected control in another overlay, the background, or outside the lobby cannot retain keyboard focus while a modal owns it. Closing continues to use the existing focus restoration and modal transitions.

Remaining: bind any real authenticated metric snapshot only after account/session ownership and endpoint contracts are implemented. Existing online profile HUD badges remain authoritative-source-driven (Profile, Progress, Reputation); the final shared uGUI profile strip and device rendering acceptance are open. No currency/mission API or user data change was made.
