# S06-W05 / S07-W01 headless Ranked rehearsal

The existing editor-only synthetic state machine is now reusable by the headless .NET test assembly (HOKM_HEADLESS_UI_TESTS). It is still excluded from regular retail builds and never allocates a match or contacts the API. Controls refuse invitation answers/withdrawals or requeue when the synthetic link is stale.

Smoke tests exercise bilateral Duo acceptance, third-seat rejection, decline/withdraw/cancel, elapsed and unknown wait, all four Ready seats with duplicate responses, terminal timeout, requeue and disconnect/error. The existing 25 MM-01 synthetic backend candidate selection/quality/Ready checks are executed in the ordinary CI smoke suite. They do not activate ranked policy or attest actual traffic.

Missing: authenticated queue/admission endpoints and durable allocator integration, approved Mixed policy, real account identity, actual latency and physical Unity acceptance. S06-W05 remains behind S07-W04-T05 and S07-W06-T05. No live queue or MMR is exposed.
