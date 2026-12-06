"""Exercise actual HTTP wire responses through FastMCP and the MCP SDK."""

from __future__ import annotations

from contextlib import asynccontextmanager
import base64
from typing import Any

import httpx
import pytest
from fastmcp.server.auth import StaticTokenVerifier

from dots_bridge.errors import BridgeError
from dots_bridge.mcp import PROTOCOL_VERSION, create_mcp


class Backend:
    owner_user_id = "alice"

    def __init__(self):
        self.calls = []
        self.pushes = {}

    async def list_events(self):
        return [{"name": "app.message.created", "delivery": ["webhook"]}]

    async def subscribe(self, params, owner):
        self.calls.append(("subscribe", params, owner))
        if params["name"] != "app.message.created":
            raise BridgeError("event_not_found", "Unknown event.")
        return {"id": "sub_test", "refreshBefore": None, "cursor": None, "truncated": False}

    async def unsubscribe(self, params, owner):
        self.calls.append(("unsubscribe", params, owner))
        return {}

    async def get_message(self, request_id):
        return {"request_id": request_id, "text": "Hello", "metadata": {"source": "test"}}

    async def reply_to_app(self, request_id, text, *, conversation_state=None):
        self.calls.append(("reply", request_id, text) if conversation_state is None else
                          ("reply_state", request_id, text, conversation_state.model_dump()))
        if request_id == "missing":
            raise BridgeError("message_not_found", "Unknown request.", 404)
        return {"request_id": request_id, "text": text}

    async def reply_with_image(self, request_id, caption, **kwargs):
        self.calls.append(("image", request_id, caption, kwargs))
        return {"request_id": request_id, "status": "queued_for_zalo_delivery"}

    async def reply_with_mentions(self, request_id, names, text):
        self.calls.append(("mentions", request_id, names, text))
        return {"request_id": request_id, "status": "queued_for_zalo_delivery"}

    async def inspect_image_candidate(self, request_id, image_url):
        self.calls.append(("inspect",request_id,image_url))
        return base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a1X0AAAAASUVORK5CYII="),"image/png"

    async def search_images(self, request_id, query, limit):
        self.calls.append(("search_images",request_id,query,limit))
        return {"status":"ok","candidates":[{"image_url":"https://i.pinimg.com/test.jpg"}]}

    async def discover_media(self,request_id,query,kind,limit):
        self.calls.append(("media_search",request_id,query,kind,limit))
        return {"status":"ok","candidates":[{"media_url":"https://example.com/test.mp4"}]}

    async def inspect_media(self,request_id,media_url,max_frames=9):
        self.calls.append(("media_inspect",request_id,media_url))
        return {"duration_ms":90000,"has_audio":True,"frames":[{"timestamp_ms":1000,"data":b"\xff\xd8\xfftest"}]}

    async def prepare_media_clip(self,request_id,media_url,start_ms,end_ms,output):
        self.calls.append(("media_prepare",request_id,media_url,start_ms,end_ms,output))
        return {"video_ref":"a"*64,"duration_ms":90000}

    async def send_prepared_video(self,request_id,video_ref,caption):
        self.calls.append(("media_send",request_id,video_ref,caption))
        return {"status":"ok","receipt_id":"1234"}

    async def send_verified_video(self,request_id,media_url,caption):
        self.calls.append(("media_verified_send",request_id,media_url,caption))
        return {"status":"ok","receipt_id":"1234"}

    async def execute_group_action(self, request_id, action, args):
        self.calls.append(("action", request_id, action, args))
        return {"status": "ok", "receiptId": "1234"}

    async def reply_quoted(self, request_id, text):
        self.calls.append(("quote", request_id, text))
        return {"status": "queued_for_zalo_delivery"}

    async def send_to_app(self, text, *, channel="default", metadata=None, idempotency_key):
        self.calls.append(("send", text, channel, metadata, idempotency_key))
        payload = {"text": text, "channel": channel, "metadata": metadata or {}}
        if idempotency_key in self.pushes:
            if self.pushes[idempotency_key] != payload:
                raise BridgeError(
                    "idempotency_conflict", "This key was used with different content.", 409
                )
        else:
            self.pushes[idempotency_key] = payload
        return {"id": idempotency_key, **payload}


