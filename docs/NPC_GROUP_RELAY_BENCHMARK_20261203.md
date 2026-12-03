# NPC Group relay concurrency — 2026-12-03

## Scope

Strict Dot and group-only runtime remain unchanged. The primary C# relay worker retains local management commands, maintenance and all outgoing Zalo reply sends. Up to three additional workers in the default four-worker configuration process remote group submit/read stages only. Each iteration uses an independent DI scope/DbContext; existing atomic job lease and send fencing remain in place. Primary and auxiliary wake signals are separate so an auxiliary worker cannot consume the primary send notification. Python webhook workers capture an event generation rather than clearing a shared event, avoiding lost wakeups during interleaved arrivals. Startup logs expose actual worker counts without credentials.

Rollback: `NpcDot__RelayWorkers=1` returns to one C# worker; `NPC_DOT_GROUP_DELIVERY_WORKERS=1` returns to one Python callback worker. No new service, AI provider, subscription, grant or database schema changes.

## Measured local relay benchmark

`NpcDotRelayTests.Concurrent_group_relay_benchmark` starts the real .NET background service against temporary file-backed SQLite. Each synthetic actor has a distinct member grant and original message. Both configurations run the same candidate source; only worker count changes. Simulated sidecar submit delay 100 ms, read delay 25 ms, outgoing provider receipt delay 10 ms. Replies are immediate synthetic data, not hosted Dot inference; no actual Zalo traffic or production database access. Time starts after all requests have been enqueued and ends at the simulated outgoing receipt. Each row is one burst; not a statistically robust production latency distribution.

| Actors | Workers | Peak submits | P50 ms | P95 ms | Max ms | Receipts/s | Delivered | Duplicates |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 5 | 1 | 1 | 2440.5 | 3642.9 | 3642.9 | 1.37 | 5 | 0 |
| 5 | 4 | 2 | 1562.7 | 1795.6 | 1795.6 | 2.78 | 5 | 0 |
| 10 | 1 | 1 | 5640.3 | 6457.4 | 6457.4 | 1.55 | 10 | 0 |
| 10 | 4 | 4 | 1887.3 | 2495.1 | 2495.1 | 4.01 | 10 | 0 |
| 20 | 1 | 1 | 11098.8 | 12339.5 | 12417.2 | 1.61 | 20 | 0 |
| 20 | 4 | 4 | 4838.8 | 6293.3 | 6386.7 | 3.13 | 20 | 0 |

All 70 synthetic deliveries matched the distinct actors. Primary worker still serializes provider sends; this does not prove same-actor reply ordering, hosted concurrency, PostgreSQL capacity or actual AI response latency. The test also checks actor-scope identity, no duplicate submit and no duplicate delivery.

Run from `C:\Project\Draft-dot-integration`:

```powershell
$env:DOTNET_ROLL_FORWARD='Major'
dotnet test server/VolleyDraft.Api.Tests/VolleyDraft.Api.Tests.csproj --no-restore --filter 'FullyQualifiedName~NpcDotRelayTests.Concurrent_group_relay_benchmark' -p:WarningLevel=0 --logger 'console;verbosity=detailed'
```

Focused .NET regression (including poll, relay and sticker policy): 44 passed. Python focused regression including photo, poll and lost-wake test: 126 passed. Python wake test deliberately interleaves two workers around enqueue with a five-second fallback and requires the captured signal to be observed within one second.

## Actual production observations (revision 310ffa6, before this relay patch)

Both Render services reported live; Draft deployment finished 20:22:08 ICT. One active group subscription and one Zalo listener. Actual native poll action logged `status=created` at 20:30:27, requiring a non-mock provider poll ID. Final Zalo reply receipt at 20:30:32.857. No replay or direct poll mutation performed during investigation. Visual title/options in Zalo still require user confirmation.

| ICT start | Enqueue to first Zalo part (s) |
|---|---:|
| 20:28:27 | 20.790 |
| 20:29:17 | 28.613 |
| 20:30:06 (poll) | 26.544 |
| 20:30:47 | 35.657 |
| 20:31:32 | 17.426 |
| 20:32:01 | 51.844 |

These are consecutive actual requests, not a simultaneous multi-user test. All six missed the three-second target; the poll sample includes tool execution. Webhook acceptance is asynchronous; hosted task scheduling/inference remains outside the bridge control. A live test needs authorized members to initiate their own requests; measure enqueue/HTTP accepted/reply tool/first provider receipt, missed and duplicate responses. No synthetic identities should be injected into production.

## Remaining acceptance

- Verify next deployed revision and actual worker startup counts.
- Confirm native poll visible in Zalo with requested options, without creating duplicates.
- Measure real authorized concurrent participants and at least 20 real samples; p50/p95/max and failures.
- Verify hosted batching configuration directly if supported; no backend knob for hosted task dispatch.
- Same-actor ordering, broader follow-up context, group image, GIF, outgoing mention and scheduler remain separate unfinished work.
