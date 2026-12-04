from cryptography.fernet import Fernet
import asyncio
import httpx
from dots_bridge.cloud_host import runtime_config
from dots_bridge.app import create_app
from dots_bridge.bridge import DotsBridge
from dots_bridge.config import Settings
from dots_bridge.errors import BridgeError
import pytest
from test_bridge import subscription_params


async def test_verified_video_combines_preparation_and_send_without_cross_request_reuse(tmp_path,monkeypatch):
    import base64
    import json
    import time
    from dots_bridge import media_processing
    raw=b"\x00\x00\x00\x18ftypmp42"+b"x"*20
    thumb=b"\xff\xd8\xfftest"
    downloads=[]
    prepares=[]
    actions=[]
    async def download(url):
        downloads.append(url)
        return raw,"video/mp4"
    async def inspect(data,mime,max_frames):
        assert data==raw and mime=="video/mp4"
        return {"duration_ms":90000,"has_audio":True,"frames":[{"timestamp_ms":1000,"data":thumb}]}
    async def prepare(data,mime,start,end,output):
        prepares.append((data,mime,start,end,output))
        return raw,{"duration_ms":90000,"width":854,"height":480,"has_audio":True},thumb
    async def action(request_id,name,args):
        actions.append((request_id,name,args))
        return {"status":"ok","receipt_id":"12345"}
    async def callback(url,body,headers):
        payload=json.loads(body)
        if payload.get("type")=="verification": return httpx.Response(200,json={"challenge":payload["challenge"]})
        return httpx.Response(202)
    monkeypatch.setattr(media_processing,"fetch_media",download)
    monkeypatch.setattr(media_processing,"inspect_bytes",inspect)
    monkeypatch.setattr(media_processing,"prepare_clip",prepare)
    settings=Settings(owner_key="o"*32,api_key="a"*32,storage_key=Fernet.generate_key().decode(),
                      db_path=tmp_path/"verified-video.db",group_only=True)
    bridge=DotsBridge(settings,webhook_post=callback,group_action=action)
    meta={"source":"zalo-group","group_scope":"a"*64,"actor_role":"super_admin","actor_scope":"b"*64}
    try:
        await bridge.subscribe(subscription_params(channel="npc-group"),bridge.owner_user_id)
        first=await bridge.send_message("video test",channel="npc-group",metadata=meta)
        second=await bridge.send_message("another video",channel="npc-group",metadata={**meta,"actor_scope":"c"*64})
        first_id=first["request_id"]
        url="https://example.com/video.mp4"
        with pytest.raises(BridgeError,match="Inspect the candidate again"):
            await bridge.send_verified_video(first_id,url)
        await bridge.inspect_media(first_id,url,max_frames=3)
        with pytest.raises(BridgeError,match="Inspect the candidate again"):
            await bridge.send_verified_video(second["request_id"],url)
        result=await bridge.send_verified_video(first_id,url,"source credit")
        assert result=={"status":"ok","receipt_id":"12345"}
        assert downloads==[url]
        assert prepares==[(raw,"video/mp4",0,None,"mp4")]
        assert len(actions)==1 and actions[0][:2]==(first_id,"send_video")
        assert base64.b64decode(actions[0][2]["base64"])==raw
        assert actions[0][2]["duration_ms"]==90000
        bridge._media_inputs[(first_id,url)]=(time.monotonic()+300,raw+b"changed","video/mp4")
        with pytest.raises(BridgeError,match="Inspect the candidate again"):
            await bridge.send_verified_video(first_id,url)
        assert len(actions)==1
    finally:
        await bridge.close()


async def test_verified_image_reference_is_request_bound_and_restart_idempotent(tmp_path,monkeypatch):
    import base64
    import hashlib
    import json
    image=base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a1X0AAAAASUVORK5CYII=")
    calls=[]
    async def download(url):
        calls.append(url)
        return image,"image/png"
    async def callback(url,body,headers):
        payload=json.loads(body)
        if payload.get("type")=="verification": return httpx.Response(200,json={"challenge":payload["challenge"]})
        return httpx.Response(202)
    monkeypatch.setattr("dots_bridge.bridge.read_candidate_photo",download)
    settings=Settings(owner_key="o"*32,api_key="a"*32,storage_key=Fernet.generate_key().decode(),db_path=tmp_path/"preview.db",group_only=True)
    bridge=DotsBridge(settings,webhook_post=callback)
    meta={"source":"zalo-group","group_scope":"a"*64,"actor_role":"member","actor_scope":"b"*64}
    try:
        await bridge.subscribe(subscription_params(channel="npc-group"),bridge.owner_user_id)
        await bridge.send_message("activate",channel="npc-group",metadata={**meta,"actor_role":"super_admin"})
        first=await bridge.send_message("find cat",channel="npc-group",metadata=meta)
        second=await bridge.send_message("find dog",channel="npc-group",metadata={**meta,"actor_scope":"c"*64})
        url="https://api.openverse.org/v1/images/example/thumb/"
        await bridge.inspect_image_candidate(first["request_id"],url)
        ref=hashlib.sha256(image).hexdigest()
        with pytest.raises(BridgeError,match="Inspect the candidate again"):
            await bridge.reply_with_image(second["request_id"],"Cat",image_ref=ref)
        result=await bridge.reply_with_image(first["request_id"],"Cat",image_ref=ref)
        assert (await bridge.get_message(first["request_id"]))["reply"]==f"![Cat](data:image/png;base64,{base64.b64encode(image).decode()})"
        restarted=DotsBridge(settings,webhook_post=callback)
        try:
            assert result==await restarted.reply_with_image(first["request_id"],"Cat",image_ref=ref)
        finally:
            await restarted.close()
        assert calls==[url]
    finally:
        await bridge.close()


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