@asynccontextmanager
async def rpc_client(backend: Backend, *, auth=None, token=None):
    mcp = create_mcp(backend, auth)
    app = mcp.http_app(
        path="/mcp", json_response=True, stateless_http=True, allowed_hosts=["testserver"]
    )
    headers = {"Accept": "application/json, text/event-stream"}
    if token is not None:
        headers["Authorization"] = "Bearer " + token
    async with app.router.lifespan_context(app):
        async with httpx.AsyncClient(
            transport=httpx.ASGITransport(app=app),
            base_url="http://testserver",
            headers=headers,
        ) as client:

            async def call(method: str, params: dict[str, Any] | None = None):
                payload = {
                    **(params or {}),
                    "_meta": {
                        "io.modelcontextprotocol/protocolVersion": PROTOCOL_VERSION,
                        "io.modelcontextprotocol/clientCapabilities": {},
                    },
                }
                request_headers = {
                    "MCP-Protocol-Version": PROTOCOL_VERSION,
                    "Mcp-Method": method,
                }
                if "name" in payload:
                    request_headers["Mcp-Name"] = payload["name"]
                return await client.post(
                    "/mcp",
                    headers=request_headers,
                    json={"jsonrpc": "2.0", "id": "test", "method": method, "params": payload},
                )

            yield call


@pytest.mark.asyncio
async def test_task_state_is_optional_on_existing_reply_tool():
    from types import SimpleNamespace
    backend=Backend()
    backend.settings=SimpleNamespace(group_only=True)
    request_id="req_"+"a"*32
    async with rpc_client(backend) as call:
        state={"goal":"Tạo poll","phase":"awaiting_input","slots":{"time":"19h"},"missing":["options"]}
        r=(await call("tools/call",{"name":"reply_to_app","arguments":{
            "request_id":request_id,"text":"Chọn sân nào?","conversation_state":state}})).json()["result"]
        assert not r.get("isError",False),r
        assert backend.calls[-1][0]=="reply_state"
        assert backend.calls[-1][3]["slots"]=={"time":"19h"}
        r=(await call("tools/call",{"name":"reply_to_app","arguments":{
            "request_id":request_id,"text":"Hello"}})).json()["result"]
        assert not r.get("isError",False),r
        assert backend.calls[-1]==("reply",request_id,"Hello")
        r=(await call("tools/call",{"name":"reply_to_app","arguments":{
            "request_id":request_id,"text":"bad","conversation_state":{**state,"receipt_id":"12345"}}})).json()["result"]
        assert r.get("isError",False),r
        assert len(backend.calls)==2


