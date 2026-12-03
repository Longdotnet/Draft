# NPC Dot integration — gated rollout

Base revision: 8b8eb27. The application relay uses the existing dots-bridge HTTP
contract, tested with the owner's actual Dot in the local POC. This is not a
replacement implementation of the MCP/OAuth server. The upstream MIT implementation
is vendored in server/NpcDotBridge, and the Draft container supervises the loopback
Python host. The new route is disabled unless configured on both Draft and Zalo Bridge.

## Behavior and isolation

- Private: only the configured provider account and owner UID, with a matching
  direct thread; ordinary text is accepted. Never forward a stranger's DM.
- Group: explicitly enable only an approved tracked group. Only `/dot <question>`
  is routed. Ordinary messages and volleyball commands use the existing pipeline.
  Members should be informed that the explicit command sends their question to AI.
- Group requires a separately provisioned group-only Dot, with no personal
  memory or connected private data/tools. A different channel alone is not a
  security boundary. The relay rejects shared URL, key or subscription ID.
  This is a configuration guard, not independent proof of Dot isolation.
- The application queue stores encrypted text and reply until terminal state,
  deduplicates using a scoped provider message identity, uses durable leases,
  retries submit/poll with backoff, validates subscription/channel/request identity,
  splits long final text, and sends only to the stored original thread.
  Unknown provider send outcomes are marked uncertain, not blindly retried.
- Does not forward ambient history, group private context, proactive pushes or
  arbitrary Zalo actions. Personal mode handles text, bounded progress updates
  and final replies. Existing deterministic volleyball mutations stay in the
  existing bot.

## Personal link previews, incoming photos and image replies

- Private owner messages accept `webchat` / `chat.link` SDK objects with a valid
  HTTP(S) `href`, retaining the URL, title and description. Other attachments
  and group preview objects remain excluded, except private owner `chat.photo`.
- A private owner photo keeps the caption and the original Zalo CDN URL in
  the encrypted relay job. The event tells the Dot to call `get_message` with
  the request ID. That existing read tool returns the original caption plus
  native MCP image content (PNG/JPEG/WebP, maximum 5 MiB). No OCR-only proxy
  or base64 text prompt is used. The CDN link is omitted from the event and
  the tool result; only approved Zalo photo origins are fetched, without
  redirects or cookies. If the CDN link is unsupported, unavailable or expired,
  the Dot is instructed to report that it cannot read the image rather than
  invent its contents. Group photos and arbitrary attachments remain excluded.
- Prefer the MCP `reply_with_image` tool for a private Zalo request. Supply the
  request_id, caption and either a direct image_url or image_base64 with
  content_type, plus optional research text. It is the final reply, so do not
  subsequently call reply_to_app. A queued response is not a Zalo receipt.
  The private request event advertises the capability even for older tool lists.
  Refresh the connector's tool list if the new tool is not visible.
- In a final `reply_to_app` text (legacy clients), put each image on its own Markdown line, e.g.
  `![Caption](https://upload.wikimedia.org/path/image.png)`. The private relay
  sends an actual Zalo attachment, keeping other reply text and per-part delivery
  receipts. Up to three images, PNG/JPEG/WebP, 5 MiB each from the exact public
  hosts upload.wikimedia.org, images.unsplash.com, i.imgur.com and
  raw.githubusercontent.com, cdn.openai.com, and the OpenAI Contentful space
  images.ctfassets.net/kftzwdyauwt9/. Downloads reject redirects and validate byte size
  and media type. Unsupported or unreachable images fall back to a text link.
- Small inline images can use `![Caption](data:image/png;base64,...)` (also JPEG
  or WebP); the existing 64,000 character reply limit applies, with at most
  62,000 base64 characters for legacy text. The explicit tool accepts up to
  240,000 base64 characters (180,000 decoded bytes). No private/sandbox URL or arbitrary host is fetched.
  Inline failures produce an explanatory text rather than exposing base64.
- Group, progress, existing OAuth scopes and original MCP arguments remain unchanged. A provider send
  with unknown outcome is still fenced as uncertain rather than retried.
  Log stages `zalo_image_delivered` and `zalo_image_fallback_or_unverified`
  distinguish real photo receipts from text fallback.

## Performance V2

