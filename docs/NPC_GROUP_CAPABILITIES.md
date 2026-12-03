# NPC Group — native Zalo capability expansion

Architecture: reuse current Strict Dot single agent and group-only subscription. The model gets named, request-bound tools, not raw SDK access or arbitrary account/group/UID parameters. Existing Draft legacy flows remain unchanged.

## Implemented in this revision

| Action | MCP interface | Provider behavior |
|---|---|---|
| Tag member(s) | `reply_with_mentions(request_id, names, text)` | Resolve current member directory by full name/alias or unique name token; native `sendMessage` mention spans (UTF-16). |
| Tag requester | `names=["@self"]` | Authenticated original actor UID. |
| Tag all | `names=["@all"]` | Native UID `-1`, current NPC super_admin/admin only, explicit request. |
| Read incoming group photo | `get_message(request_id)` | Original explicitly addressed Zalo photo, native MCP image content. Signed CDN URL removed from event/tool metadata. |
| Send image/GIF | `reply_with_image` | PNG/JPEG/WebP/GIF (GIF group-only), real SDK attachment; original GIF bytes and dimensions preserved for SDK GIF endpoint. |

Mention and image/GIF tools are final replies, not additional free-form sends. One final reply per request, no duplicate or unknown-outcome replay. Current ACL/grant version and job destination are checked in Draft before send. The internal Zalo bridge rechecks actor membership and listener identity and enforces the request deadline. No raw model UID or arbitrary group destination. Unknown/ambiguous/incomplete directory results in explanatory text, not a guessed tag. Only explicit targeted photos (caption addressed to NPC, native mention or reply to bot) enter group AI; ordinary photos in the room are not ingested.

Media uses the existing bounded validated image reader: direct allowlisted HTTPS URL (no redirects, 5 MiB maximum, validated MIME/dimensions), or base64 (180000 bytes maximum). Group GIF additionally allows media.giphy.com, media0–4.giphy.com and media.tenor.com. Incoming image inspection supports PNG/JPEG/WebP; no incoming GIF/video analysis promised. Never use article URLs or invented image data. `queued_for_zalo_delivery` is not a provider receipt. Final send must carry a non-mock message/attachment ID. Trace `zalo_mention_delivered`, `zalo_mention_rejected`, `zalo_image_delivered` or `zalo_image_fallback_or_unverified`. If provider returns no matching receipt, send outcome stays uncertain; no automatic replay.

## Acceptance

Local TS tests check name ambiguity, @all permissions, exact UID/UTF-16 spans, attachment bytes, missing provider receipt, scoped incoming photo and prior private-path regression. Python tests check MCP catalog, image content and role/idempotency fences. C# tests run the actual durable relay against synthetic provider responses, original scope and current role. No unsolicited Zalo tests performed.

After both services are live on the new revision, test in the bound group with an authorized actor: ask NPC to tag one actual existing member with a harmless message; verify native highlight and notification. Ask for an image and a GIF; verify rendered native attachments, not just links. Attach a photo with a caption addressed to NPC; verify actual pixel interpretation. For tag-all, only test if explicitly wanted by the group admin and appropriate for participants. Inspect corresponding receipt logs. Do not replay old requests. If the hosted Dot caches the old tool list, refresh the existing connector's tool list without re-subscribing or creating another Dot.

## Remaining capabilities (SDK inventory, not enabled for NPC yet)

Priority 1: native quote/reply, reactions (requires original provider msgId/cliMsgId), full multi-turn context, voice/video/file sending with validated media, native reminder with durable action receipt, list/read/vote/close polls (role-specific), bounded group directory and discussion summaries. Priority 2: group notes, requested scheduled actions, membership management with role/confirmation, undo own message with verified original receipt. Account-level/profile/friend/contact operations, group destruction/owner transfer and other destructive operations are not blanket-enabled; require explicit scope and confirmation. Existing legacy implementations can be reused only through deterministic, request-bound authorization. Do not expose raw SDK method invocation. One agent with multiple narrowly scoped tools remains the architecture.

Actual multi-user hosted Dot latency is still not established at <=3 seconds. Rich actions may add provider lookup/upload time; do not present local tests as production acceptance.
