# NPC group native poll

The existing embedded Group-only Dot exposes `create_poll` through MCP.
It creates one real Zalo poll via the installed zca-js `createPoll` API,
not a text imitation of a poll. Existing read-poll and Draft workflows are
unchanged. No new service, AI provider, OAuth client, or subscription.

## Contract and safety

- Tool arguments: request_id, question, options (2–10 unique strings),
  allow_multi_choices (default false). Title max 200 chars, options max
  100 chars, normalized NFC; reject controls/empty/duplicate choices.
- Model must use the current explicitly requested poll action, not a
  capability question. Ask about ambiguous details (e.g. 9h30 versus 21h30).
- Backend looks up the original active group job, rechecks its UID ACL and
  grant version, connected account, waiting state and deadline. Only
  super_admin/admin can create a poll. The model supplies no destination
  group, account or actor ID. Sidecar → Draft uses a per-process secret
  and loopback-only endpoint; Draft → Zalo uses the existing internal key.
- Zalo bridge checks current group membership with the listener API and
  applies the existing provider traffic governor. The actual mutation
  checks the deadline and listener identity after waiting for that governor.
- One creation reservation per job, committed before the external mutation.
  Repeated identical arguments return the stored receipt. Different
  arguments conflict. Uncertain provider outcomes or crash after reservation
  are never retried automatically. Receipts are retained with the job.
- Success requires a non-mock provider poll_id. The Dot follows with
  reply_to_app; it must not announce success for a missing/uncertain receipt.
- Defaults: no expiry, non-anonymous, visible results, no additional options,
  no pin; multi-choice only when requested.

## Production acceptance

Both Draft API and Zalo bridge must run the new revision. Existing
`/health/npc-dot` reports `nativePollTool:true` if the sidecar has the
action transport registered. This reports tool availability, not provider
success. If the Dot still has a cached tool catalog, refresh the existing
connector's tool list; keep the current npc-group subscription.

Send an explicit new request from the intended group and verify the actual
native poll and receipt. Example (uses a clarified 21h30 end time and
explicit multi-choice; do not send automatically):

> NPC ơi, tạo một bình chọn Zalo tên Vote sân tuần này, gồm T2 18h30–21h30,
> T4 18h30–21h30, T6 18h30–21h30. Cho phép chọn nhiều phương án.

Rollback switch: NpcDot__PollEnabled=false (restart host); keeps strict
group chat, existing UID ACL, OAuth and subscription.

No live poll has been created by the implementation tests. Unit and
integration tests use a mock provider and must not be represented as a
production Zalo receipt.
