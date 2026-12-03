# NPC group — concurrent callback benchmark and native poll diagnostics

## Production evidence, 3d8c977

Vietnam local time on 2026-12-03. The measured interval starts at the Draft
enqueue trace, and ends at the first confirmed Zalo provider receipt.

| Start | First delivery (s) | HTTP callback (s) | Callback accepted to reply tool entered (s) |
|---|---:|---:|---:|
| 20:09:47.844 | 15.845 | 0.949 | 14.041 |
| 20:10:49.504 | 20.294 | 0.957 | 17.642 |
| 20:11:39.138 | 48.609 | 1.897 | 44.915 |

The last request called POST /v1/npc-group-polls at 20:12:22, but the
user saw rejected. Older code did not log the reason for this rejection.
The incomplete membership directory is a suspected cause, not a confirmed
provider payload finding. The fix includes exact normalized member IDs
from the SDK versioned directory and admin directory; when the directory
is incomplete, it uses the existing read-only linked directory lookup.
Membership checks remain fail-closed. No invite link is created or changed.
New bounded rejection reasons are persisted with the existing job receipt
and returned to the Dot. No automatic replay of the completed request.

The follow-up candidate filter also recognizes title and option
clarifications and explicit poll requests inside an active actor lease.
No broad group chat ingestion is enabled.

## Concurrent local benchmark

Run from the Python bridge project:

```powershell
Set-Location C:\Project\Draft-dot-integration\server\NpcDotBridge
$env:PYTHONPATH = (Join-Path (Get-Location) 'src')
& 'C:\Project\dots-bridge-poc\.venv\Scripts\python.exe' tests/benchmark_group_concurrent.py
```

Each burst uses a new file-backed SQLite database, one warmup owner turn,
5/10/20 simultaneous synthetic member submissions, actual bridge worker
loops, and 1 second injected HTTP latency per callback. Synthetic replies
are written in reverse request order and read back to check correlation.
This is not a production callback load test or a model benchmark.

| Actors | Workers | P50 callback (ms) | P95 callback (ms) | Max (ms) | Events/s | Matched replies |
|---:|---:|---:|---:|---:|---:|---:|
| 5 | 1 | 3264.2 | 5332.1 | 5332.1 | 0.94 | 5/5 |
| 5 | 4 | 1114.7 | 2229.4 | 2229.4 | 2.24 | 5/5 |
| 10 | 1 | 6208.6 | 11107.2 | 11107.2 | 0.90 | 10/10 |
| 10 | 4 | 2328.5 | 3462.2 | 3462.2 | 2.89 | 10/10 |
| 20 | 1 | 11361.0 | 20208.5 | 21256.5 | 0.94 | 20/20 |
| 20 | 4 | 3552.7 | 5773.1 | 5773.9 | 3.46 | 20/20 |

The four workers handle independent callbacks concurrently and use the
existing atomic durable claim. Same-request duplicate callbacks were
asserted absent in this benchmark. Hosted Dot scheduling, PostgreSQL
state locking, Draft relay throughput, native Zalo mutation serialization,
rate limits and actual simultaneous model execution are not covered.
Do not claim three-second end-to-end responses. No AI provider fallback.

Default group delivery workers: 4, bounded 1–8. Set
`NPC_DOT_GROUP_DELIVERY_WORKERS=1` to restore one worker in the embedded
host. Personal mode always uses one. Existing subscription and OAuth state
are unchanged. Multiple independent requests can complete out of order;
the response remains tied to its own request ID.

## Acceptance still required

After both services run the same new revision and listener is active,
verify a new explicit poll request in Zalo, including the provider receipt.
For concurrency, use actual authorized actors in the bound group, compare
per-request enqueue/callback/tool/delivery timestamps, record P50/P95/max,
missed or duplicate replies, and verify no cross-actor context.
No unsolicited production load test or poll was sent by the benchmark.
