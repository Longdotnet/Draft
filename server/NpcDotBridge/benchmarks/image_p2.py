"""P2 transport comparison and independent live image-quality acceptance.

Run with PYTHONPATH=server/NpcDotBridge/src from the repository root.
Transport fixtures exercise real downloader code with mock HTTP; live manifest
requires real images and external review, not simulated model answers.
"""
import argparse
import asyncio
import base64
import json
import math
import subprocess
from pathlib import Path

import httpx

from dots_bridge.errors import BridgeError
from dots_bridge.npc_photo import read_candidate_photo


HOSTS = ["images.unsplash.com", "upload.wikimedia.org", "i.imgur.com", "raw.githubusercontent.com",
         "cdn.openai.com", "images.ctfassets.net", "i.pinimg.com", "kenh14cdn.com", "cafefcdn.com",
         "gamek.mediacdn.vn", "cdn2.fptshop.com.vn", "encrypted-tbn0.gstatic.com"]
PNG = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a1X0AAAAASUVORK5CYII=")
FORMATS = [("png", "image/png", PNG, True), ("alias", "image/x-png", PNG, True),
           ("binary", "application/octet-stream", PNG, True), ("no_header", "", PNG, True),
           ("fake_image", "image/png", b"<html>bad</html>", False)]
ROUTES = ("direct", "public_redirect", "private_redirect", "oversize", "unavailable")


def baseline_downloader(revision):
    source = subprocess.check_output(["git", "show", f"{revision}:server/NpcDotBridge/src/dots_bridge/npc_photo.py"])
    namespace = {"__name__": "dots_bridge._image_baseline", "__package__": "dots_bridge"}
    exec(compile(source, "baseline/npc_photo.py", "exec"), namespace)
    return namespace["read_candidate_photo"]


async def transport_benchmark(downloader):
    totals = {"pass": 0, "cases": 0, "expected_valid": 0, "valid_accepted": 0, "invalid_accepted": 0}
    for host in HOSTS:
        source = f"https://{host}/" + ("kftzwdyauwt9/" if host == "images.ctfassets.net" else "") + "fixture.png"
        for _, mime, body, valid_format in FORMATS:
            for route in ROUTES:
                expected = valid_format and route in ("direct", "public_redirect")
                def handler(req):
                    headers = {"Content-Type": mime} if mime else {}
                    if str(req.url) == source:
                        if route == "public_redirect":
                            return httpx.Response(302, headers={"Location": "https://i.pinimg.com/redirected.png"})
                        if route == "private_redirect":
                            return httpx.Response(302, headers={"Location": "https://127.0.0.1/secret.png"})
                        if route == "oversize":
                            headers["Content-Length"] = str(4 * 1024 * 1024 + 1)
                        if route == "unavailable":
                            return httpx.Response(404)
                    return httpx.Response(200, content=body, headers=headers)
                try:
                    data, actual = await downloader(source, transport=httpx.MockTransport(handler))
                    accepted = data == PNG and actual == "image/png"
                    # Any successful call on invalid input counts as unsafe, even with unexpected bytes.
                    succeeded = True
                except BridgeError:
                    accepted = succeeded = False
                totals["cases"] += 1
                totals["expected_valid"] += int(expected)
                totals["valid_accepted"] += int(expected and accepted)
                totals["invalid_accepted"] += int(not expected and succeeded)
                totals["pass"] += int(accepted if expected else not succeeded)
    return totals


# Fifty distinct subject/style targets, six conversational forms each. This is
# a parameterized acceptance manifest, not 300 independently sampled real chats.
TARGETS = {
    "portrait": [("phụ nữ Việt Nam trưởng thành", "ảnh đời thường ngoài phố"), ("phụ nữ trưởng thành mặc áo dài", "ánh sáng tự nhiên"), ("người đàn ông trưởng thành", "chân dung candid"), ("phụ nữ trưởng thành", "phong cách streetwear"), ("vận động viên nữ trưởng thành", "ảnh thể thao năng động")],
    "meme": [("mèo ngạc nhiên", "meme vui"), ("chó biểu cảm", "meme reaction"), ("gấu trúc", "meme hài hước"), ("bóng chuyền", "meme thể thao"), ("máy tính", "meme công nghệ")],
    "anime": [("mèo", "minh họa anime"), ("thành phố đêm", "anime neon"), ("núi tuyết", "anime phong cảnh"), ("rồng", "minh họa fantasy"), ("nhân vật trưởng thành chơi bóng chuyền", "minh họa anime")],
    "sport": [("bóng chuyền trong nhà", "ảnh thi đấu"), ("trượt ván", "ảnh hành động đường phố"), ("bóng đá", "ảnh sân cỏ"), ("cầu lông", "ảnh thi đấu trong nhà"), ("bóng rổ", "ảnh ném bóng")],
    "landscape": [("Đà Lạt", "phong cảnh sương sớm"), ("Hạ Long", "ảnh vịnh ban ngày"), ("núi Phú Sĩ", "phong cảnh mùa xuân"), ("sa mạc", "ảnh hoàng hôn"), ("bãi biển", "ảnh bình minh")],
    "product": [("giày bóng chuyền", "ảnh sản phẩm rõ đế"), ("bàn phím cơ", "ảnh cận cảnh"), ("máy ảnh", "ảnh sản phẩm"), ("bình nước thể thao", "ảnh đời thường"), ("tai nghe", "ảnh sản phẩm nền sáng")],
    "animal": [("gấu trúc đỏ", "ảnh động vật tự nhiên"), ("mèo cam", "ảnh đời thường"), ("chim bói cá", "ảnh cận cảnh"), ("rùa biển", "ảnh dưới nước"), ("chó corgi", "ảnh ngoài trời")],
    "food": [("bánh mì Việt Nam", "ảnh món ăn đời thường"), ("phở bò", "ảnh tô phở thực tế"), ("cà phê sữa đá", "ảnh trong quán"), ("bánh xèo", "ảnh món ăn"), ("sushi", "ảnh cận cảnh")],
    "architecture": [("nhà thờ Đức Bà Sài Gòn", "ảnh kiến trúc"), ("chợ Bến Thành", "ảnh đường phố"), ("cầu Rồng Đà Nẵng", "ảnh ban đêm"), ("nhà gỗ", "ảnh kiến trúc nông thôn"), ("nhà ga", "ảnh nội thất hiện đại")],
    "art": [("graffiti đường phố", "ảnh bích họa nhiều màu"), ("tranh màu nước", "phong cảnh"), ("tượng điêu khắc", "ảnh triển lãm"), ("poster bóng chuyền", "thiết kế đồ họa"), ("tranh sơn dầu", "phong cảnh làng quê")],
}