@pytest.mark.asyncio
async def test_group_action_catalog_and_chain():
    from types import SimpleNamespace
    backend = Backend()
    backend.settings = SimpleNamespace(group_only=True)
    backend.group_action = object()
    request_id = "req_" + "a" * 32
    async with rpc_client(backend) as call:
        tools = (await call("tools/list")).json()["result"]["tools"]
        names = {tool["name"] for tool in tools}
        assert {"react_to_message","reply_quoted","list_polls","read_poll","vote_poll",
                "create_reminder","list_reminders","send_file","send_video","send_voice",
                "get_group_history","create_scheduled_task","list_scheduled_tasks",
                "cancel_scheduled_task","create_scheduled_action","manage_scheduled_task",
                "resolve_group_members","inspect_image_candidate","search_images","search_group_history",
                "list_group_sessions","get_session_roster","preview_team_relationship","prepare_team_relationship","get_draft_proposal","commit_team_relationship",
                "get_draft_readiness","get_draft_result","prepare_auto_draft","commit_auto_draft","publish_draft_card","resolve_mention_targets","send_conditional_mentions",
                "get_group_history_coverage","get_group_thread"} <= names
        assert {"get_settlement","create_settlement","publish_settlement_card","prepare_settlement_payment","commit_settlement_payment"} <= names
        assert {"get_captains","prepare_manual_captains","commit_manual_captains"} <= names
        assert {"list_upcoming_sessions","get_session_details","get_payment_qr","get_incomplete_profiles","sync_session_poll"} <= names
        assert {"get_waitlist","manage_my_waitlist","get_shared_slots","get_action_history","update_player_profile","list_member_activity","get_my_activity","get_activity_sync_status"} <= names
        assert {"prepare_share_slot","commit_share_slot"} <= names
        identity = (await call("tools/call", {"name": "get_current_user", "arguments": {}})).json()["result"]
        assert not identity.get("isError", False), identity
        info = identity["structuredContent"]
        assert int(info["server_tool_count"]) == len(names)
        assert set(info["server_tools"].split(",")) == names
        for name, args in [
            ("resolve_group_members", {"names":["@self","Pin"]}),
            ("list_group_sessions", {"local_date":"2026-12-05"}),
            ("list_upcoming_sessions", {"days":7}),
            ("get_session_details", {"session_id":"session1"}),
            ("get_payment_qr", {"session_id":"session1"}),
            ("get_incomplete_profiles", {"session_id":"session1"}),
            ("sync_session_poll", {"session_id":"session1","poll_id":"123","option_ids":["1"]}),
            ("get_waitlist", {"session_id":"session1"}),
            ("manage_my_waitlist", {"session_id":"session1","operation":"join"}),
            ("get_shared_slots", {"session_id":"session1"}),
            ("prepare_share_slot", {"session_id":"session1","anchor_player_id":"p1","partner_player_ids":["p2","p3"]}),
            ("commit_share_slot", {"proposal_id":"a"*64}),
            ("get_action_history", {"session_id":"session1"}),
            ("update_player_profile", {"session_id":"session1","player_id":"p1","role":"setter"}),
            ("list_member_activity", {"days":120,"filter":"no_vote","page_size":5}),
            ("get_my_activity", {"days":30}),
            ("get_activity_sync_status", {}),
            ("get_session_roster", {"session_id":"session1"}),
            ("preview_team_relationship", {"session_id":"session1","player_ids":["p1","p2"],"relation":"together"}),
            ("prepare_team_relationship", {"session_id":"session1","player_ids":["p1","p2"],"relation":"apart"}),
            ("get_draft_proposal", {"proposal_id":"a"*64}),
            ("commit_team_relationship", {"proposal_id":"a"*64}),
            ("get_draft_readiness", {"session_id":"session1"}),
            ("get_draft_result", {"session_id":"session1"}),
            ("get_draft_result", {}),
            ("get_draft_result", {"local_date":"2026-12-06"}),
            ("prepare_auto_draft", {"session_id":"session1"}),
            ("commit_auto_draft", {"proposal_id":"a"*64}),
            ("publish_draft_card", {"session_id":"session1"}),
            ("get_settlement", {"session_id":"session1"}),
            ("get_captains", {"session_id":"session1"}),
            ("prepare_manual_captains", {"session_id":"session1","player_ids":["p1","p2","p3"]}),
            ("commit_manual_captains", {"proposal_id":"a"*64}),
            ("create_settlement", {"session_id":"session1","amount_per_full_slot":60000}),
            ("prepare_settlement_payment", {"session_id":"session1","entry_id":"entry1","paid":True,"amount_received":65000}),
            ("commit_settlement_payment", {"proposal_id":"a"*64}),
            ("publish_settlement_card", {"session_id":"session1","view":"summary"}),
            ("resolve_mention_targets", {"target":{"kind":"poll","poll_id":"123","option_ids":["1"]},"exclude_self":True}),
            ("send_conditional_mentions", {"target":{"kind":"poll","poll_id":"123","option_ids":["1"]},"text":"Nhớ mang áo đội","exclude_self":True}),
            ("get_group_history", {"hours":6,"limit":30}),
            ("search_group_history", {"hours":72,"sender":"Long","query":"sân","limit":10}),
            ("get_group_history_coverage", {}),
            ("get_group_thread", {"reference":"signed-reference"}),
            ("react_to_message", {"reaction":"heart"}),
            ("send_file", {"filename":"test.txt","text":"test"}),
            ("create_scheduled_action", {"task":"Open poll","delay_seconds":120,
                "native_action":{"type":"create_poll","question":"Sunday?","options":["Yes","No"]}}),
            ("manage_scheduled_task", {"schedule_id":"a"*64,"operation":"pause"}),
            ("reply_quoted", {"text":"Done"}),
        ]:
            r = (await call("tools/call", {"name":name,"arguments":{"request_id":request_id,**args}})).json()["result"]
            assert not r.get("isError",False), r
        assert backend.calls == [
            ("action",request_id,"resolve_group_members",{"names":["@self","Pin"]}),
            ("action",request_id,"list_group_sessions",{"local_date":"2026-12-05"}),
            ("action",request_id,"list_upcoming_sessions",{"days":7}),
            ("action",request_id,"get_session_details",{"session_id":"session1"}),
            ("action",request_id,"get_payment_qr",{"session_id":"session1"}),
            ("action",request_id,"get_incomplete_profiles",{"session_id":"session1"}),
            ("action",request_id,"sync_session_poll",{"session_id":"session1","poll_id":"123","option_ids":["1"]}),
            ("action",request_id,"get_waitlist",{"session_id":"session1"}),
            ("action",request_id,"manage_my_waitlist",{"session_id":"session1","operation":"join"}),
            ("action",request_id,"get_shared_slots",{"session_id":"session1"}),
            ("action",request_id,"prepare_share_slot",{"session_id":"session1","anchor_player_id":"p1","partner_player_ids":["p2","p3"]}),
            ("action",request_id,"commit_share_slot",{"proposal_id":"a"*64}),
            ("action",request_id,"get_action_history",{"session_id":"session1","limit":8}),
            ("action",request_id,"update_player_profile",{"session_id":"session1","player_id":"p1","role":"setter"}),
            ("action",request_id,"list_member_activity",{"days":120,"filter":"no_vote","page":1,"page_size":5}),
            ("action",request_id,"get_my_activity",{"days":30}),
            ("action",request_id,"get_activity_sync_status",{}),
            ("action",request_id,"get_session_roster",{"session_id":"session1"}),
            ("action",request_id,"preview_team_relationship",{"session_id":"session1","player_ids":["p1","p2"],"relation":"together","operation":"set"}),
            ("action",request_id,"prepare_team_relationship",{"session_id":"session1","player_ids":["p1","p2"],"relation":"apart","operation":"set"}),
            ("action",request_id,"get_draft_proposal",{"proposal_id":"a"*64}),
            ("action",request_id,"commit_team_relationship",{"proposal_id":"a"*64}),
            ("action",request_id,"get_draft_readiness",{"session_id":"session1"}),
            ("action",request_id,"get_draft_result",{"session_id":"session1"}),
            ("action",request_id,"get_draft_result",{}),
            ("action",request_id,"get_draft_result",{"local_date":"2026-12-06"}),
            ("action",request_id,"prepare_auto_draft",{"session_id":"session1"}),
            ("action",request_id,"commit_auto_draft",{"proposal_id":"a"*64}),
            ("action",request_id,"publish_draft_card",{"session_id":"session1"}),
            ("action",request_id,"get_settlement",{"session_id":"session1","view":"payments"}),
            ("action",request_id,"get_captains",{"session_id":"session1"}),
            ("action",request_id,"prepare_manual_captains",{"session_id":"session1","player_ids":["p1","p2","p3"]}),
            ("action",request_id,"commit_manual_captains",{"proposal_id":"a"*64}),
            ("action",request_id,"create_settlement",{"session_id":"session1","amount_per_full_slot":60000}),
            ("action",request_id,"prepare_settlement_payment",{"session_id":"session1","entry_id":"entry1","paid":True,"amount_received":65000}),
            ("action",request_id,"commit_settlement_payment",{"proposal_id":"a"*64}),
            ("action",request_id,"publish_settlement_card",{"session_id":"session1","view":"summary"}),
            ("action",request_id,"resolve_mention_targets",{"target":{"kind":"poll","poll_id":"123","option_ids":["1"]},"exclude_self":True}),
            ("action",request_id,"send_conditional_mentions",{"target":{"kind":"poll","poll_id":"123","option_ids":["1"]},"text":"Nhớ mang áo đội","exclude_self":True}),
            ("action",request_id,"group_history",{"hours":6,"limit":30}),
            ("action",request_id,"group_history_search",{"hours":72,"sender":"Long","query":"sân","kind":"text","include_bot":False,"limit":10}),
            ("action",request_id,"group_history_coverage",{}),
            ("action",request_id,"group_history_thread",{"reference":"signed-reference"}),
            ("action",request_id,"react",{"reaction":"heart"}),
            ("action",request_id,"send_file",{"filename":"test.txt","text":"test"}),
            ("action",request_id,"create_schedule",{"task":"Open poll","delay_seconds":120,
                "repeat":"once","native_action":{"type":"create_poll","question":"Sunday?","options":["Yes","No"]}}),
            ("action",request_id,"manage_schedule",{"schedule_id":"a"*64,"operation":"pause"}),
            ("quote",request_id,"Done")]
        preview_url="https://upload.wikimedia.org/example.png"
        r=(await call("tools/call",{"name":"inspect_image_candidate","arguments":{"request_id":request_id,"image_url":preview_url}})).json()["result"]
        assert not r.get("isError",False),r
        assert any(c["type"]=="image" and c["mimeType"]=="image/png" for c in r["content"])
        assert backend.calls[-1]==("inspect",request_id,preview_url)
        r=(await call("tools/call",{"name":"search_images","arguments":{"request_id":request_id,"query":"volleyball","limit":4}})).json()["result"]
        assert not r.get("isError",False),r
        assert backend.calls[-2:]==[("search_images",request_id,"volleyball",4),("inspect",request_id,"https://i.pinimg.com/test.jpg")]
        assert any(c["type"]=="image" for c in r["content"])
        ref=r["structuredContent"]["previews"][0]["image_ref"]
        r=(await call("tools/call",{"name":"reply_with_image","arguments":{"request_id":request_id,"caption":"Volleyball","image_ref":ref}})).json()["result"]
        assert not r.get("isError",False),r
        assert backend.calls[-1][3]["image_ref"]==ref
        assert {"search_gifs","search_videos","inspect_media","prepare_media_clip","send_prepared_video"}<=names
        url="https://example.com/test.mp4"
        for name,args in [("search_gifs",{"query":"cat"}),("search_videos",{"query":"volleyball"}),
                          ("inspect_media",{"media_url":url}),("prepare_media_clip",{"media_url":url}),
                          ("send_prepared_video",{"video_ref":"a"*64})]:
            result=(await call("tools/call",{"name":name,"arguments":{"request_id":request_id,**args}})).json()["result"]
            assert not result.get("isError",False),result
            if name=="inspect_media":
                assert any(c["type"]=="image" for c in result["content"])
        assert backend.calls[-2]==("media_prepare",request_id,url,0,None,"mp4")
        assert backend.calls[-1]==("media_send",request_id,"a"*64,"")
        r=(await call("tools/call",{"name":"send_prepared_video","arguments":{
            "request_id":request_id,"media_url":url,"caption":"Source credit"}})).json()["result"]
        assert not r.get("isError",False),r
        assert backend.calls[-1]==("media_verified_send",request_id,url,"Source credit")
        for args in ({},{"media_url":url,"video_ref":"a"*64}):
            r=(await call("tools/call",{"name":"send_prepared_video","arguments":{
                "request_id":request_id,**args}})).json()["result"]
            assert r.get("isError",False)


