# NPC P0 — Multi-group

## Contract

One existing group-only Dot, OAuth connection and npc-group subscription.
An authenticated real Super Admin request activates its originating group.
Existing account-wide UID grants are unchanged; an Admin/Member cannot activate
another group. No group name or caller-supplied destination selects the group.
The old npc_group_scope key is retained; new activated scopes are stored as
separate keys in the existing durable bridge_meta transaction. No database
reset, subscription replacement or manual migration is required. If a previous
version is restored, it retains the first group and rejects additional groups.

The Draft job ID, actor ordering and conversation lease already include the
account, thread and sender. A reply/native action targets the originating job.
The bridge refuses cross-group prior-turn references and cancellation, including
the same actor hash supplied for two groups. Group events and MCP instructions
restrict use to the current request. Hosted Dot model-memory isolation is not
technically guaranteed by this application; do not use personal memory or
connectors or carry another group's data into replies.

## Acceptance

In a new group where Bott participates, the Super Admin sends an addressed
request, e.g. /dot hello. /npc ping alone is a local backend check, not activation.
After the first admitted turn, an existing granted UID can use Bott there.
Verify two groups with distinct harmless questions, same-actor follow-up,
native member resolution, and the original group after restart. Verify all
provider receipts and that no other group receives a response.
The extended history feature remains separately controlled by its existing
group allowlist and membership policy. No ambient history collection added.

## Local evidence

Baseline: commit 5cd417f. Its single-group fence rejects a second group.
Candidate: SQLite, 20 actors, 4 delivery workers, synthetic webhook delay
50 ms, three independent runs per scenario. Report median run P95; this is
queue-to-webhook acceptance, not Zalo/hosted AI end-to-end latency.

| Scenario | Median run P95 (ms) | Successful requests/replies per run |
|---|---:|---:|
| Baseline, 1 group | 1078.9 | 20/20 |
| Candidate, 1 group | 1043.5 | 20/20 |
| Candidate, 3 groups | 1051.0 | 20/20 |
| Candidate, 10 groups | 1134.4 | 20/20 |

Each candidate run verified group and actor metadata at webhook and stored
reply, and unique request IDs. This small local sample is not evidence of a
statistically significant speedup or a production AI SLA.
Initial Windows benchmark cleanup hit a SQLite file handle held by an executor
thread; the benchmark now deletes the temp directory after asyncio.run drains
the executor. This is a test-harness change.

Reproduce from server/NpcDotBridge with the project's Python test environment:

```powershell
$env:PYTHONPATH=(Join-Path (Get-Location) 'src')+';'+(Join-Path (Get-Location) 'tests')
python -c 'import json; from benchmark_group_concurrent import run_benchmark; [print(json.dumps(run_benchmark(20,4,0.05,g))) for g in (1,3,10) for _ in range(3)]'
```

PostgreSQL tests require an isolated test DSN, not the production database.
Live multi-group validation is separate from source tests and deployment.
