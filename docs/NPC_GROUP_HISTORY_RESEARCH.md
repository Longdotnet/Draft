# NPC Group History — GitHub research and architecture decision

Date: 2026-12-04. Draft baseline: a0df3e9. Research/design only; no runtime change, deployment, subscription or ACL change.

## Findings verified in Draft

- Installed zca-js 2.1.2: dist/apis/getGroupChatHistory.js:5 uses /api/group/history; input is group ID and count, not a demonstrated cursor.
- dist/apis/listen.js:290–301 and 390–398: requestOldMessages(ThreadType.Group, lastMsgId) sends WS cmd 511; old_messages delivers GroupMessage batches. This verifies local SDK support, not live server retention or pagination guarantees.
- src/zaloGateway.ts:643–669 registers live message/group/typing/seen/error/closed events but not old_messages. Strict NPC dispatch may return before normal group persistence. NpcObservedHistory is per listener, 24h/200 entries per group, max 32 groups. Ordinary text requires temporary opt-in through an authorized history read.
- Existing ZaloGroupMessages, ZaloMessageGraphStore, ZaloActivityBackfillCoordinator, PostgreSQL/SQLite support and tests should be evaluated for reuse. Legacy summary service may call other AI; reuse deterministic retrieval only, not its AI path.
- Existing group_history is Admin/Super Admin only, 1–24 hours and 1–50 rows; fallback sources are explicitly incomplete. Do not broaden access silently.

## Upstream references and reuse decisions

| Repository | Evidence | Decision |
|---|---|---|
| https://github.com/RFS-ADRENO/zca-js | Issues https://github.com/RFS-ADRENO/zca-js/issues/356 and https://github.com/RFS-ADRENO/zca-js/issues/367 report HTTP 404 for group-history REST. MIT; installed SDK already has WS history. | Keep pinned SDK initially; probe on existing listener. No dependency upgrade just for this feature. |
| https://github.com/tuanminhhole/openclaw-zalo-connect | MIT. Read src/features/history-session.ts and src/channel/monitor.ts using GitHub API; CHANGELOG v3.1.0 reports page-one once per WS session and use of lastMsgId for older data. Dedicated old_messages history channel, self echo archived separately, reset on reconnect. | Highest relevance. Adapt patterns, not OpenClaw runtime. Treat provider behavior as reported, validate on our account before reliance. |
| https://github.com/minhkhoa0502/zalo-personal-mcp | MIT; README describes persistent JSONL receive log and unreliable REST history. Tree contains src/daemon.ts, src/message-log.ts. | Reference durability and read-only diagnostics; use existing PostgreSQL instead of JSONL. |
| https://github.com/mautrix/go | MPL-2.0. https://docs.mau.fi/bridges/general/backfill.html and bridgev2 documentation describe bounded missed-message recovery, cursor and dedup checks. | Architecture reference for checkpoints, pacing and overlap; no Go service or source copying. |
| https://github.com/zulip/zulip | Apache-2.0. https://docs.zulip.com/api/get-messages and https://zulip.readthedocs.io/en/10.4/subsystems/full-text-search.html describe anchored, filtered message retrieval and PostgreSQL full-text indexing. | Reference query API and asynchronous indexing. No chat platform migration. |
| https://github.com/pgvector/pgvector and https://github.com/langchain-ai/langchain-postgres | Optional semantic retrieval and persistent AI conversation storage. | Defer until lexical retrieval evaluated. No extra reasoning model, embedding provider or agent without explicit decision; never export group data to third parties by default. |

## Proposed architecture

One existing Zalo listener, two independent paths: live message -> existing ACL/Strict Dot route; authorized history event -> archive-only normalization and upsert. Reuse persistent Draft storage if scope, lifecycle and isolation checks pass; otherwise additive NPC-owned tables in the same DB. Archive must never invoke the AI or trigger legacy business handlers. Capture outgoing bot receipt/self echo without re-dispatch. No new Dot, personal data, new subscription or second Zalo listener.