@pytest.mark.asyncio
async def test_media_preview_fallback_returns_exact_verified_rendition():
    from types import SimpleNamespace
    class FallbackBackend(Backend):
        async def discover_media(self,request_id,query,kind,limit):
            return {"status":"ok","candidates":[{"media_url":"https://example.com/original.webm",
                "variants":[{"url":"https://example.com/rendition.webm"}]}]}
        async def inspect_media(self,request_id,media_url,max_frames=9):
            if media_url.endswith("original.webm"):
                raise BridgeError("media_unavailable","Original unavailable.",422)
            return await super().inspect_media(request_id,media_url,max_frames)
    backend=FallbackBackend()
    backend.settings=SimpleNamespace(group_only=True)
    backend.group_action=object()
    async with rpc_client(backend) as call:
        result=(await call("tools/call",{"name":"search_videos","arguments":{
            "request_id":"req_"+"a"*32,"query":"volleyball"}})).json()["result"]
        assert not result.get("isError",False),result
        assert result["structuredContent"]["previews"][0]["verified_media_url"]=="https://example.com/rendition.webm"
        assert result["structuredContent"]["previews"][0]["candidate_index"]==0


@pytest.mark.asyncio
async def test_group_native_mention_tool_is_registered_and_request_bound():
    from types import SimpleNamespace
    backend = Backend()
    backend.settings = SimpleNamespace(group_only=True)
    async with rpc_client(backend) as call:
        tools = (await call("tools/list")).json()["result"]["tools"]
        assert "reply_with_mentions" in {tool["name"] for tool in tools}
        result = (await call("tools/call", {"name":"reply_with_mentions", "arguments":{
            "request_id":"req_original","names":["Pin"],"text":"Hello"}})).json()["result"]
        assert not result.get("isError", False)
        assert backend.calls == [("mentions", "req_original", ["Pin"], "Hello")]


