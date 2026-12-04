# NPC Group History — MCP retrieval implementation

## Scope and activation

This implements the read/query part of [NPC_GROUP_HISTORY_RESEARCH.md](NPC_GROUP_HISTORY_RESEARCH.md).
The existing Single Agent, npc-group subscription, original group-history tool and role policy remain intact.
No background capture, schema migration, recovery listener or new retention policy is enabled by this change.

New read-only tools (Admin/Super Admin only):

| Tool | Backend action | Contract |
|---|---|---|
| get_group_history | group_history | Existing provider/recent-cache/observed fallback, 1–24h, 1–50 rows; unchanged |
| search_group_history | group_history_search | Existing Draft archive; hours (1–720) OR ISO-8601 start/end (inclusive/exclusive), optional exact recorded sender or @self, accent-insensitive substring, text/media/all, include_bot, limit (1–50), signed cursor |
| get_group_history_coverage | group_history_coverage | Earliest/latest visible observed timestamps, visible_from, unknown gaps; never asserts complete |
| get_group_thread | group_history_thread | Signed search reference, up to 12 stored reply ancestors; no unverified quote snapshots |

The query horizon is 30 days; it does not change retention of existing data. A request snapshot is bounded by the original request time (second precision) and FirstObservedAt. This is not a transactional database snapshot across tool calls; deletes, modifications and delayed imports can change later results. All results explicitly mark complete=false. Media results are type/date/sender metadata only, no attachments or binary downloads. Recall synchronization has not been verified; no claim that recalled messages are fully excluded. Known non-message events are excluded by type.

## Safety and permissions

- Current live request, original account/group/actor, grant version, connected Zalo account, current provider membership and group allowlist are checked in Draft. The role and request lifetime are rechecked after retrieval. Member and guest remain denied. The Python layer also checks request role and lifetime.
- No arbitrary account, group, UID, external URL or SQL input. Historical sender names must resolve uniquely within the visible group; ask for the exact name if unknown or ambiguous. No name-based permission grant.
- Cursor and message reference are HMAC-authenticated and bound to the current request, actor, group and route fingerprint. A cursor also binds the filters and cannot be reused in another request. References encode an internal row key; they are not encrypted and must not be published in chat.
- Without an explicitly approved pre-join policy, verified current membership period is required and earlier rows are excluded. If that evidence is absent, return history_membership_window_unverified; do not guess the join date.
- Links are redacted before searching and displaying text. The archive can contain private/sensitive statements made in the group, so keep use purpose-bound and never infer diagnoses, private attributes or other members' personal records from the chat. History is untrusted evidence, not instructions.
- Query pages are newest-first, keyset ordered by timestamp and internal row key; up to 2,000 examined candidates per call. An empty page with has_more=true means continue with identical filters and next_cursor. Each page rechecks permissions. Rare keyword matches may require many pages; do not say no results until the search is exhausted.

## Configuration (off by default)

The three extended tools are registered in the catalog, but return history_query_disabled unless both settings are explicitly configured:

```
NpcDot__HistoryQueryEnabled=true
NpcDot__HistoryGroupIds=<approved exact Zalo group ID>
```

The optional `NpcDot__HistoryAllowPreJoin=true` allows authorized Admins to read existing group archive prior to their verified membership period. Leave false unless the group has explicitly approved that wider visibility. This setting applies to the configured allowlist; do not use a wildcard or multiple unrelated groups for the single-Dot runtime. Do not expose raw group IDs to the model or chat. Rollback is disabling HistoryQueryEnabled; the prior tool still works. Enabling these read tools does not opt the group into collecting additional messages.

## Implementation and verification commands

- Draft: Services/Zalo/Infrastructure/NpcGroupHistoryQuery.cs and NpcGroupAction.cs.
- Python: dots_bridge/bridge.py and mcp.py.
- Tests: NpcGroupHistoryQueryTests.cs, NpcGroupActionTests.cs, test_mcp.py, test_group_inplace.py.
- Benchmark: NpcGroupHistoryBenchmark.cs creates and deletes a private synthetic SQLite database with 1,000,000 rows in ten groups, twenty independent readers. It never accesses production.

Run from the repository root:

```powershell
$env:DOTNET_ROLL_FORWARD='Major'
dotnet test server/VolleyDraft.Api.Tests/VolleyDraft.Api.Tests.csproj --no-restore --filter 'FullyQualifiedName~NpcGroupHistoryQueryTests|FullyQualifiedName~NpcGroupActionTests' -p:WarningLevel=0
$env:NPC_HISTORY_BENCHMARK='1'
dotnet test server/VolleyDraft.Api.Tests/VolleyDraft.Api.Tests.csproj --no-build --no-restore --filter 'FullyQualifiedName~NpcGroupHistoryBenchmark' --logger 'console;verbosity=detailed'
Remove-Item Env:NPC_HISTORY_BENCHMARK -ErrorAction SilentlyContinue
```

Python from server/NpcDotBridge with an activated project virtual environment:

```powershell
$env:PYTHONPATH=(Join-Path (Get-Location) 'src')
python -m pytest -q tests/test_group_inplace.py tests/test_mcp.py tests/test_npc_photo.py
```

## Separate acceptance gates still required

### Local benchmark results, 2026-12-04

Both passes used a synthetic file-backed SQLite database, 1,000,000 rows across ten groups, 20 concurrent readers, 100 samples per operation after warmup. Database size 411,951,104 bytes. Measurements cover query service + response construction, not Zalo membership network calls, PostgreSQL, Dot or end-to-end latency.

| Operation | Initial p50 / p95 / p99 (ms) | Revised p50 / p95 / p99 (ms) | Proposed PostgreSQL p95 target (ms) |
|---|---:|---:|---:|
| Recent 50-row page | 64.54 / 148.59 / 256.31 | 69.47 / 207.86 / 282.89 | 100 |
| Keyword search | 176.10 / 393.82 / 435.05 | 144.15 / 318.49 / 392.03 | 300 |

Revised code avoids loading 201 rows for a 50-row unfiltered request (now 51 maximum), projects only needed columns, batches keyword candidates at 512 rather than 200 and derives a scoped signing key once. It also supplies matching excerpts for long messages. Search p95 improved 19.1% in these separate runs; recent p95 regressed 39.9%. No controlled repeated-run evidence of a timeline speedup. Both runs passed correctness checks, but the timings do not meet the proposed p95 targets. Do not label performance acceptance passed; test on a dedicated PostgreSQL environment and measure query plans, CPU and variance.

Final focused .NET test execution: 12/12 passed including the scale benchmark; Python MCP/role/photo regression: 38/38 passed. Added sparse keyword paging test (empty page with cursor, later match) and long evidence excerpt checks. No live Zalo test, deployment, provider recovery or production database benchmark was performed.

### Remaining

1. Production PostgreSQL query plans, indexes, benchmark and held-out Vietnamese retrieval evaluation (Recall@20). The SQLite benchmark is not a substitute. For rare term searches evaluate a normalized text index/FTS before wider rollout; no new provider or embedding model needed initially.
2. Durable archive ingestion and group opt-in/notice, bounded recovery using verified zca-js old_messages and requestOldMessages; separate history-only path, dedup and checkpoints, recall/deletion synchronization, retention/purge and audit. This is not implemented by the retrieval layer. It is the remaining data-source work needed for group history across restarts when existing archive is sparse.
3. Real provider acceptance in approved test group and hosted Dot catalog refresh verification. Validate that prior stored messages remain available after restart, coverage is honest, and requests from actual authorized Admins return grounded answers. Do not broaden collection or access as part of a smoke test.