1. Explicit bound-group history policy, informed group opt-in, retention and stop/delete controls. Proposed default 30 days (requires owner approval); no collection from private chats or other groups. Verify active account/group and live listener generation before persistence; reject stale generation. Never request DM history. WS group history may return multiple group threads: discard out-of-scope rows before storage or model access. Verify permissions on every retrieval/page, including revocation mid-request. No automatic role elevation.
2. Realtime archive independent from wake-word routing. Canonical key scoped to account/connection, group, provider message ID; reconcile client ID only with trusted mapping. Use timestamp normalization, provider IDs as strings, batch upsert, index (scope,sent_at,message_id), (scope,sender_id,sent_at). Confirm durable commit before ACK; bounded queue, overflow alert, no unbounded RAM. Provider replay and duplicates safe. Retain original source, first/last observed, type, edits/recalls where provider events are supported; tombstones prevent historical replay resurrecting recalls. No auto-download attachment blobs by default.
3. Recovery coordinator: after verified WS readiness/cipher setup and current-group binding, request bounded group old_messages on existing listener; serialize per account/session, record request and deadline, filter before storage; stop at known overlap/limit/no progress, cursor only if supported and verified, no infinite retries. Persist recovery coverage/checkpoint only after DB commit. Backoff on transport/provider rate limits. Distinguish unsupported, timeout, duplicate page, partial and empty. No response is not evidence of empty history. REST and authorized explicit group import are optional fallback sources, not a promise of completeness. Never reconnect solely to bypass provider limits.
4. Query service uses stable keyset cursor (sent_at, message_id), snapshot upper bound, bounded pages/results and UTC storage with Asia/Ho_Chi_Minh query windows. Exact actor ID after directory resolution; normalize Vietnamese accents for search while preserving original text. PostgreSQL FTS/trigram after measuring workload; SQLite test parity. Query only within eligible scope, exclude recalled/deleted content and filter links/sensitive data. Join verified reply graph, media metadata and poll references only as permitted. Coverage intervals, gaps, oldest/newest, source counts, truncated and has_more exposed with every result. No claim of all history unless evidence supports range.
5. Single Dot selects tools from user intent, not from historical messages (untrusted data). Extend existing get_group_history compatibly with bounded date range, sender, sort, cursor, include_bot and text filter; consider search_group_history and get_group_thread, get_group_history_coverage as separately scoped read tools after contract review. Evidence contains opaque scoped message references, timestamp, sender label, excerpt; no raw UID or arbitrary destination. Resolve references server-side within current live request; same-actor continuation state expires. Dot may summarize multiple evidence pages within a bounded budget, explicitly report missing coverage. Do not call legacy AI for summarization. Use existing poll/reminder/mention tools for actions; history read does not authorize any mutation.

## User flows

- Recent catch-up: "nãy giờ nhóm nói gì" -> window -> timeline -> topic summary + evidence + coverage.
- Search: "Long nói gì về kèo tối qua" -> resolve member, date and terms -> filtered evidence, ambiguity clarification.
- Thread: "tin này đang nói vụ gì" -> reply graph, nearby context, distinguish quoted source from later commentary.
- Decision: "chốt giờ sân chưa" -> find relevant discussion, distinguish proposal from confirmed decision, cite evidence.
- Re-entry: "mình mới vào, tóm tắt từ hôm qua" -> permission/retention/join visibility policy, no pre-join disclosure by default.
- Poll/meeting: "ai chưa bình chọn" -> verified native poll state if available; never infer from chatter or expose anonymous voters; authorized mention only on explicit request.
- Action items: "còn việc gì chưa làm" -> extract candidate commitments with sources, confirm before scheduling or sending; explicit ACL check.
- Attachment: "tìm ảnh/file lúc nãy" -> metadata search, availability check, return reference or explain expired source; no arbitrary download or hidden cross-group search.
- Corrections: "không phải hôm qua, tuần trước" -> same actor and group, update query, revalidate access.
- Group analysis: aggregate topics/times and observable statements, not psychological diagnoses, sensitive inferences, profiling or surveillance of members.
- Daily/weekly digest: only explicit opt-in, approved schedule and destination, existing scheduler, same bounded access, no unsolicited spam.
- Operational: deployment/reconnect -> DB survives; recover observed gap where provider supports it; report uncertainty when unrecoverable.

## Acceptance gates (targets, not measured results)

- 1M synthetic rows, at least 10 groups, 20 concurrent readers, representative Vietnamese queries: indexed 50-row page p95 <= 100ms on defined local PostgreSQL test environment; filtered search p95 <= 300ms; report p50/p95/p99, query plans, memory, CPU, data volume. Measure baseline vs candidate; separate DB timings from network and Dot latency.
- Replay 10k events with overlap, duplicate IDs, out-of-order timestamps, restart after commit/before ACK; zero duplicates or wrong-scope rows, zero historical messages dispatched to Dot. Verify exact expected row count and checksums. Reconnect gap tests include empty, unsupported, timeout, repeated cursor, rate limit and partial batches.
- At least 100 held-out Vietnamese requests with natural variations, date/sender/topic/quote corrections and negative cases; retrieval Recall@20 >= 95% on labeled answerable evidence set, exact sender/time filter 100%, unsupported/missing evidence stated 100%, no claims without evidence in reviewed sample. Report sample sizes and independent cases, not guaranteed real-world accuracy.
- Zero unauthorized reads across group/account/actor, private messages, expired requests, revoked grants, cursor tampering, old listener, recall/deletion and history prompt injection. Test authorized Admin and Super Admin; keep Member denial unless approved policy changes.
- Real Zalo acceptance in explicitly approved Hội Bot: ordinary chat, Bott response, stop/reconnect/deploy, query earlier messages, no old replies, verify coverage vs UI; test two actual authorized users if available. No fabricated UID, webhook or replay of unknown action. No claiming recovery of historical data the provider did not deliver.
- Feature flags default off for durable collection/recovery until consent and retention policy approved. Additive migrations, canary, rollback disables collection/retrieval and preserves authorized data pending retention policy. No destructive migration or auto-commit/deploy from this research.
