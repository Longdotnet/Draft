# NPC group follow-up pilot

Strict Dot remains the only AI runtime. The existing MCP origin, OAuth
identity, group binding and subscription are unchanged.

An acknowledged provider reply opens a bounded follow-up lease for the
same account, group and sender, default 180 seconds (30–600 configurable).
The lease is stored in Draft with the existing ACL route fingerprint.
Unsuccessful jobs, local ping/admin responses and uncertain provider sends
do not open a lease. Older creation timestamps cannot overwrite newer ones.
If two jobs were created in the same second, the first recorded lease wins.
The lease is an addressing aid, not a mutation authorization.

The initial rollout recognizes explicit follow-up cues such as "làm lại",
"thử lại", "giải thích thêm" and "tiếp tục" without a new tag. It does not
forward every unaddressed group message. Quotes of other members and native
mentions of other members are excluded from implicit continuation.
Rejected continuation candidates still allow the existing business route.
The Python bridge verifies the previous request belongs to the same
subscription, group and actor and was recently replied to, and attaches
only that previous turn (3,000 characters each for request/reply).
This is one-turn context, not arbitrary group history. The Dot is instructed
not to repeat a successful or uncertain mutation. Actual action permissions
and receipts remain checked by the backend.

Group event metadata now carries short capability facts instead of repeated
long instructions. No hosted Dot scheduling/batching configuration was
changed. The connector exposes create_poll but the saved Dot task's tool
catalog must also contain and permit it. This release is not a demonstrated
three-second end-to-end latency fix, and does not serialize all replies.

Rollback continuation using NpcDot__ConversationEnabled=false. The bridge
will reject implicit continuation candidates and preserve the existing
explicit NPC and Draft business paths. No new service or AI provider.

Acceptance after both services are live: send a specific NPC request, wait
for its delivered reply, then send "giải thích thêm" or "làm lại coi đc k"
within the lease. Verify the same actor's previous turn is available.
Do not automatically send live polls or group messages for regression tests.
