"""Paired local benchmark; no live callback, Zalo, or production database.

Run from the bridge root with PYTHONPATH=src. Inject a fixed cost per durable
operation to model remote storage overhead, not actual Postgres latency.
"""
import asyncio
import json
import statistics
import tempfile
import time
from pathlib import Path

import httpx
from cryptography.fernet import Fernet
from dots_bridge.bridge import DotsBridge
from dots_bridge.config import Settings
from test_bridge import subscription_params


async def benchmark(delay):
    with tempfile.TemporaryDirectory() as root:
        settings = Settings(owner_key="o"*32, api_key="a"*32,
            storage_key=Fernet.generate_key().decode(), group_only=True,
            db_path=Path(root)/"bench.db")
        async def callback(url, body, headers):
            payload = json.loads(body)
            if payload.get("type") == "verification":
                return httpx.Response(200, json={"challenge":payload["challenge"]})
            return httpx.Response(202)
        bridge = DotsBridge(settings, webhook_post=callback)
        await bridge.subscribe(subscription_params(channel="npc-group"), bridge.owner_user_id)
        calls = 0
        original = bridge.store.run
        async def counted(op):
            nonlocal calls
            calls += 1
            if delay:
                await asyncio.sleep(delay)
            return await original(op)
        bridge.store.run = counted
        rows = []
        for i in range(110):
            calls = 0
            start = time.perf_counter()
            msg = await bridge.send_message("hello", channel="npc-group",
                idempotency_key=f"bench-{i}", metadata={"source":"zalo-group",
                    "group_scope":"a"*64,"actor_role":"super_admin","actor_scope":"b"*64})
            submit_ms = (time.perf_counter()-start)*1000
            submit_calls = calls
            assert await bridge.process_next()
            callback_ms = (time.perf_counter()-start)*1000
            await bridge.reply_to_app(msg["request_id"],"Chào bạn!")
            assert (await bridge.get_message(msg["request_id"]))["reply"] == "Chào bạn!"
            if i >= 10:
                rows.append((submit_ms, callback_ms, (time.perf_counter()-start)*1000,submit_calls,calls))
        await bridge.close()
    def stats(index):
        values = sorted(row[index] for row in rows)
        return {"mean":round(statistics.mean(values),3),
                "p50":round(statistics.median(values),3),"p95":round(values[94],3)}
    return {"n":len(rows),"warmup":10,"injected_store_delay_ms":delay*1000,
        "submit_ms":stats(0),"through_callback_ms":stats(1),"local_roundtrip_ms":stats(2),
        "submit_store_calls":rows[0][3],"total_store_calls":rows[0][4]}


async def main():
    for delay in (0, 0.015):
        print(json.dumps(await benchmark(delay)),flush=True)


if __name__ == "__main__":
    asyncio.run(main())
