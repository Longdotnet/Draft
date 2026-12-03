"""Request-bound action transport. Only the embedded host supplies the key."""
import re

import httpx


def local_poll_action(port: int, key: str):
    if not 1 <= port <= 65535 or not re.fullmatch(r"[A-F0-9]{64}", key):
        raise ValueError("Invalid local action configuration")
    url = f"http://127.0.0.1:{port}/api/internal/zalo/npc-create-poll"

    async def invoke(request_id, question, options, allow_multi_choices):
        try:
            async with httpx.AsyncClient(timeout=28, follow_redirects=False, trust_env=False) as client:
                response = await client.post(url, headers={"x-npc-action-key":key},
                    json={"requestId":request_id, "question":question, "options":options,
                          "allowMultiChoices":allow_multi_choices})
                if response.status_code != 200:
                    return {"status":"uncertain"}
                value = response.json()
                status = value.get("status")
                poll_id = value.get("pollId")
                if status == "created" and isinstance(poll_id, str) and re.fullmatch(r"[1-9]\d{0,30}",poll_id):
                    return {"status":"created","poll_id":poll_id}
                if status in {"inactive","invalid","forbidden","unavailable","rejected","conflict"}:
                    reason = value.get("reason")
                    if status == "rejected" and reason in {"deadline_expired","group_info_unavailable",
                            "membership_directory_unavailable","actor_membership_unverified",
                            "request_no_longer_authorized","provider_rejected"}:
                        return {"status":status,"reason":reason}
                    return {"status":status}
        except (httpx.HTTPError, ValueError, AttributeError):
            pass
        return {"status":"uncertain"}

    return invoke
