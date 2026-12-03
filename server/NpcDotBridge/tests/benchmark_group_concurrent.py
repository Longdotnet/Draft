"""Compare actual bridge worker counts on concurrent synthetic actors.

No ChatGPT, real Zalo messages, real polls or production database involved.
Simulate a one-second webhook response, using the actual durable queue.
"""
import asyncio
import hashlib
import json
import math
import statistics
import tempfile
import time
from pathlib import Path

import httpx
from cryptography.fernet import Fernet
from dots_bridge.bridge import DotsBridge
from dots_bridge.config import Settings
from test_bridge import subscription_params


async def run_burst(count, workers, delay):
    with tempfile.TemporaryDirectory() as root:
        settings = Settings(owner_key="o"*32, api_key="a"*32,
            storage_key=Fernet.generate_key().decode(), group_only=True,
            group_delivery_workers=workers, db_path=Path(root)/"bench.db")
        started, accepted, expected = {}, {}, {}
        active = peak = 0
        done = asyncio.Event()
        async def callback(url, body, headers):
            nonlocal active, peak
            payload = json.loads(body)
            if payload.get("type") == "verification":
                return httpx.Response(200,json={"challenge":payload["challenge"]})
            data = payload["data"]
            req = data["request_id"]
            assert req not in started, "duplicate webhook"
            assert data["metadata"]["actor_scope"] == expected[data["text"]]
            started[req] = time.perf_counter()
            active += 1
            peak = max(peak,active)
            await asyncio.sleep(delay)
            active -= 1
            accepted[req] = time.perf_counter()
            if len(accepted) == count:
                done.set()
            return httpx.Response(202)
        bridge = DotsBridge(settings,webhook_post=callback)
        try:
            await bridge.subscribe(subscription_params(channel="npc-group"),bridge.owner_user_id)
            # Bind before concurrently submitting other actors.
            warm = await bridge.send_message("warmup",channel="npc-group",metadata={
                "source":"zalo-group","group_scope":"a"*64,
                "actor_role":"super_admin","actor_scope":"b"*64})
            # Do not deliver the warmup using the measured callback.
            expected["warmup"]="b"*64
            await bridge.process_next()
            await bridge.reply_to_app(warm["request_id"],"warm")
            started.clear(); accepted.clear(); done.clear(); peak=0
            begin = time.perf_counter()
            async def submit(i):
                content=f"actor-{i}"
                actor=hashlib.sha256(content.encode()).hexdigest()
                expected[content]=actor
                return await bridge.send_message(content,channel="npc-group",
                    idempotency_key=content,metadata={"source":"zalo-group",
                    "group_scope":"a"*64,"actor_role":"member","actor_scope":actor})
            requests=await asyncio.gather(*(submit(i) for i in range(count)))
            await bridge.start()
            await asyncio.wait_for(done.wait(),timeout=count*delay+30)
            # Synthetic independent replies must correlate with each request,
            # not the order of callback completion.
            await asyncio.gather(*(bridge.reply_to_app(r["request_id"],r["text"]) for r in reversed(requests)))
            for r in requests:
                assert (await bridge.get_message(r["request_id"]))["reply"]==r["text"]
            samples=sorted((t-begin)*1000 for t in accepted.values())
            return {"actors":count,"workers":workers,"injected_http_ms":delay*1000,
                "peak_callbacks":peak,"delivered":len(samples),"unique_replies":len(requests),
                "p50_ms":round(statistics.median(samples),1),
                "p95_ms":round(samples[math.ceil(.95*count)-1],1),
                "max_ms":round(samples[-1],1),
                "throughput_per_sec":round(count/(samples[-1]/1000),2)}
        finally:
            await bridge.close()


async def main():
    for count in (5,10,20):
        for workers in (1,4):
            print(json.dumps(await run_burst(count,workers,1.0)),flush=True)


if __name__=="__main__":
    asyncio.run(main())
