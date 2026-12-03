from cryptography.fernet import Fernet
import httpx
from dots_bridge.cloud_host import runtime_config
from dots_bridge.app import create_app
from dots_bridge.bridge import DotsBridge
from dots_bridge.config import Settings
from dots_bridge.errors import BridgeError
import pytest


def test_conversion_uses_same_origin_and_keys_but_fresh_state(monkeypatch):
    values = {
        "PUBLIC_ORIGIN": "https://bridge.example",
        "REDIRECT_URI": "https://chatgpt.example/callback",
        "OWNER_KEY": "o" * 32,
        "API_KEY": "a" * 32,
        "STORAGE_KEY": Fernet.generate_key().decode(),
        "POSTGRES_DSN": "postgresql://test.example/db",
    }
    for name, value in values.items():
        monkeypatch.setenv("NPC_DOT_" + name, value)
    monkeypatch.setenv("NPC_DOT_PROFILE", "personal")
    personal, old_namespace, _ = runtime_config()
    monkeypatch.setenv("NPC_DOT_PROFILE", "group-inplace")
    group, namespace, _ = runtime_config()
    assert old_namespace == "npc-personal-v1"
    assert namespace == "npc-group-inplace-v1"
    assert not personal.group_only and group.group_only
    assert group.public_base_url == personal.public_base_url
    assert group.client_id == personal.client_id
    assert group.redirect_uri == personal.redirect_uri
    assert group.host == "127.0.0.1" and group.port == 8765
    assert group.api_key == personal.api_key


async def test_converted_store_cannot_read_personal_history_and_health_reports_readiness(tmp_path):
    import json
    import base64
    async def callback(url, body, headers):
        payload = json.loads(body)
        return httpx.Response(200, json={"challenge": payload["challenge"]}) if payload.get("type") == "verification" else httpx.Response(202)
    async def subscribe(bridge, channel):
        return await bridge.subscribe({"name":"app.message.created","arguments":{"channel":channel},
            "delivery":{"mode":"webhook","url":"https://hooks.example/ingress",
                "secret":"whsec_"+base64.b64encode(b"s"*32).decode()}},bridge.owner_user_id)
    base = Settings(owner_key="o"*32, api_key="a"*32, storage_key=Fernet.generate_key().decode(),
                    db_path=tmp_path/"personal.db")
    personal = DotsBridge(base, webhook_post=callback)
    await subscribe(personal, "npc-personal")
    old = await personal.send_message("private data", channel="npc-personal")
    await personal.close()
    group_settings = base.model_copy(update={"group_only": True,"db_path":tmp_path/"group.db"})
    bridge = DotsBridge(group_settings, webhook_post=callback)
    app = create_app(group_settings,bridge=bridge,start_worker=False)
    async with app.router.lifespan_context(app):
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=app),base_url=base.public_base_url) as client:
            assert (await client.get("/health")).json()["groupReady"] is False
            with pytest.raises(BridgeError):
                await bridge.get_message(old["request_id"])
            event = (await bridge.list_events())[0]
            assert event["inputSchema"]["properties"]["channel"]["enum"] == ["npc-group"]
            await subscribe(bridge,"npc-group")
            assert (await client.get("/health")).json() == {
                "status":"ok","profile":"group-only","groupReady":True,"activeGroupSubscriptions":1}