@pytest.mark.asyncio
@pytest.mark.parametrize("group", [False, True])
async def test_get_message_returns_native_image_and_original_caption(monkeypatch, group):
    backend = Backend()
    if group:
        from types import SimpleNamespace
        backend.settings = SimpleNamespace(group_only=True)
    png = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a1X0AAAAASUVORK5CYII=")
    url = "https://photo.talk.zdn.vn/example.png?token=test"
    async def get_message(request_id):
        return {"request_id": request_id, "channel": "npc-group" if group else "npc-personal", "text": "Read this screenshot",
                "metadata": {"source": "zalo-group" if group else "zalo-private", "image_url": url}}
    async def read_photo(value):
        assert value == url
        return png, "image/png"
    monkeypatch.setattr(backend, "get_message", get_message)
    monkeypatch.setattr("dots_bridge.mcp.read_photo", read_photo)
    async with rpc_client(backend) as call:
        result = (await call("tools/call", {"name": "get_message", "arguments": {"request_id": "req_photo"}})).json()["result"]
        assert result["structuredContent"]["text"] == "Read this screenshot"
        assert result["structuredContent"]["image_status"] == "available"
        assert "image_url" not in result["structuredContent"]["metadata"]
        image = next(part for part in result["content"] if part["type"] == "image")
        assert image["mimeType"] == "image/png"
        assert base64.b64decode(image["data"]) == png
        async def failed(value):
            raise BridgeError("photo_unavailable", "The Zalo photo is unavailable.", 422)
        monkeypatch.setattr("dots_bridge.mcp.read_photo", failed)
        result = (await call("tools/call", {"name": "get_message", "arguments": {"request_id": "req_photo"}})).json()["result"]
        assert result["structuredContent"]["image_status"] == "unavailable"
        assert not any(part["type"] == "image" for part in result["content"])


