"""Live retrieval diagnostic, NOT the 1,500-case semantic acceptance score."""
import argparse
import asyncio
import json
import math
from pathlib import Path
import time

from dots_bridge.media_discovery import search_media

QUERIES = [
    ("volleyball spike", "video"), ("volleyball training", "video"),
    ("volleyball serve", "video"), ("basketball free throw", "video"),
    ("badminton smash", "video"), ("skateboard kickflip", "video"),
    ("coffee brewing", "video"), ("cat reaction", "video"),
    ("cat reaction", "gif"), ("cat", "gif"),
    ("đập bóng chuyền", "video"), ("mèo bất ngờ", "gif"),
]


async def probe():
    rows = []
    # Sequential requests for a small diagnostic; do not load test third-party APIs.
    for query, kind in QUERIES:
        for strategy in ("commons_only", "commons_and_peertube"):
            t = time.monotonic()
            result = await search_media(query, kind, 8, brave_key="", giphy_key="",
                                        pexels_key="", peertube_enabled=strategy!="commons_only")
            rows.append({"query":query,"kind":kind,"strategy":strategy,
                         "elapsed_seconds":round(time.monotonic()-t,3),
                         "status":result["status"],"attempts":result["attempts"],
                         "candidates":[{k:r[k] for k in ("provider","provider_rank","title","source_page",
                                         "duration_seconds","license","bytes") if k in r}
                                       | {"direct":bool(r.get("media_url"))}
                                       for r in result["candidates"]],
                         "semantic_review":"not_reviewed","native_delivery":"not_tested"})
    summary = {}
    for strategy in ("commons_only", "commons_and_peertube"):
        subset = [r for r in rows if r["strategy"]==strategy]
        video = [r for r in subset if r["kind"]=="video"]
        times = sorted(r["elapsed_seconds"] for r in video)
        summary[strategy] = {"video_queries":len(video),
            "video_queries_with_direct_candidates":sum(any(c["direct"] for c in r["candidates"]) for r in video),
            "gif_queries":sum(r["kind"]=="gif" for r in subset),
            "gif_queries_with_direct_candidates":sum(r["kind"]=="gif" and any(c["direct"] for c in r["candidates"]) for r in subset),
            "p95_video_search_seconds":times[math.ceil(.95*len(times))-1]}
    return {"scope":"retrieval only; no semantic or delivery score","summary":summary,"rows":rows}


if __name__=="__main__":
    p=argparse.ArgumentParser()
    p.add_argument("--output",type=Path,required=True)
    args=p.parse_args()
    result=asyncio.run(probe())
    args.output.write_text(json.dumps(result,ensure_ascii=False,indent=2)+"\n",encoding="utf-8")
    print(json.dumps(result["summary"],ensure_ascii=True,indent=2))
