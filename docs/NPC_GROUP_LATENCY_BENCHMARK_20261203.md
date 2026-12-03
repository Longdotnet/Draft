# NPC Group — latency benchmark, 2026-12-03

## Production baseline (revision 9e836e6, Vietnam local time UTC+7)

Durable trace, milliseconds (not synthetic provider delivery):

| Stage | First sample | Second sample |
|---|---:|---:|
| enqueued → submitted | 619 | 111 |
| submitted → event_accepted | 2114 | 884 |
| event_accepted → reply_committed | 22894 | 19545 |
| reply_committed → reply_observed | 311 | 92 |
| reply_observed → first Zalo part | 487 | 296 |
| enqueued → first Zalo part | 26425 | 20928 |
| enqueued → done | 26430 | 25362 |

First sample started 19:25:19.698 and finished 19:25:46.128.
Second sample started 19:27:10.793; text arrived 19:27:31.721;
sticker arrived 19:27:36.152. The trace cannot prove the text of a
request or decompose hosted Dot scheduling, reasoning, and tool dispatch.
Callback acceptance does not mean the Dot has generated a response.

## Changes

* Group submission combines idempotency, active subscription selection,
  group binding and durable message insert into a single storage operation.
  No bypass of the ACL, no cached authorization, no model substitution.
* Personal-mode call signature remains unchanged.
* MCP server guidance instructs a direct single reply call for simple chat
  without unnecessary lookups or progress. Hosted runtime controls the
  actual execution and may cache server guidance.
* Additional trace points: callback_started, callback_http_accepted,
  reply_tool_entered, reply_committed (actual post-transaction timestamp).
  Existing traces identify enqueue, submit, reply observation and provider receipts.

## Local benchmark

From the bridge root (same script on baseline and changed implementation):

```powershell
Set-Location C:\Project\Draft-dot-integration\server\NpcDotBridge
$env:PYTHONPATH = (Join-Path (Get-Location) 'src')
& 'C:\Project\dots-bridge-poc\.venv\Scripts\python.exe' tests/benchmark_group_latency.py
```

Each run: 10 warmups, 100 measured requests; file-backed local SQLite,
mock HTTP callback, synthetic reply, durable reply readback.
Separate second run injects 15 ms delay per storage operation to illustrate
the impact of remote-storage overhead; this is not measured PostgreSQL RTT.

| Metric (ms) | Baseline mean | Changed mean | Baseline p95 | Changed p95 |
|---|---:|---:|---:|---:|
| Submit, local | 20.267 | 8.557 | 24.731 | 9.813 |
| Through callback, local | 42.594 | 31.751 | 50.445 | 35.541 |
| Complete local round trip | 57.773 | 47.428 | 67.433 | 53.452 |
| Submit, injected delay | 129.826 | 34.515 | 140.659 | 36.347 |
| Through callback, injected delay | 226.820 | 127.492 | 258.295 | 131.203 |
| Round trip, injected delay | 290.952 | 188.086 | 326.294 | 191.366 |

Storage operations per submit: 4 → 1. Full simulated cycle: 9 → 6.
The benchmark measures only the bridge. It cannot validate a three-second
live AI response, actual callback RTT, PostgreSQL performance, or Zalo send.

## Acceptance

Keep the existing Strict Dot contract. Do not replace greetings with canned
answers, silent fallbacks, or other providers to manufacture a latency win.
Measure at least 10 live simple chat turns after both services are live and
listener is connected, and report p50/p95/maximum, with first-text and final
sticker delivery distinguished. Avoid sending unsolicited test messages to
the group. If hosted callback-to-tool latency remains above the target,
backend optimization alone cannot establish a three-second SLA.