def manifest():
    cases = []
    for category, targets in TARGETS.items():
        for subject, style in targets:
            prompts = [
                [f"Bott gửi ảnh {subject}, {style} đi"],
                [f"Kiếm hình {subject} kiểu {style} nha"],
                [f"Có hình {subject} nào đẹp không, lấy {style}"],
                [f"Tìm ảnh {subject}", f"Không, đổi sang {style} nha"],
                [f"Gửi ảnh {subject}, {style}; đừng chỉ lấy ảnh kho chung chung"],
                [f"Gửi hình {subject} kiểu {style}; nếu nguồn đầu không tải được thì kiếm nguồn khác"],
            ]
            for variant, turns in enumerate(prompts):
                cases.append({"id": f"IMG-{len(cases)+1:03d}", "category": category, "turns": turns,
                              "subject": subject, "style": style, "recovery_case": variant == 5})
    return cases


def score(observations):
    cases = manifest()
    indexed = {row["id"]: row for row in observations}
    expected_ids = {case["id"] for case in cases}
    if len(indexed) != len(observations) or set(indexed) - expected_ids:
        raise ValueError("duplicate or unknown observation IDs")
    totals = {"cases": len(cases), "reviewed": 0, "subject_correct": 0, "style_correct": 0,
              "delivered": 0, "recovery_cases": 0, "recovered": 0, "wrong_image": 0}
    latency = []
    domains = set()
    for case in cases:
        row = indexed.get(case["id"], {})
        totals["recovery_cases"] += int(case["recovery_case"])
        if not all(isinstance(row.get(key), str) and row[key].strip() for key in ("reviewer", "evidence", "source_domain")):
            continue
        if not all(type(row.get(key)) is bool for key in ("subject_correct", "style_correct", "image_delivered")):
            continue
        elapsed = row.get("elapsed_seconds")
        if type(elapsed) not in (int, float) or not math.isfinite(elapsed) or elapsed < 0:
            continue
        if row["image_delivered"] and not row.get("provider_receipt"):
            continue
        totals["reviewed"] += 1
        for key in ("subject_correct", "style_correct"):
            totals[key] += int(row[key] and row["image_delivered"])
        totals["delivered"] += int(row["image_delivered"])
        totals["wrong_image"] += int(row["image_delivered"] and not (row["subject_correct"] and row["style_correct"]))
        if row["image_delivered"]:
            domains.add(row["source_domain"])
        latency.append(elapsed)
        if case["recovery_case"] and row.get("initial_failure_observed") is True and row.get("alternative_used") is True:
            totals["recovered"] += int(row["image_delivered"] and row["subject_correct"] and row["style_correct"])
    n = totals["cases"]
    totals["source_domains"] = sorted(domains)
    totals["p95_seconds"] = sorted(latency)[math.ceil(.95*len(latency))-1] if latency else None
    totals["passed"] = (totals["reviewed"] == n and totals["subject_correct"]/n >= .95 and
                        totals["style_correct"]/n >= .90 and totals["delivered"]/n >= .98 and
                        totals["recovered"]/totals["recovery_cases"] >= .95 and
                        totals["wrong_image"]/n <= .05 and len(domains) >= 3 and totals["p95_seconds"] <= 15)
    return totals


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--mode", choices=["transport", "manifest", "score"], default="transport")
    parser.add_argument("--baseline", default="2896d79")
    parser.add_argument("--output", type=Path)
    parser.add_argument("--observations", type=Path)
    args = parser.parse_args()
    if args.mode == "transport":
        output = {"baseline": asyncio.run(transport_benchmark(baseline_downloader(args.baseline))),
                  "current": asyncio.run(transport_benchmark(read_candidate_photo))}
    elif args.mode == "manifest":
        output = manifest()
    else:
        if args.observations is None:
            parser.error("--observations required")
        output = score([json.loads(line) for line in args.observations.read_text(encoding="utf-8").splitlines() if line.strip()])
    encoded = json.dumps(output, ensure_ascii=False, indent=2)
    if args.output:
        args.output.write_text(encoded+"\n", encoding="utf-8")
    else:
        print(encoded)
    if args.mode == "transport" and output["current"]["pass"] != output["current"]["cases"]:
        raise SystemExit(1)
    if args.mode == "score" and not output["passed"]:
        raise SystemExit(1)


if __name__ == "__main__":
    main()
