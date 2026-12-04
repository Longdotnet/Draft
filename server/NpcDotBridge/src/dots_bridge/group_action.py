"""Request-bound native actions via the supervised loopback child."""
import re

import httpx


def local_group_action(port: int, key: str):
    if not 1 <= port <= 65535 or not re.fullmatch(r"[A-F0-9]{64}", key):
        raise ValueError("Invalid local action configuration")
    url = f"http://127.0.0.1:{port}/api/internal/zalo/npc-group-action"

    async def invoke(request_id, action, args):
        try:
            async with httpx.AsyncClient(timeout=55, follow_redirects=False, trust_env=False) as client:
                response = await client.post(url, headers={"x-npc-action-key": key},
                    json={"requestId": request_id, "action": action, "args": args})
                if response.status_code != 200:
                    # Never replay a mutation on a transport error. Preserve
                    # the HTTP status for diagnosis without logging payloads.
                    return {"status": "uncertain", "reason": f"action_http_{response.status_code}"}
                result = response.json()
                status = result.get("status")
                if status not in {"ok", "rejected", "uncertain", "inactive", "invalid", "forbidden", "unavailable", "conflict"}:
                    return {"status": "uncertain"}
                value = {"status": status}
                if isinstance(result.get("reason"), str):
                    value["reason"] = result["reason"][:100]
                if status == "ok":
                    if isinstance(result.get("receiptId"), str):
                        value["receipt_id"] = result["receiptId"]
                    if result.get("data") is not None:
                        value["data"] = result["data"]
                return value
        except (httpx.HTTPError, ValueError, AttributeError):
            return {"status": "uncertain", "reason": "action_transport_unavailable"}

    return invoke
