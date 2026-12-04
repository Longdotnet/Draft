# NPC P1 — Conversation Intelligence

## Contract

The existing LONGGFORFUN group-only Dot, OAuth connection, npc-group
subscription, account-wide UID ACL and group activation remain authoritative.
No new AI provider, agent, subscription, scheduler or ambient ingestion.

- Routing recognizes explicit correction/resume/reference cues; ordinary group
  messages and ambiguous bare acknowledgements do not wake NPC. A native reply
  or explicitly addressed acknowledgement can continue a task.
- Draft pins the scoped previous turn and bounded execution evidence before
  submission. Pins survive retries; old already-pinned jobs keep their original
  wire payload. A failed unsubmitted turn cannot revive an older task.
- The optional conversation_state argument on reply_to_app persists a bounded
  model-generated draft (goal, phase, intents, slots, missing, next_steps).
  State is saved atomically with the reply. One active task per account/group/
  actor; normal chat can omit it. A draft is not execution authority.
- Delivered context uses a 180-second lease by default. Active task phases
  use 900 seconds by default, bounded to 900. Failed/uncertain prior requests
  have a short recovery lease and never supply an unconfirmed reply as fact.
- Verified action outcomes come from existing backend receipts, not model
  text. Continuation cannot repeat a confirmed creation or an uncertain
  mutation. A fresh explicit request may create a new task. Existing
  request-level idempotency, native permission and delivery checks remain.
- A bounded context window and receipt summary support multi-turn corrections;
  model interpretation, multi-intent planning and adaptive phrasing still run
  in the hosted Dot. Cancellation does not guarantee interruption of a native
  provider operation already in flight.

## Reproducible local benchmark (2026-12-04)

Baseline source: c79275b. The same synthetic corpus is executed against the
baseline bridge and the P1 bridge using actual store transactions with simulated
Dot/provider responses. These are parameterized fixture cases, not independently
observed Zalo conversations.

| Category | Baseline | P1 |
|---|---:|---:|
| Simple chat contract | 250/250 | 250/250 |
| Typed context | 0/250 | 250/250 |
| State correction | 0/200 | 200/200 |
| Ordered orchestration contract | 200/200 | 200/200 |
| Multi-user scope | 150/150 | 150/150 |
| Authorization | 150/150 | 150/150 |
| Recovery evidence | 0/150 | 150/150 |
| Reference transport | 150/150 | 150/150 |
| Total | 900/1500 | 1500/1500 |

Corpus SHA-256:
`bee359192ddb2c2b12767c76788ac211e9fac4e61df92029363d3e73e97cdfd8`.
Baseline lacks typed task state and prior outcome transport; the 600 failures
measure these contract gaps, not a model reasoning score.

Routing benchmark: 76/111 -> 111/111, precision 100%, recall 44.44% -> 100%.
Legacy routing corpus: 129/129. Final isolated run: P1 9.32 microseconds P95
over 555,000 evaluations, legacy 21.96 microseconds over 645,000 evaluations.
Both timing gates passed; earlier concurrent-host runs exceeded the gate.
These are batch-average local classification timings, not per-message or
network/model latency. Routing unit tests: 14/14.

Final local relay regression: 37/37 (including all eight concurrency cases).
Targeted group/poll/recovery regression: 15/15, including five overlapping
relay tests. Build target net9.0; tests on this Windows machine required
DOTNET_ROLL_FORWARD=Major because only the .NET 10 compatible runtime is
available. This is not a native .NET 9 production verification.

| Actors | Workers | Delivered | Duplicate | P95 (ms) |
|---:|---:|---:|---:|---:|
| 5 | 4 | 5/5 | 0 | 2629.4 |
| 10 | 4 | 10/10 | 0 | 4804.4 |
| 20 | 4 | 20/20 | 0 | 6789.5 |
| 50 | 4 | 50/50 | 0 | 20997.1 |
| 100 | 4 | 100/100 | 0 | 68663.6 |

Full Python suite on Windows: 654 passed, 4 skipped, 2 failed. Both failures
were reproduced unchanged from an isolated archive of c79275b:
`test_auth.py::test_private_database_creation_and_symlink_rejection` and
`test_config.py::test_generated_config_roundtrips_with_private_keys_and_relative_db`
(Windows reports 0666 instead of POSIX 0600). No security assertions were
weakened. Linux/PostgreSQL-specific verification remains outstanding.

Baseline GitHub CI run 47299876903 had 43 AutoSession failures (3101 passed,
1 skipped), including missing MatchSessions tables; not P1 regressions as
those failures precede P1. Candidate full CI must be assessed separately.

Run from the repository:

```powershell
Set-Location C:\Project\Draft-dot-integration
$env:PYTHONPATH = Join-Path (Get-Location) 'server\NpcDotBridge\src'
& 'C:\Project\dots-bridge-poc\.venv\Scripts\python.exe' server/NpcDotBridge/benchmarks/conversation_p1.py --mode local
```

For the baseline, archive c79275b's server/NpcDotBridge/src in a separate
temporary directory, set PYTHONPATH to its src, then invoke the same current
benchmark script. Its expected non-zero exit identifies the missing contracts.

## Live acceptance boundary

The manifest and independent observation scorer are available in
`benchmarks/conversation_p1.py`. Export with --mode manifest --output PATH;
score JSONL with --mode score --observations PATH. The scorer requires an
independent reviewer, evidence reference, exact observed tool sequence,
semantic assessment, scope and verified delivery; missing cases cannot pass.
Mutation cases also require independently verified receipts where specified.
Fixture prompts/expected sequences are candidate templates; establish realistic
authorized test fixtures before live use (do not execute them in ordinary groups).

Semantic targets, 3-second live P95, actual Zalo provider receipts and hosted
model memory isolation are not established by local tests. Observe real
authorized ingress, callback, tool execution and confirmed delivery; do not
fabricate request IDs, tool results or send production load traffic. Use an
isolated PostgreSQL test DSN for database-specific regressions.

Rollback: NpcDot__ConversationEnabled=false disables implicit continuation and
new context resolution. Full code rollback requires compatible deployments of
both services; the added tables and column are additive, no data reset.