@pytest.mark.asyncio
async def test_modern_discovery_and_tools_survive_sdk_wire_validation():
    async with rpc_client(Backend()) as call:
        response = await call("server/discover")
        assert response.status_code == 200
        discovery = response.json()["result"]
        assert discovery["supportedVersions"] == [PROTOCOL_VERSION]
        assert discovery["capabilities"]["events"] == {}
        assert "tools" in discovery["capabilities"]
        assert discovery["resultType"] == "complete"
        assert discovery["_meta"]["io.modelcontextprotocol/serverInfo"]["name"] == "dots-bridge"

        tools = (await call("tools/list")).json()["result"]["tools"]
        assert {tool["name"] for tool in tools} == {
            "get_current_user",
            "get_message",
            "reply_to_app",
            "reply_with_image",
            "report_progress",
            "cancel_request",
            "send_to_app",
        }
        reply = next(tool for tool in tools if tool["name"] == "reply_to_app")
        assert reply["annotations"]["idempotentHint"] is True
        assert reply["_meta"]["securitySchemes"][0]["scopes"] == ["messages:reply"]
        assert reply["securitySchemes"] == reply["_meta"]["securitySchemes"]
        image = next(tool for tool in tools if tool["name"] == "reply_with_image")
        assert set(image["inputSchema"]["required"]) == {"request_id", "caption"}
        assert image["_meta"]["securitySchemes"][0]["scopes"] == ["messages:reply"]
        push = next(tool for tool in tools if tool["name"] == "send_to_app")
        assert push["annotations"]["idempotentHint"] is True
        assert push["annotations"]["readOnlyHint"] is False
        assert push["_meta"]["securitySchemes"][0]["scopes"] == ["messages:reply"]
        assert push["securitySchemes"] == push["_meta"]["securitySchemes"]
        assert set(push["inputSchema"]["required"]) == {"text", "idempotency_key"}
        result = (await call("tools/call", {"name": "get_current_user", "arguments": {}})).json()[
            "result"
        ]
        assert result["structuredContent"] == {"user_id": "alice"}


