import pytest
from dots_bridge.bridge import DotsBridge
from dots_bridge.errors import BridgeError
from test_bridge import settings, callback, subscribe
from test_mcp import rpc_client


async def test_poll_tool_active_group_admin_only(settings, callback):
    settings.group_only = True
    calls=[]
    async def action(*args):
        calls.append(args)
        return {"status":"created","poll_id":"12345"}
    bridge=DotsBridge(settings,webhook_post=callback,poll_action=action)
    try:
        await subscribe(bridge,channel="npc-group")
        async def send(role):
            return await bridge.send_message("Tạo poll",channel="npc-group",
                metadata={"source":"zalo-group","group_scope":"a"*64,
                          "actor_role":role,"actor_scope":"b"*64})
        owner=await send("super_admin")
        member=await send("member")
        async with rpc_client(bridge) as call:
            tools=(await call("tools/list")).json()["result"]["tools"]
            assert "create_poll" in {tool["name"] for tool in tools}
            args={"request_id":owner["request_id"],"question":"Vote sân tuần này",
                  "options":["T2","T4","T6"],"allow_multi_choices":True}
            result=(await call("tools/call",{"name":"create_poll","arguments":args})).json()["result"]
            assert result["structuredContent"]=={"status":"created","poll_id":"12345"}
            args["request_id"]=member["request_id"]
            result=(await call("tools/call",{"name":"create_poll","arguments":args})).json()["result"]
            assert result["isError"]
        await bridge.reply_to_app(owner["request_id"],"Done")
        with pytest.raises(BridgeError):
            await bridge.create_poll(owner["request_id"],"Another",["a","b"])
        assert len(calls)==1
    finally:
        await bridge.close()