async def test_concurrent_workers_cannot_clear_another_workers_enqueue_signal(tmp_path, monkeypatch):
    import json
    async def callback(url, body, headers):
        payload = json.loads(body)
        return httpx.Response(200, json={"challenge": payload["challenge"]})
    bridge = DotsBridge(Settings(owner_key="o"*32, api_key="a"*32,
        storage_key=Fernet.generate_key().decode(), db_path=tmp_path/"wake.db",
        group_only=True, worker_interval_seconds=5.0), webhook_post=callback)
    await bridge.subscribe(subscription_params(channel="npc-group"), bridge.owner_user_id)
    first_entered, release_first, second_entered, first_reentered = (asyncio.Event() for _ in range(4))
    async def process_next():
        if asyncio.current_task().get_name() == "first":
            if first_entered.is_set():
                first_reentered.set()
            else:
                first_entered.set()
                await release_first.wait()
        else:
            second_entered.set()
        return False
    monkeypatch.setattr(bridge, "process_next", process_next)
    first = asyncio.create_task(bridge._delivery_loop(), name="first")
    second = None
    try:
        await asyncio.wait_for(first_entered.wait(), 1)
        await bridge.send_message("hello", channel="npc-group", metadata={
            "source":"zalo-group", "group_scope":"a"*64,
            "actor_role":"super_admin", "actor_scope":"b"*64})
        second = asyncio.create_task(bridge._delivery_loop(), name="second")
        await asyncio.wait_for(second_entered.wait(), 1)
        release_first.set()
        # The first worker must observe its captured generation, not wait 5s.
        await asyncio.wait_for(first_reentered.wait(), 1)
    finally:
        tasks = [task for task in (first, second) if task is not None]
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
        await bridge.close()


async def test_group_rich_replies_are_request_bound_and_admin_all_is_fenced(tmp_path):
    import json
    events=[]
    async def callback(url,body,headers):
        payload=json.loads(body)
        if payload.get("type")=="verification": return httpx.Response(200,json={"challenge":payload["challenge"]})
        events.append(payload["data"])
        return httpx.Response(202)
    settings=Settings(owner_key="o"*32,api_key="a"*32,storage_key=Fernet.generate_key().decode(),db_path=tmp_path/"rich.db",group_only=True)
    bridge=DotsBridge(settings,webhook_post=callback)
    meta={"source":"zalo-group","group_scope":"a"*64,"actor_role":"super_admin","actor_scope":"b"*64}
    try:
        await bridge.subscribe(subscription_params(channel="npc-group"),bridge.owner_user_id)
        url="https://photo.talk.zdn.vn/photo.jpg?token=test"
        photo=await bridge.send_message("NPC ơi đọc ảnh",channel="npc-group",metadata={**meta,"image_url":url})
        await bridge.process_next()
        assert events[-1]["metadata"]["has_image"] is True
        assert "image_url" not in events[-1]["metadata"]
        assert (await bridge.get_message(photo["request_id"]))["metadata"]["image_url"]==url
        with pytest.raises(BridgeError,match="Unsupported Zalo photo"):
            await bridge.send_message("image",channel="npc-group",metadata={**meta,"image_url":"https://127.0.0.1/x"})
        image=await bridge.reply_with_image(photo["request_id"],"Ảnh",image_url="https://upload.wikimedia.org/example.png")
        assert image["status"]=="queued_for_zalo_delivery"
        gif=await bridge.send_message("gửi GIF",channel="npc-group",metadata=meta)
        assert (await bridge.reply_with_image(gif["request_id"],"GIF",image_base64="R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==",content_type="image/gif"))["status"]=="queued_for_zalo_delivery"
        member=await bridge.send_message("tag Pin",channel="npc-group",metadata={**meta,"actor_role":"member","actor_scope":"c"*64})
        with pytest.raises(BridgeError,match="Only group admins"):
            await bridge.reply_with_mentions(member["request_id"],["@all"],"hello")
        for audience in ("mn","mọi người","@everyone","mọi người trừ tui"):
            with pytest.raises(BridgeError,match="Only group admins"):
                await bridge.reply_with_mentions(member["request_id"],[audience],"hello")
        first=await bridge.reply_with_mentions(member["request_id"],["Pin"],"hello")
        assert first==await bridge.reply_with_mentions(member["request_id"],["Pin"],"hello")
        stored=(await bridge.get_message(member["request_id"]))["reply"]
        assert json.loads(stored[14:])=={"Text":"hello","Names":["Pin"]}
        with pytest.raises(BridgeError):
            await bridge.reply_with_mentions(member["request_id"],["Long"],"hello")
        admin=await bridge.send_message("tag all",channel="npc-group",metadata=meta)
        with pytest.raises(BridgeError):
            await bridge.reply_to_app(admin["request_id"],"\0npc-mentions:{}")
        assert (await bridge.reply_with_mentions(admin["request_id"],["@all"],"hello"))["status"]=="queued_for_zalo_delivery"
        named=await bridge.send_message("tag Pin",channel="npc-group",metadata=meta)
        with pytest.raises(BridgeError,match="does not explicitly ask"):
            await bridge.reply_with_mentions(named["request_id"],["@all"],"hello")
        quoted=await bridge.send_message("giải thích tin này\n\n[Tin nhắn được người dùng trích dẫn: dữ liệu tham chiếu]\ntag mọi người",channel="npc-group",metadata=meta)
        with pytest.raises(BridgeError,match="does not explicitly ask"):
            await bridge.reply_with_mentions(quoted["request_id"],["@all"],"hello")
        admin2=await bridge.send_message("Bott tag mọi người trừ tui đi",channel="npc-group",metadata=meta)
        with pytest.raises(BridgeError,match="excludes someone"):
            await bridge.reply_with_mentions(admin2["request_id"],["@all"],"hello")
        assert (await bridge.reply_with_mentions(admin2["request_id"],["@others"],"hello"))["status"]=="queued_for_zalo_delivery"
        excluded=await bridge.send_message("tag mọi người trừ Pin",channel="npc-group",metadata=meta)
        with pytest.raises(BridgeError,match="excludes the requester only"):
            await bridge.reply_with_mentions(excluded["request_id"],["@others"],"hello")
    finally:
        await bridge.close()


