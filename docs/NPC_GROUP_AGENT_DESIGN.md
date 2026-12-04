# NPC Group Agent — Dot-First / Strict Dot

## Current deployment decision: convert the existing Dot in place

The owner chose to replace the personal AI role with group-only service.
No new Render service, public origin or connector registration is required.
The existing Draft host starts profile `group-inplace` at loopback port 8765
by default when NpcDot:HostEnabled is true. The existing environment
credentials and OAuth client/callback are reused inside that host, but the
OAuth records, messages and subscriptions are initialized in a fresh
`npc-group-inplace-v1` PostgreSQL state namespace. Old personal state is
retained offline, not copied or exposed through the converted connector.
Public /npc-dot/app/* routes are closed in this mode. Private owner DMs
are handled locally for permissions and a group-only notice; no private AI.

Before reconnecting the existing Dot, the owner must review its private
conversation context/memory and disconnect personal apps or tools that
must not be exposed to group participants. Backend namespace isolation
does not remove ChatGPT-side history or guarantee model-memory isolation.
Reconnect OAuth on the same /mcp endpoint; old tokens belong to the old
state and are not migrated. Subscribe to app.message.created with
channel npc-group. The relay uses the sole active group subscription
automatically; zero or multiple matching subscriptions fail closed.
No manual subscription ID, Group BaseUrl, new service or GroupEnabled
flag is required in embedded GroupOnly mode. Group ACL and Strict mode
are mandatory in that mode. /health/npc-dot reports profile, groupReady
and activeGroupSubscriptions without exposing IDs or keys. The first
authorized owner turn in the intended group binds the group scope.
Subscription readiness is not proof of live Dot response or Zalo receipt.

Rollback of the conversion requires explicit NpcDot__GroupOnly=false and
redeployment of both coordinated routing and host profile; do not restore
personal delivery while the group-only Dot is still subscribed or has
group context. Old personal state is preserved for a separately reviewed
rollback, not automatically deleted. Standalone group runtime instructions
below describe the optional older deployment alternative, not the current
production plan.

## Architecture and ownership

One message, one owner, one final response. The NPC reasoning path uses the
ChatGPT Dot only. Draft and Zalo Bridge authenticate the source, validate UID
grants, deduplicate requests, execute deterministic permissions and validate
provider receipts. Legacy AI gateways stay in the repository for unrelated
Draft workloads; an accepted or rejected strict NPC group candidate never
falls through to them.

Explicit group calls: native @Bott, reply to the bot, NPC ơi, Bott ơi, /npc
and /dot. Ordinary text is not forwarded to the Dot. Bare follow-up leases,
ambient classification and legacy conversation ownership are not implemented.
Native mentions of this same bot now belong to NPC in strict mode; existing
direct bot commands need migration before broad rollout.

## Identity

The configured Zalo owner UID is the only Super Admin. Other UID grants are
account-scoped and persisted; grant version fences queued work. Only provider
native mention metadata may select group grant targets. The authenticated
bridge sets a trusted admin-command flag; raw canonical commands in group text
cannot mutate ACL. Owner/bot/@all/overlapping spans are not grant targets.

Examples: NPC ơi, cấp quyền cho @Pin; NPC ơi, cấp quyền admin cho @Pin;
NPC ơi, thu hồi quyền @Pin; NPC ơi, ai đang có quyền?; /npc ping (diagnostic).
The role matrix below is the planned action policy, not an implemented tool
catalog.

| Capability | Super Admin | Admin | Member | Guest |
|---|---|---|---|---|
| Group chat/research | yes | yes | yes | no |
| Read authorized group information | yes | yes | yes | no |
| Poll/mention/reminder/schedule | yes | yes | no | no |
| Grant/revoke | yes | no | no | no |

## Isolation

The existing personal sidecar remains unchanged in purpose and origin.
Deploy the group profile as a separate service, with its own OAuth client,
owner and application keys, storage key and PostgreSQL state namespace.
Group-only profile accepts only npc-group events from the authenticated Draft
app API; it rejects private channel input and unbound pushes. Group identity
and actor identity are opaque framed hashes. P0 multi-group: a real authorized
Super Admin turn with an active subscription activates its group durably;
previously activated groups remain available across restarts. An Admin or Member
cannot activate a new group. Existing account-wide UID grants still apply, but
only in activated groups, and the legacy binding is retained for rollback.
Each event, continuation, native action, schedule and reply uses its originating
request and group, not a model-selected destination. Cross-group continuation
and cancellation are rejected. One group-only subscription remains in use.
The bridge isolates application data; it cannot enforce separate hosted Dot
model memory per group. The Dot must not use personal memory/connectors or reuse
other groups' context. Do not treat this as a platform-level memory guarantee.

## Failure and delivery

Strict group calls are consumed before the legacy gateway even if rejected.
For an authorized call with missing group configuration, a deterministic
backend notice explains that Group Dot is not connected. Remote 401/403/404/
409/422 responses and group deadline expiry generate a failure notice, not AI
fallback. The default deadline is 180 seconds; polling/retries are bounded by
it, and responses observed after it are ignored. Network/send uncertainty
is not a reason to replay a provider side effect. Only a non-mock provider
receipt counts as delivery. A final failure notice is not a successful AI turn.

## Standalone group runtime setup (not provisioned by this source change)

Deploy server/NpcDotBridge/Dockerfile.group with Docker context
server/NpcDotBridge, or use a native Python service rooted at that directory
with build command `pip install -c constraints.txt .` and start command
`python -m dots_bridge.cloud_host`. Use a distinct HTTPS origin and a private
database credential via Render secret configuration, not Git or chat.

Group service environment:

```text
NPC_DOT_PROFILE=group
NPC_GROUP_DOT_PUBLIC_ORIGIN=<distinct HTTPS service origin>
NPC_GROUP_DOT_REDIRECT_URI=<exact registered group connector callback>
NPC_GROUP_DOT_OWNER_KEY=<new independent consent key>
NPC_GROUP_DOT_API_KEY=<new independent app bearer key>
NPC_GROUP_DOT_STORAGE_KEY=<new stable Fernet key>
NPC_GROUP_DOT_POSTGRES_DSN=<authorized private database connection>
```

Do not clone the personal service's secrets. The runtime uses namespace
npc-group-v1; it is a low-volume encrypted state image, not a high-throughput
relational event store. Free-tier resource/DB limits and Docker build need
live verification. Keep the existing personal deployment and subscriptions.

Register a separate connector at the new origin's /mcp and connect a dedicated
group-only Dot without personal apps or memory. Authorize OAuth with the exact
callback. Ask the owner to subscribe to app.message.created with channel
npc-group. Verify the actual subscription through the authenticated
/api/subscriptions endpoint; never fabricate an ID.

Draft environment (do not enable full group AI until this is verified):

```text
NpcDot__DynamicAccess=true
NpcDot__StrictGroup=true
NpcDot__GroupEnabled=false
NpcDot__Group__BaseUrl=<distinct group bridge origin>
NpcDot__Group__ApiKey=<group app bearer key>
NpcDot__Group__SubscriptionId=<verified group subscription>
NpcDot__GroupDeadlineSeconds=180
```

Zalo Bridge:

```text
NPC_DOT_DYNAMIC_ACCESS=true
NPC_DOT_STRICT_GROUP=true
NPC_DOT_GROUP_ENABLED=false
```

Keep strict flags synchronized. Once OAuth/subscription/readiness and isolation
are verified, enable both GroupEnabled flags. The first Super Admin invocation
must be in the intended group. Test @Bott alo, reply to bot, native ACL grant/
revoke, duplicate delivery, failure/timeout and private regression. Capture
the actual revision and Zalo receipt, not just HTTP health or mock success.

## Remaining rollout gates

1. Verify actual independent group-only service, OAuth connection and active
   subscription, including Dot memory/connector isolation.
2. Verify group conversation and native sticker in the real provider. The
   current group-only bridge supports request-bound text/sticker only.
3. Add scoped, receipt-based conversation leases with expiry and bounded
   context; do not intercept ordinary group chat or use legacy AI classifiers.
4. Add request-bound poll, member directory, mention, group image and schedule
   actions. Validate role, membership, grant version and active deadline at
   execution. Use durable action/occurrence receipts and existing provider
   traffic governor/scheduler. Revocation must stop pending schedules.
5. Integrate group photo and GIF transport only after safe media validation
   and actual provider receipt. No unsupported media claims.
6. Benchmark PostgreSQL/Render and real end-to-end latency before broad rollout.

## Local benchmark

Run from server/ZaloBridge:

```powershell
& .\node_modules\.bin\tsx.cmd test/npcDotRouting.benchmark.ts
```

12 synthetic cases, 50 warm-up batches, 1000 paired measured batches, 1200
messages per batch per mode. This compares the current legacy configuration
and strict configuration, not end-to-end latency or independent old commits.

| Mode | Cases routed | Mean (microseconds/message) | p50 | p95 | p99 |
|---|---:|---:|---:|---:|---:|
| Legacy config | 3/12 | 1.351 | 1.246 | 2.098 | 2.932 |
| Strict config | 10/12 | 1.589 | 1.454 | 2.283 | 3.350 |

Latest completed SQLite ACL run before deadline-test extension (1000 paired
samples): static mean 0.0395 ms, p95 0.0559 ms; dynamic mean 0.6451 ms,
p95 0.9806 ms. The dynamic grant lookup has a measurable cost; no speedup claim.

## Rollback

Keep current keys and persisted grants. Do not turn off strict mode merely
to make NPC requests reach legacy AI. Disable full group route first if
the isolated subscription is unhealthy. If the group pilot itself must be
disabled, coordinate ingress and backend flags and review legacy behavior.
Use the prior reviewed Git revision and existing Render rollback mechanism
if deployment regresses unrelated workloads. Do not delete the state or
grant tables to roll back.