@pytest.mark.asyncio
async def test_events_lifecycle_uses_extension_handlers_and_preserves_ttl_semantics():
    backend = Backend()
    async with rpc_client(backend) as call:
        events = (await call("events/list")).json()["result"]
        assert events["events"][0]["name"] == "app.message.created"
        params = {
            "name": "app.message.created",
            "arguments": {"channel": "chat"},
            "delivery": {
                "mode": "webhook",
                "url": "https://example.com/hook",
                "secret": "whsec_test",
            },
        }
        result = (await call("events/subscribe", params)).json()["result"]
        assert result["id"] == "sub_test"
        assert backend.calls[-1] == ("subscribe", params, "alice")
        await call("events/subscribe", {**params, "ttlMs": None})
        assert "ttlMs" in backend.calls[-1][1]
        assert backend.calls[-1][1]["ttlMs"] is None

        unsubscribe = {**params, "delivery": {"mode": "webhook", "url": "https://example.com/hook"}}
        result = (await call("events/unsubscribe", unsubscribe)).json()["result"]
        assert result["resultType"] == "complete"
        assert backend.calls[-1] == ("unsubscribe", unsubscribe, "alice")

        invalid = (await call("events/subscribe", {**params, "name": "unknown"})).json()["error"]
        assert invalid["code"] == -32602
        assert invalid["data"]["reason"] == "event_not_found"


@pytest.mark.asyncio
async def test_reply_tools_call_backend_and_return_safe_errors():
    backend = Backend()
    async with rpc_client(backend) as call:
        result = (
            await call("tools/call", {"name": "get_message", "arguments": {"request_id": "req_1"}})
        ).json()["result"]
        assert result["structuredContent"]["request_id"] == "req_1"
        result = (
            await call(
                "tools/call",
                {"name": "reply_to_app", "arguments": {"request_id": "req_1", "text": "Done"}},
            )
        ).json()["result"]
        assert result["structuredContent"]["text"] == "Done"
        assert backend.calls[-1] == ("reply", "req_1", "Done")
        result = (
            await call(
                "tools/call",
                {"name": "reply_to_app", "arguments": {"request_id": "missing", "text": "Done"}},
            )
        ).json()["result"]
        assert result["isError"] is True
        assert "message_not_found" in result["content"][0]["text"]


@pytest.mark.asyncio
async def test_image_tool_is_discoverable_and_forwards_explicit_image_arguments():
    backend = Backend()
    async with rpc_client(backend) as call:
        url = "https://cdn.openai.com/example.png"
        result = (await call("tools/call", {"name": "reply_with_image", "arguments": {
            "request_id": "req_1", "caption": "Photo", "image_url": url, "text": "Research"
        }})).json()["result"]
        assert result["structuredContent"]["status"] == "queued_for_zalo_delivery"
        assert backend.calls[-1] == ("image", "req_1", "Photo", {"text": "Research", "image_url": url,
                                                                "image_base64": None, "content_type": None})


