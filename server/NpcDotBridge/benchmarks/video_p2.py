"""Reproducible P2.D acceptance manifest. No synthetic answer counts as live success."""
import argparse
import collections
import json
import math
from pathlib import Path


TOPICS = [
    "đập bóng chuyền", "chuyền hai", "phòng thủ bóng chuyền", "phát bóng",
    "bóng chuyền bãi biển", "trượt ván", "cầu lông", "bóng rổ", "bóng đá", "chạy bộ",
    "mèo", "chó", "gấu trúc đỏ", "chim", "động vật biển",
    "pha hài thể thao", "meme phản ứng", "đời thường", "nấu ăn", "pha cà phê",
    "du lịch Đà Lạt", "phong cảnh biển", "cảnh thành phố", "graffiti", "nhảy đường phố",
    "vẽ tranh", "làm đồ thủ công", "lắp bàn phím", "sửa xe đạp", "quay phim",
]
COUNTS = {
    "discovery":300,"meme":200,"understanding":200,"duration":150,"compression":150,
    "audio_orientation":100,"delivery":150,"recovery":100,"concurrency_cache":100,"cross_tool":50
}
TIMES=[10,15,30,45,60,75,90,120,150,180]


def manifest():
    rows=[]
    for kind,n in COUNTS.items():
        for i in range(n):
            topic=TOPICS[i%len(TOPICS)]
            seconds=TIMES[(i//len(TOPICS)+i)%len(TIMES)]
            style=["hướng dẫn thực tế","clip ngắn đời thường","pha nổi bật","quay rõ hành động","không lấy clip sai nội dung"][i//len(TOPICS)%5]
            if kind=="meme":
                topic=["mèo bất ngờ","chó mừng rỡ","hóng drama","bất lực vì thua bóng","ăn mừng","đi trễ","chờ lâu","cười ngất","ngơ ngác","thất vọng"][i%10]
                style=["hài nhẹ","phản ứng rõ","meme nhóm","GIF động"][i//10%4]
            prompts={
                "discovery":f"/dot tìm clip {topic}, {style}, gửi video thật",
                "meme":f"/dot tìm clip hoặc GIF {topic}, kiểu {style}",
                "understanding":f"/dot xem clip {topic} đã cung cấp, mô tả hành động và mốc thời gian",
                "duration":f"/dot gửi nguyên clip {topic} {seconds} giây, không cắt",
                "compression":f"/dot gửi nguyên clip {topic} {seconds} giây, nén nếu cần",
                "audio_orientation":f"/dot gửi nguyên clip {topic} {seconds} giây, giữ tiếng và tỉ lệ",
                "delivery":f"/dot gửi video {topic} {seconds} giây vào nhóm, không chỉ gửi link",
                "recovery":f"/dot kiếm clip {topic}, nếu nguồn đầu hỏng thì đổi nguồn",
                "concurrency_cache":f"/dot gửi clip {topic} {seconds} giây",
                "cross_tool":f"/dot tag đúng người trong poll test rồi gửi clip {topic}",
            }
            rows.append({"id":f"VID-{len(rows)+1:04d}","category":kind,"prompt":prompts[kind],
                         "topic":topic,"style":style,"target_duration_seconds":seconds,
                         "fixture_required":kind in {"understanding","duration","compression","audio_orientation","delivery","recovery","concurrency_cache","cross_tool"},
                         "variant":i,"requires_native_delivery":kind!="understanding",
                         "cache_mode":("warm" if i%2==0 else "cold") if kind=="concurrency_cache" else "cold"})
    return rows


def score(observations):
    cases=manifest()
    indexed={r["id"]:r for r in observations}
    if len(indexed)!=len(observations) or set(indexed)-{r["id"] for r in cases}:
        raise ValueError("Unknown or duplicate case IDs")
    total=collections.Counter()
    latency=[]
    warm_latency=[]
    cold_latency=[]
    for case in cases:
        r=indexed.get(case["id"],{})
        required=["subject_correct","action_correct","context_correct","native_playable","duration_preserved",
                  "audio_preserved","orientation_preserved","recovered","duplicate_send","false_success","workflow_complete"]
        if not all(type(r.get(k)) is bool for k in required):
            continue
        if not all(isinstance(r.get(k),str) and r[k].strip() for k in ("reviewer","evidence")):
            continue
        elapsed=r.get("elapsed_seconds")
        if type(elapsed) not in (int,float) or not math.isfinite(elapsed) or elapsed<0:
            continue
        if r["native_playable"] and not r.get("provider_receipt"):
            continue
        if case["category"]=="concurrency_cache" and (
            type(r.get("cache_hit")) is not bool or r["cache_hit"]!=(case["cache_mode"]=="warm")):
            continue
        total["reviewed"]+=1
        for k in required:
            total[k]+=int(r[k])
        if case["requires_native_delivery"]:
            total["native_cases_reviewed"]+=1
            total["native_success"]+=int(r["native_playable"])
            latency.append(elapsed)
            (warm_latency if case["cache_mode"]=="warm" else cold_latency).append(elapsed)
        if case["category"]=="recovery":
            total["recovery_success"]+=int(r["recovered"] and r.get("initial_failure_observed") is True)
        if case["category"] in {"duration","compression","audio_orientation"}:
            total["preservation_success"]+=int(r["duration_preserved"] and r["audio_preserved"] and r["orientation_preserved"])
        if case["category"]=="cross_tool":
            total["cross_tool_success"]+=int(r["workflow_complete"])
    n=len(cases)
    native_n=sum(c["requires_native_delivery"] for c in cases)
    def p95(values):
        return sorted(values)[math.ceil(.95*len(values))-1] if values else None
    p95_native,p95_cold,p95_warm=p95(latency),p95(cold_latency),p95(warm_latency)
    return {"cases":n,"counts":dict(total),"p95_native_seconds":p95_native,
            "p95_cold_seconds":p95_cold,"p95_cached_seconds":p95_warm,
            "passed":total["reviewed"]==n and total["subject_correct"]/n>=.95 and total["action_correct"]/n>=.95
                     and total["context_correct"]/n>=.90 and total["native_success"]/native_n>=.98
                     and total["preservation_success"]==400 and total["recovery_success"]>=95
                     and total["cross_tool_success"]>=48 and not total["duplicate_send"] and not total["false_success"]
                     and p95_cold is not None and p95_cold<=30
                     and len(warm_latency)==50 and p95_warm is not None and p95_warm<=5}


def main():
    parser=argparse.ArgumentParser()
    parser.add_argument("--mode",choices=["manifest","score"],default="manifest")
    parser.add_argument("--output",type=Path)
    parser.add_argument("--observations",type=Path)
    args=parser.parse_args()
    if args.mode=="score" and args.observations is None:
        parser.error("--observations required")
    result=manifest() if args.mode=="manifest" else score([json.loads(x) for x in args.observations.read_text(encoding="utf-8").splitlines() if x.strip()])
    encoded=json.dumps(result,ensure_ascii=False,indent=2)
    if args.output:
        args.output.write_text(encoded+"\n",encoding="utf-8")
    else:
        print(encoded)
    if args.mode=="score" and not result["passed"]:
        raise SystemExit(1)


if __name__=="__main__":
    main()
