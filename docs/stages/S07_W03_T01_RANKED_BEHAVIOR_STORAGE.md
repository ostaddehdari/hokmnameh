# S07-W03-T01 candidate durable behavioral evidence

Migration 034 adds an append-only, internal origin and correction ledger. A canonical origin key is either match/account or reviewed case ID globally. The transaction uses an advisory key lock across workers and verifies the recorded ranked match and exact account seat; it stores an origin/correction once, treats exact retries as no-ops and rejects renamed results, mismatched subjects and changed decisions. The account projection keeps original evidence and omits corrected effects. The adapter never applies sanctions, admission restrictions, cup/coin changes or a public endpoint.

The isolated loopback CI fixture tests concurrent origin/correction, retry after correction, globally scoped verified report and account projection. Authentication and authority of upstream adjudicators, policy approval, durable queue recovery integration, staging migration and real execution are separate gates.