The original Python delivery worker already sets its wake event on submit.
Draft now signals its own worker after durable enqueue, drains due work without
the old one-second delay, and checks for a reply immediately after submitting.
One authenticated loopback long-poll observes a coalesced change cursor
after committed progress/reply/cancel operations. It advances only unleased,
non-error-backoff personal waiting jobs. No public notification endpoint is
exposed. The original timed polling remains a restart/error fallback.

Private pending requests receive one acknowledgement and up to five progress
updates. Auxiliary notices are claimed in the additive NpcDotNotices table
before transport; an uncertain notice is not replayed, while the final
reply uses its original durable lease/send protocol. Notices are best effort
and have a five-second deadline. Fast replies can skip acknowledgements.
No group notices are enabled by this change.

Optional Render Draft settings (defaults true):

```text
NpcDot__PerformanceV2=true
NpcDot__ProgressEnabled=true
```

Set PerformanceV2=false to restore the original polling and disable notices;
set ProgressEnabled=false to retain wake-up without auxiliary messages.
The new table is created idempotently; no existing jobs, OAuth grants or
subscriptions are modified. Logs tagged "NPC latency" carry job/request IDs,
stage and UTC milliseconds, not message bodies or credentials. Stages include
enqueued, submitted, event_accepted, reply_committed, reply_observed,
ack_delivered, progress_delivered, zalo_part_delivered, and done.
event_accepted measures webhook acceptance, not the start of model reasoning.
OpenAI scheduling/reasoning latency remains outside the relay's control.

## Configuration (do not commit values)

Draft API environment:

```text
NpcDot__Enabled=false
NpcDot__HostEnabled=false
NPC_DOT_PUBLIC_ORIGIN=https://draft-ac05.onrender.com
NPC_DOT_REDIRECT_URI=<exact callback from the production connector>
NPC_DOT_OWNER_KEY=<new private consent key>
NPC_DOT_API_KEY=<new private application key>
NPC_DOT_STORAGE_KEY=<Fernet key; keep stable across redeploys>
NPC_DOT_POSTGRES_DSN=<Render internal PostgreSQL URL>
NpcDot__AccountId=<connected NPC account UID>
NpcDot__OwnerId=<owner Zalo UID>
NpcDot__Personal__BaseUrl=http://127.0.0.1:8765
NpcDot__Personal__ApiKey=<secret>
NpcDot__Personal__SubscriptionId=<verified subscription>
NpcDot__GroupEnabled=false
NpcDot__DynamicAccess=true
NpcDot__StrictGroup=true
NpcDot__GroupIds=<legacy static mode only>
NpcDot__Group__BaseUrl=<independent group-only bridge URL>
NpcDot__Group__ApiKey=<independent secret>
NpcDot__Group__SubscriptionId=<independent subscription>
```

Zalo Bridge environment:

```text
NPC_DOT_ENABLED=false
NPC_DOT_ACCOUNT_ID=<same account UID>
NPC_DOT_OWNER_ID=<same owner UID>
NPC_DOT_GROUP_ENABLED=false
NPC_DOT_DYNAMIC_ACCESS=true
NPC_DOT_STRICT_GROUP=true
NPC_DOT_GROUP_IDS=<legacy static mode only>
```

Keep the existing webhook and bridge internal keys. Do not put any OAuth key
or callback signing secret into the group or repository. Use the existing
credential encryption key, stable across restarts. Table NpcDotJobs is created
idempotently on first enabled use. Terminal jobs are pruned after seven days.
Disable the two ingress flags and HostEnabled for rollback. No production
schema change is applied until the relevant feature is enabled.

The personal cloud host uses a transactionally encrypted SQLite image inside
PostgreSQL table npc_dot_bridge_state, with a per-namespace advisory lock.
The low-volume pilot is bounded to an 8 MiB plaintext image; prune terminal
messages/receipts after seven days and compact hourly. It is not a scalable
relational port. Real memory/latency under Render's 512 MB limit must be measured
before enabling group traffic. The application-side NpcDotJobs table is relational.

When HostEnabled is configured, test:
`GET /health/npc-dot`, `GET /.well-known/oauth-authorization-server`, and
`GET /npc-dot/app/subscriptions` (application bearer key required). The public
MCP endpoint is `https://draft-ac05.onrender.com/mcp`. The app API supports
`POST /npc-dot/app/messages` and `GET /npc-dot/app/messages/<request_id>`,
with separate bearer authentication. Never expose the app key in chat/logs.
Register a new production connector and use its exact callback before OAuth
consent; the original temporary tunnel registration is not portable.

