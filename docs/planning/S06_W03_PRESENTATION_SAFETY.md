# S06-W03 / W04 presentation safety follow-up

The 75-degree match projection remains presentation-only; input uses the actual hand button geometry and a separate confirmation. Explicit fresh-state, current-seat, phase, GUI enabled, and legal-card gates apply to trump and play, so a stale/disabled view cannot dispatch a gameplay command. The server/LAN still validate independently.

The four animation modes are tested by a headless clock-driven fixture across 15/30/60/120 synthetic sample rates, skipped frames and explicit skip. Invalid public cursor/phase combinations suppress old motion and require a fresh baseline rather than replaying stale queues. The timeline never receives game commands or hidden cards. Existing E04 acceptance and sponsored skin parity remain separate.

Physical 75-degree view, touch accuracy, GPU and Unity rendering acceptance are pending; synthetic timing is not measured device FPS. Final replay/history navigation and full native UI remain open.