@pytest.mark.asyncio
async def test_push_tool_needs_no_request_or_subscription_and_preserves_metadata():
    backend = Backend()
    async with rpc_client(backend) as call:
        result = (
            await call(
                "tools/call",
                {
                    "name": "send_to_app",
                    "arguments": {"text": "A reminder", "idempotency_key": "reminder_1"},
                },
            )
        ).json()["result"]
        assert result["structuredContent"]["text"] == "A reminder"
        assert backend.calls == [("send", "A reminder", "default", None, "reminder_1")]

        arguments = {
            "text": "Job finished",
            "channel": "jobs.1",
            "metadata": {"job_id": 42, "results": ["ok", None]},
            "idempotency_key": "job_42",
        }
        first = (await call("tools/call", {"name": "send_to_app", "arguments": arguments})).json()[
            "result"
        ]
        repeated = (
            await call("tools/call", {"name": "send_to_app", "arguments": arguments})
        ).json()["result"]
        assert repeated == first
        assert len(backend.pushes) == 2
        assert first["structuredContent"]["metadata"] == arguments["metadata"]
        assert backend.calls[-1] == (
            "send",
            "Job finished",
            "jobs.1",
            arguments["metadata"],
            "job_42",
        )

        conflict = (
            await call(
                "tools/call",
                {"name": "send_to_app", "arguments": {**arguments, "text": "Changed"}},
            )
        ).json()["result"]
        assert conflict["isError"] is True
        assert "idempotency_conflict" in conflict["content"][0]["text"]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "arguments",
    [
        {"text": "Hello"},
        {"text": "", "idempotency_key": "key"},
        {"text": "x" * 64001, "idempotency_key": "key"},
        {"text": "Hello", "idempotency_key": ""},
        {"text": "Hello", "idempotency_key": "x" * 129},
        {"text": "Hello", "idempotency_key": "key", "channel": ""},
        {"text": "Hello", "idempotency_key": "key", "channel": "x" * 129},
        {"text": "Hello", "idempotency_key": "key", "channel": "bad/channel"},
        {"text": "Hello", "idempotency_key": "key", "metadata": ["not an object"]},
    ],
)
async def test_push_tool_validates_arguments_before_backend_calls(arguments):
    backend = Backend()
    async with rpc_client(backend) as call:
        result = (await call("tools/call", {"name": "send_to_app", "arguments": arguments})).json()
        assert "error" in result or result.get("result", {}).get("isError") is True
        assert backend.calls == []


@pytest.mark.asyncio
async def test_authenticated_http_enforces_event_and_reply_scopes():
    auth = StaticTokenVerifier(
        tokens={
            "read-token": {"client_id": "test", "scopes": ["events:read"]},
            "reply-token": {"client_id": "test", "scopes": ["messages:reply"]},
        },
    )
    async with rpc_client(Backend(), auth=auth) as call:
        assert (await call("events/list")).status_code == 401
    backend = Backend()
    async with rpc_client(backend, auth=auth, token="read-token") as call:
        assert "events" in (await call("events/list")).json()["result"]
        tools = (await call("tools/list")).json()["result"]["tools"]
        assert not {"reply_to_app", "reply_with_image", "send_to_app"} & {tool["name"] for tool in tools}
        for name, arguments in (
            ("reply_to_app", {"request_id": "req_1", "text": "Done"}),
            ("reply_with_image", {"request_id": "req_1", "caption": "Photo", "image_url": "https://cdn.openai.com/example.png"}),
            ("send_to_app", {"text": "A reminder", "idempotency_key": "reminder_1"}),
        ):
            result = (await call("tools/call", {"name": name, "arguments": arguments})).json()
            assert "error" in result or result.get("result", {}).get("isError") is True
        assert backend.calls == []
    backend = Backend()
    async with rpc_client(backend, auth=auth, token="reply-token") as call:
        error = (await call("events/list")).json()["error"]
        assert error["data"]["reason"] == "insufficient_scope"
        tools = (await call("tools/list")).json()["result"]["tools"]
        assert {"reply_to_app", "reply_with_image", "send_to_app"} <= {tool["name"] for tool in tools}
        result = (
            await call(
                "tools/call",
                {
                    "name": "send_to_app",
                    "arguments": {"text": "A reminder", "idempotency_key": "reminder_1"},
                },
            )
        ).json()["result"]
        assert result["structuredContent"]["text"] == "A reminder"
        assert backend.calls == [("send", "A reminder", "default", None, "reminder_1")]