## Validation / rollout gates

1. Build and run targeted tests in the isolated branch. Local PostgreSQL
   tests validate persistence; real Render/Zalo transport still requires testing.
2. Deploy with all feature flags off first, verify both health revisions and
   listener recovery. Configure the host only with private environment values.
3. Reconnect OAuth and subscribe on the production origin. Server may grant
   indefinite subscription only when the client explicitly requests ttlMs:null;
   otherwise honor the finite lifetime and OpenAI renewal. Current Dot interface
   reported that it cannot pass ttlMs. Do not modify its active lease manually.
4. Enable personal mode only after staging verifies real owner DM, invalid
   sender rejection, duplicate, restart, revoked access, and confirmed reply.
5. Enable group only after isolated group-only Dot and consent/allowlist checks,
   group delivery and ordinary volleyball regression checks pass. Verify no
   private memory or permissions are reachable from group input.
6. Verify operating without laptop and on host restarts. Existing 8-minute
   bridge keep-alive and 15-minute recovery workflow are unchanged. Render
   quota, availability and ChatGPT limits still apply.

The current branch is a development integration, not a production-ready
always-on deployment. The POC is under C:\Project\dots-bridge-poc; it retains
its actual subscription and uses its existing temporary HTTPS tunnel.
## Dynamic group access pilot

**Current production direction:** replace the existing personal AI role with
embedded Group-only mode, without creating a second service. See the current
deployment decision in NPC_GROUP_AGENT_DESIGN.md. With HostEnabled=true,
GroupOnly defaults to true; explicit false retains the earlier legacy mode.
The existing /mcp URL is unchanged. OAuth must reconnect to fresh group state
and subscribe to npc-group after the owner reviews/removes private Dot context
and apps. Personal messages no longer reach an AI. The old separate group
environment instructions above apply only to the legacy two-runtime design.

- The configured owner UID is the only Super Admin. Native Zalo mentions identify
  recipients of group commands such as `NPC ơi, cấp quyền cho @Pin`,
  `NPC ơi, cấp quyền admin cho @Pin` and `NPC ơi, thu hồi quyền @Pin`.
  Multiple mentions are supported. The owner may ask `NPC ơi, ai đang có quyền?`.
  No model inference or displayed name authorizes grant mutations.
- `/npc ping` verifies the live UID grant and replies in the originating group.
  The local pilot is enabled by default in dynamic mode and does not invoke a Dot.
  Disable with `NpcDot__GroupPilotEnabled=false` and `NPC_DOT_GROUP_PILOT_ENABLED=false`.
  Full AI group routing still requires the independent group Dot configuration.
- Strict group mode now captures explicit NPC/Bott requests even when Group Dot
  is not configured. Authorized actors receive a deterministic unavailable
  notice; rejected requests never fall through to the legacy AI. Native @Bott,
  reply to bot, NPC ơi, Bott ơi, /npc and /dot are supported. Ordinary messages
  remain outside this NPC lane. No bare follow-up lease is implemented yet.
- See [NPC_GROUP_AGENT_DESIGN.md](NPC_GROUP_AGENT_DESIGN.md) for the isolated
  group runtime, subscription prerequisites, benchmark and rollout gates.
- Grants persist in the application database. Each grant version fences queued
  responses; revocation and re-grant do not reactivate older jobs.
- A final Dot response may contain one standalone `[sticker:cheer]` marker (also
  laugh, love, wow, sad, sorry, facepalm, good_job, bye). The relay sends a native
  sticker as a separate fenced part to the original private or group chat.
- The Dot is encouraged to choose a sticker proactively for casual conversation,
  without waiting for a request. If no marker is present, the relay can infer a
  sticker from strong casual cues in a short reply. The automatic fallback
  defaults to a 30-second per-chat in-process cooldown and a 100% chance for
  eligible replies. Configure `NpcDot__AutoStickerEnabled`,
  `NpcDot__AutoStickerCooldownSeconds`, and `NpcDot__AutoStickerChancePercent`.
  The explicit `[sticker:none]` choice suppresses fallback and is not sent as text.
  The selected sticker is persisted in the reply plan before delivery, so a
  restart does not change the send parts. Operational and sensitive replies
  should remain plain text. Animated GIF delivery is not part of this feature.