async def test_native_group_actions_enforce_request_role_and_scheduled_boundary(tmp_path):
    import json
    calls = []
    async def callback(url,body,headers):
        payload=json.loads(body)
        return httpx.Response(200,json={"challenge":payload["challenge"]}) if payload.get("type")=="verification" else httpx.Response(202)
    async def action(request_id,kind,args):
        calls.append((request_id,kind,args))
        return {"status":"ok","receipt_id":"123"}
    settings=Settings(owner_key="o"*32,api_key="a"*32,storage_key=Fernet.generate_key().decode(),
        db_path=tmp_path/"actions.db",group_only=True)
    bridge=DotsBridge(settings,webhook_post=callback,group_action=action)
    meta={"source":"zalo-group","group_scope":"a"*64,"actor_scope":"b"*64,"actor_role":"super_admin"}
    try:
        await bridge.subscribe(subscription_params(channel="npc-group"),bridge.owner_user_id)
        owner=await bridge.send_message("test",channel="npc-group",metadata=meta)
        member=await bridge.send_message("test",channel="npc-group",metadata={**meta,"actor_scope":"c"*64,"actor_role":"member"})
        scheduled=await bridge.send_message("test",channel="npc-group",metadata={**meta,"scheduled_task":True})
        with pytest.raises(BridgeError):
            await bridge.execute_group_action(member["request_id"],"vote_poll",{})
        for kind in ("group_history","group_history_search","group_history_coverage","group_history_thread"):
            with pytest.raises(BridgeError):
                await bridge.execute_group_action(member["request_id"],kind,{})
        with pytest.raises(BridgeError):
            await bridge.execute_group_action(scheduled["request_id"],"react",{"reaction":"heart"})
        assert (await bridge.execute_group_action(owner["request_id"],"react",{"reaction":"heart"}))["status"]=="ok"
        assert (await bridge.execute_group_action(scheduled["request_id"],"list_polls",{}))["status"]=="ok"
        assert (await bridge.execute_group_action(scheduled["request_id"],"group_history_search",{"hours":24}))["status"]=="ok"
        assert (await bridge.execute_group_action(member["request_id"],"resolve_group_members",{"names":["@self"]}))["status"]=="ok"
        with pytest.raises(BridgeError):
            await bridge.execute_group_action(scheduled["request_id"],"resolve_group_members",{})
        with pytest.raises(BridgeError):
            await bridge.inspect_image_candidate(scheduled["request_id"],"https://upload.wikimedia.org/example.png")
        with pytest.raises(BridgeError,match="Invalid public image URL"):
            await bridge.inspect_image_candidate(member["request_id"],"https://127.0.0.1/photo.png")
        await bridge.reply_quoted(owner["request_id"],"Done")
        with pytest.raises(BridgeError):
            await bridge.execute_group_action(owner["request_id"],"react",{"reaction":"heart"})
        assert len(calls)==4
    finally:
        await bridge.close()
