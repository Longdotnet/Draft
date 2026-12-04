# NPC P1.C — Conditional Member & Mention Intelligence

Baseline: dc52c46. The new request-bound MCP tools are list_group_sessions,
resolve_mention_targets (read-only), and send_conditional_mentions (native
receipt-bearing action). Existing named mentions, ACLs, group subscriptions,
P1.A and image tools are retained. C6 is not expanded.

For a request about today's participants, use the event's Vietnam local_date,
find the actual poll/option or roster/team, and select its verified IDs in
the backend. Poll selection supports union, intersection, nonvoters, option
subtraction, named exclusions and exclusion of the requester. Anonymous,
hidden or incomplete voter lists are not guessed. The old read_poll API
still returns counts without voter identities. Native sends re-resolve the
selection against the live directory and exclude the bot/departed members.
For the saved roster, the API verifies the same connected account and group,
and resolves team membership from assigned slots and player profiles.
No raw member ID is accepted from the model. Incomplete roster mapping,
ambiguous names, empty audiences and oversized messages return explicit
failure, rather than silently tagging everyone.

The new native tag is a separate durable mutation, so it can be composed
with requested media/reactions before a single final reply. A successful
or uncertain mutation is not replayed by the same request. Message size
remains bounded to 1,800 UTF-16 characters and at most 100 unique targets;
actual provider limits must be verified on Zalo. No new DB migration.

## Local results, 2026-12-04

- 1,000 deterministic poll audience fixtures: old name-based resolver given
  the correct names as an optimistic baseline 260/1,000; new poll ID set
  resolver 1,000/1,000; zero cases with extraneous targets; local CPU P95
  0.4934 ms. This is not an end-to-end model or network benchmark.
- TypeScript focused regression: 27/27; new benchmark + new tests 7/7;
  final TypeScript typecheck PASS.
- .NET group action tests: 7/7 (includes same-group roster/date/team
  selection and receipt retry). Local .NET 10 runtime with Major roll-forward.
- Python focused regression: 116/116 on final run. Earlier transient
  SQLite storage_error in multigroup activation test; standalone rerun
  and final suite passed. Baseline standalone also passed.

Run from server/ZaloBridge:
```
npm exec --no -- tsx --test test/npcConditionalMentionBenchmark.test.ts test/npcConditionalMention.test.ts
npm exec --no -- tsc -p tsconfig.json --noEmit
```

## Live acceptance

Use a designated authorized test group with a known, visible poll, including
overlapping Saturday/Sunday voters. First request a read-only preview; compare
the exact expected audience to the actual tool result, then explicitly ask
to send a single test reminder. Check native mention spans in the delivered
Zalo message, provider receipt, exclusions, duplicates and elapsed ingress
to delivery. For cross-tool requests, additionally verify the actual image
or reaction receipt; do not count a queued reply as delivery. A poll with
hidden/incomplete results must not trigger a guessed send. Do not flood the
live group with the 1,000 fixture cases. Test roster only where a real
session/team mapping exists. The model's date/poll interpretation and native
Zalo delivery require live evidence; local PASS is not that evidence.

Unimplemented scope includes new durable alias/member memory and additional
social-intelligence evaluation, payment/attendance data joins, and automatic
multi-message batches for audiences that exceed provider message limits.
