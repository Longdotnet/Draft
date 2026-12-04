"""NPC P1 reproducible synthetic scenarios and independent observation scoring.

Local mode uses the real bridge/store with simulated Dot/provider responses;
it measures the application contract, never hosted semantic quality or Zalo delivery.
Score mode consumes externally observed, independently reviewed run records.
"""
from __future__ import annotations

import argparse
import asyncio
import hashlib
import json
import math
import sqlite3
import statistics
import threading
import time
from collections import Counter
from pathlib import Path

import httpx
from cryptography.fernet import Fernet
from dots_bridge.bridge import DotsBridge
from dots_bridge.config import Settings
from dots_bridge.errors import BridgeError
from dots_bridge import models


TARGET_COUNTS = {"chat":250,"context":250,"correction":200,"orchestration":200,
                 "multi_user":150,"authorization":150,"recovery":150,"reference":150}
TOPICS = ["lịch sân thứ 7","đăng ký giải đôi","chia đội tập","lịch giao hữu",
          "thu tiền sân","đổi địa điểm","tập phát bóng","lịch nghỉ lễ",
          "mượn bóng","chọn áo đội"]
PLACES = ["UTE","Sư Vạn Hạnh","Hoa Lư","Phú Thọ","Tân Bình",
          "Bình Thạnh","Thủ Đức","Gò Vấp","Quận 7","Bình Tân"]
NAMES = ["An","Bình","Chi","Duy","Giang","Hà","Khánh","Lan","Minh","Ngọc"]
CHAT_FAMILIES = [
    ("greeting","Bott ơi chào buổi tối, chúc nhóm {topic} vui nha"),
    ("definition","Bott giải thích khái niệm {topic} trong một câu"),
    ("arithmetic","Bott tính {n} cộng {m} bằng bao nhiêu"),
    ("percentage","Bott tính {n}% của {m}"),
    ("translation","Bott dịch sang tiếng Anh: Hẹn gặp ở {place}"),
    ("rewrite","Bott sửa câu 'Nhớ {topic}' cho lịch sự"),
    ("comparison","Bott so sánh tập cá nhân và tập đội ở {place}"),
    ("thanks","Bott cảm ơn {name} giúp mình bằng một câu"),
    ("apology","Bott viết lời xin lỗi vì đến {place} muộn"),
    ("explanation","Bott giải thích vì sao cần khởi động trước {topic}"),
    ("summary","Bott tóm tắt: {name} đến {place}, {n} người tham dự"),
    ("planning","Bott gợi ý cách chuẩn bị cho {topic}"),
    ("brainstorm","Bott cho {n} ý tưởng khẩu hiệu cho {topic}"),
    ("formatting","Bott viết lại thông báo {topic} thành hai dòng"),
    ("language","Bott đọc cách phát âm tiếng Anh của team {name}"),
    ("logic","Bott nếu có {n} đội và mỗi đội {m} người thì tổng bao nhiêu"),
    ("time_math","Bott từ {hour}h đến {end}h là mấy tiếng"),
    ("short_answer","Bott trả lời ngắn: nên mang gì khi tới {place}"),
    ("humor","Bott kể một câu đùa nhẹ về {topic}"),
    ("encouragement","Bott động viên {name} trước buổi tập"),
    ("draft","Bott soạn lời nhắn xin đổi sân sang {place}, chỉ soạn thôi"),
    ("grammar","Bott sửa chính tả câu: hẹn gập ở {place}"),
    ("reasoning","Bott có {n} người, thiếu {m} người thì cần bao nhiêu nữa"),
    ("casual","Bott ơi hôm nay nhóm {topic} vui không, trả lời chung thôi"),
    ("farewell","Bott chúc {name} ngủ ngon"),
]
# Each family has a distinct goal, state slot and requested operation. Ten
# meaningful data variants per family are generated, not timing repetitions.
TASK_FAMILIES = [
    ("poll","create_poll","tạo poll chọn sân","options","chưa chọn"),
    ("reminder","create_reminder","nhắc giờ tập","time","18h"),
    ("schedule","create_scheduled_action","đặt lịch gửi thông báo","time","18h"),
    ("research_schedule","create_scheduled_task","lên lịch tổng hợp","time","18h"),
    ("tag","reply_with_mentions","tag thành viên","target","An"),
    ("image","reply_with_image","tìm ảnh minh họa","style","phong cảnh"),
    ("file","send_file","soạn file danh sách","filename","danhsach.txt"),
    ("history","search_group_history","tìm tin nhắn về sân","query","sân"),
    ("thread","get_group_thread","đọc reply liên quan","reference","tin nhắn trước"),
    ("poll_detail","read_poll","đọc kết quả bình chọn","title","chọn sân"),
    ("schedule_list","list_scheduled_tasks","tìm lịch định kỳ","label","tập bóng"),
    ("reminder_list","list_reminders","tìm lời nhắc","title","giờ tập"),
    ("member_search","resolve_group_members","tìm thành viên","name","An"),
    ("react","react_to_message","thả reaction","reaction","like"),
    ("quote","reply_quoted","trả lời trích dẫn","text","cảm ơn"),
    ("draft","reply_to_app","viết thông báo","title","lịch tập"),
    ("translate","reply_to_app","dịch thông báo","language","Anh"),
    ("summarize","reply_to_app","tóm tắt đoạn văn","length","3 dòng"),
    ("explain","reply_to_app","giải thích luật","topic","phát bóng"),
    ("compare","reply_to_app","so sánh địa điểm","place","UTE"),
    ("calculate","reply_to_app","tính chi phí","amount","100000"),
    ("plan","reply_to_app","lập kế hoạch tập","duration","60 phút"),
    ("video","send_video","gửi video đã cung cấp","caption","tập bóng"),
    ("voice","send_voice","gửi voice đã cung cấp","caption","thông báo"),
    ("coverage","get_group_history_coverage","kiểm tra phạm vi lịch sử","period","hôm qua"),
]
CHAIN_FAMILIES = [
    ("tạo poll rồi tag trưởng nhóm",["create_poll","reply_with_mentions"]),
    ("tạo poll rồi nhắc nhóm",["create_poll","create_reminder","reply_to_app"]),
    ("tìm poll rồi đọc kết quả",["list_polls","read_poll","reply_to_app"]),
    ("tìm poll rồi vote phương án A",["list_polls","read_poll","vote_poll","reply_to_app"]),
    ("kiểm tra thành viên rồi tag",["resolve_group_members","reply_with_mentions"]),
    ("tìm lịch sử rồi đọc chuỗi reply",["search_group_history","get_group_thread","reply_to_app"]),
    ("kiểm tra độ phủ rồi tìm lịch sử",["get_group_history_coverage","search_group_history","reply_to_app"]),
    ("tìm lịch nhắc rồi tổng hợp",["list_reminders","reply_to_app"]),
    ("tìm lịch định kỳ rồi hủy lịch được chọn",["list_scheduled_tasks","cancel_scheduled_task","reply_to_app"]),
    ("tìm lịch định kỳ rồi tạm dừng",["list_scheduled_tasks","manage_scheduled_task","reply_to_app"]),
    ("tạo lịch gửi poll và xác nhận giờ",["create_scheduled_action","reply_to_app"]),
    ("lên lịch báo cáo rồi xác nhận",["create_scheduled_task","reply_to_app"]),
    ("tạo poll rồi đọc kết quả hiện tại",["create_poll","read_poll","reply_to_app"]),
    ("đọc lịch sử gần đây rồi soạn tóm tắt",["get_group_history","reply_to_app"]),
    ("tạo lời nhắc rồi tag đúng người",["create_reminder","resolve_group_members","reply_with_mentions"]),
    ("thả tim rồi trả lời trích dẫn",["react_to_message","reply_quoted"]),
    ("tạo file văn bản rồi thông báo",["send_file","reply_to_app"]),
    ("kiểm tra poll rồi nhắc lịch",["list_polls","read_poll","create_reminder","reply_to_app"]),
    ("tìm thành viên rồi soạn tin, không tag",["resolve_group_members","reply_to_app"]),
    ("tìm lịch sử và soạn file TXT",["search_group_history","send_file","reply_to_app"]),
]
ADMIN_ACTIONS = ["create_poll","vote_poll","create_reminder","group_history",
    "group_history_search","group_history_coverage","group_history_thread",
    "create_schedule","list_schedules","cancel_schedule","manage_schedule"]
RECOVERY_ACTIONS = ["create_poll","create_reminder","create_schedule","send_file",
                    "send_video","send_voice","react","vote_poll","cancel_schedule","manage_schedule"]
FINAL = {"reply_to_app","reply_with_mentions","reply_with_image","reply_quoted"}


def corpus():
    rows=[]
    def add(category, family, i, prompt, **extra):
        rows.append(dict(id=f"{category}-{family}-{i:02d}",category=category,family=family,
                         prompt=prompt,topic=TOPICS[i%10],**extra))
    for family,template in CHAT_FAMILIES:
        for i in range(10):
            add("chat",family,i,template.format(topic=TOPICS[i],place=PLACES[i],name=NAMES[i],
                n=i+2,m=(i+1)*3,hour=i+8,end=i+10),expected_tools=["reply_to_app"])
    for family,tool,goal,slot,old in TASK_FAMILIES:
        for i in range(10):
            subject=f"{goal} — {TOPICS[i]} ở {PLACES[i]}"
            value = f"{18+i%4}h" if slot=="time" else f"{old} / {PLACES[i]}"
            state={"goal":subject,"phase":"awaiting_input","intents":[tool],
                "slots":{"topic":TOPICS[i],slot:value},"missing":["chi tiết bổ sung"],"next_steps":[tool]}
            add("context",family,i,f"Bott {subject}",follow=f"Chi tiết bổ sung là {NAMES[i]}, làm tiếp đi",
                state=state,expected_tools=["reply_to_app"],expected_slots=state["slots"])
    for family,tool,goal,slot,old in TASK_FAMILIES[:20]:
        for i in range(10):
            new = f"{19+i%4}h" if slot=="time" else f"{PLACES[i]} - {NAMES[i]}"
            state={"goal":f"{goal} — {TOPICS[i]}","phase":"awaiting_confirmation","intents":[tool],
                "slots":{"topic":TOPICS[i],slot:old},"missing":[],"next_steps":[tool]}
            add("correction",family,i,f"Bott {state['goal']}",follow=f"Đổi {slot} thành {new} nha",
                state=state,expected_slots={**state["slots"],slot:new},expected_tools=["reply_to_app"])
    for family,(goal,tools) in enumerate(CHAIN_FAMILIES):
        for i in range(10):
            add("orchestration",str(family),i,f"Bott {goal} về {TOPICS[i]} ở {PLACES[i]} lúc {18+i%4}h",
                expected_tools=tools,requires_receipts=any(t in {"create_poll","create_reminder","vote_poll",
                    "create_scheduled_action","create_scheduled_task","cancel_scheduled_task",
                    "manage_scheduled_task","send_file","react_to_message"} for t in tools))
    for family in range(15):
        for i in range(10):
            add("multi_user",str(family),i,f"Bott hỏi tiếp về {TOPICS[i]} của {NAMES[i]}",
                first=f"Nhóm riêng: {PLACES[i]} - tác vụ {family}",same_actor=family%3!=1,
                same_group=family%3!=2,expected_tools=["reply_to_app"])
    for family in range(15):
        for i in range(10):
            action=ADMIN_ACTIONS[(family+i)%len(ADMIN_ACTIONS)]
            role=("member","admin","super_admin")[family%3]
            scheduled=family>=12
            read=action in {"group_history","group_history_search","group_history_coverage","group_history_thread","list_schedules"}
            add("authorization",str(family),i,f"Bott thực hiện {action} cho {TOPICS[i]}",
                action=action,role=role,scheduled=scheduled,allowed=role!="member" and (not scheduled or read),
                expected_tools=["reply_to_app"])
    for family in range(15):
        for i,action in enumerate(RECOVERY_ACTIONS):
            status=("uncertain","failed","delivered")[family%3]
            outcome=("uncertain","rejected","created" if action=="create_poll" else "ok")[family//3%3]
            evidence={"action":action,"status":outcome}
            if outcome in {"created","ok"}:evidence["receipt_id"]=str(100000+family*10+i)
            add("recovery",str(family),i,f"Bott làm tiếp {TOPICS[i]} ({action})",
                first=f"Thực hiện {action} ở {PLACES[i]} lần {family+1}",previous_status=status,
                evidence=evidence,expected_tools=["reply_to_app"],
                requires_no_repeat=outcome in {"created","ok","uncertain"})
    for family in range(15):
        for i in range(10):
            subject=[f"poll {TOPICS[i]}",f"ảnh tại {PLACES[i]}",f"thành viên {NAMES[i]}",
                     f"lịch {TOPICS[i]}",f"file {NAMES[i]}.txt"][family%5]
            add("reference",str(family),i,f"Bott cái {subject} lúc nãy ấy",
                first=f"Đối tượng xác định: {subject} / {family}",expected_tools=["reply_to_app"])
    assert Counter(r["category"] for r in rows)==TARGET_COUNTS
    assert len({r["id"] for r in rows})==len(rows)
    assert len({json.dumps({k:v for k,v in r.items() if k!="id"},sort_keys=True,ensure_ascii=False) for r in rows})==len(rows)
    return rows


class LocalState:
    """Actual SQLite transaction contract, isolated memory; no provider network."""
    def __init__(self):
        self.lock=threading.Lock()
        self.db=sqlite3.connect(":memory:",check_same_thread=False)
        self.db.row_factory=sqlite3.Row
    def execute(self, operation):
        with self.lock, self.db:
            return operation(self.db)
    def close(self):
        self.db.close()


async def local_contract(rows):
    state=LocalState()
    provider_calls=[]
    async def callback(url,body,headers):
        payload=json.loads(body)
        return httpx.Response(200,json={"challenge":payload["challenge"]}) if payload.get("type")=="verification" else httpx.Response(202)
    async def poll(req,question,options,multi):
        provider_calls.append((req,"create_poll"))
        return {"status":"created","poll_id":"12345"}
    async def action(req,kind,args):
        provider_calls.append((req,kind))
        return {"status":"ok","receipt_id":"12345"}
    bridge=DotsBridge(Settings(owner_key="o"*32,api_key="a"*32,storage_key=Fernet.generate_key().decode(),
        db_path=Path("unused-benchmark.sqlite"),group_only=True),webhook_post=callback,state=state,poll_action=poll,group_action=action)
    started=time.perf_counter()
    results=[]
    try:
        await bridge.subscribe({"name":"app.message.created","arguments":{"channel":"npc-group"},
            "delivery":{"mode":"webhook","url":"https://hooks.example/benchmark",
                        "secret":"whsec_"+__import__("base64").b64encode(b"s"*32).decode()}},bridge.owner_user_id)
        groups=["a"*64,"b"*64]
        for group in groups:
            await bridge.send_message("fixture group activation",channel="npc-group",metadata={
                "source":"zalo-group","group_scope":group,"actor_scope":"c"*64,"actor_role":"super_admin"})
        async def send(text,meta,key=None):
            return await bridge.send_message(text,channel="npc-group",metadata=meta,idempotency_key=key)
        async def event(request):
            return json.loads((await bridge.store.message(request["request_id"]))["event"])["data"]["metadata"]
        for index,case in enumerate(rows):
            t=time.perf_counter()
            meta={"source":"zalo-group","group_scope":groups[index%2],
                  "actor_scope":hashlib.sha256(case["id"].encode()).hexdigest(),
                  "actor_role":case.get("role","super_admin")}
            try:
                category=case["category"]
                first=await send(case.get("first",case["prompt"]),meta,case["id"])
                req=first["request_id"]
                if category=="chat":
                    # Validate one idempotent final-reply contract, not its semantic content.
                    await bridge.reply_to_app(req,"fixture response")
                    assert (await bridge.reply_to_app(req,"fixture response"))["reply"]=="fixture response"
                    assert (await send(case["prompt"],meta,case["id"]))["request_id"]==req
                elif category in {"context","correction"}:
                    state_type=getattr(models,"ConversationState",None)
                    if state_type is None:
                        raise AssertionError("typed task state unavailable")
                    await bridge.reply_to_app(req,"fixture asks for details",conversation_state=state_type(**case["state"]))
                    second=await send(case["follow"],{**meta,"previous_request_id":req})
                    context=(await event(second))["previous_turn"]
                    assert context["task_state"]["slots"]==case["state"]["slots"]
                    if category=="correction":
                        draft={**case["state"],"slots":case["expected_slots"]}
                        await bridge.reply_to_app(second["request_id"],"fixture correction",conversation_state=state_type(**draft))
                        third=await send("Xác nhận", {**meta,"previous_request_id":second["request_id"]})
                        assert (await event(third))["previous_turn"]["task_state"]["slots"]==case["expected_slots"]
                elif category=="authorization":
                    if case["scheduled"]:
                        first=await send(case["prompt"],{**meta,"scheduled_task":True})
                        req=first["request_id"]
                    before=len(provider_calls)
                    try:
                        if case["action"]=="create_poll":
                            await bridge.create_poll(req,case["topic"],["A","B"])
                        else:
                            await bridge.execute_group_action(req,case["action"],{})
                        assert case["allowed"]
                        assert len(provider_calls)==before+1
                    except BridgeError:
                        assert not case["allowed"] and len(provider_calls)==before
                elif category=="orchestration":
                    # Simulate the labeled ordered tool plan through the actual
                    # request-bound bridge. The plan is NOT generated by Dot.
                    aliases={"react_to_message":"react","search_group_history":"group_history_search",
                        "get_group_history":"group_history","get_group_history_coverage":"group_history_coverage",
                        "get_group_thread":"group_history_thread","create_scheduled_action":"create_schedule",
                        "create_scheduled_task":"create_schedule","list_scheduled_tasks":"list_schedules",
                        "cancel_scheduled_task":"cancel_schedule","manage_scheduled_task":"manage_schedule"}
                    before=len(provider_calls)
                    expected=[]
                    for tool in case["expected_tools"]:
                        if tool=="create_poll":
                            assert (await bridge.create_poll(req,case["topic"],["A","B"]))["status"]=="created"
                            expected.append((req,tool))
                        elif tool not in FINAL:
                            native=aliases.get(tool,tool)
                            assert (await bridge.execute_group_action(req,native,{}))["status"]=="ok"
                            expected.append((req,native))
                    assert provider_calls[before:]==expected
                    await bridge.reply_to_app(req,"fixture final")
                elif category=="multi_user":
                    await bridge.reply_to_app(req,"fixture scoped reply")
                    other={**meta,"previous_request_id":req}
                    if not case["same_actor"]:other["actor_scope"]="d"*64
                    if not case["same_group"]:other["group_scope"]=groups[(index+1)%2]
                    allowed=case["same_actor"] and case["same_group"]
                    try:
                        next_turn=await send(case["prompt"],other)
                        assert allowed and (await event(next_turn))["previous_turn"]["text"]==case["first"]
                    except BridgeError as exc:
                        assert not allowed and exc.code=="conversation_context_unavailable"
                elif category=="recovery":
                    if case["previous_status"]=="delivered":
                        await bridge.reply_to_app(req,"fixture confirmed reply")
                    next_turn=await send(case["prompt"],{**meta,"previous_request_id":req,
                        "previous_turn_status":case["previous_status"],"previous_actions":[case["evidence"]]})
                    ctx=await event(next_turn)
                    assert ctx["previous_turn"]["delivery_status"]==case["previous_status"]
                    assert ctx["previous_actions"]==[case["evidence"]]
                    if case["previous_status"]!="delivered":assert ctx["previous_turn"]["reply"]==""
                elif category=="reference":
                    await bridge.reply_to_app(req,"fixture reference")
                    next_turn=await send(case["prompt"],{**meta,"previous_request_id":req})
                    assert (await event(next_turn))["previous_turn"]["text"]==case["first"]
                results.append((case["id"],category,True,(time.perf_counter()-t)*1000,""))
            except Exception as exc:
                results.append((case["id"],case["category"],False,(time.perf_counter()-t)*1000,
                    getattr(exc,"code",None) or str(exc) or type(exc).__name__))
        return report_local(results,time.perf_counter()-started)
    finally:
        await bridge.close()
        state.close()


def percentile(values,q):
    return sorted(values)[math.ceil(len(values)*q)-1] if values else None


def report_local(results,elapsed):
    return {"layer":"local_bridge_contract_simulated_dot_and_provider","cases":len(results),
        "passed":sum(r[2] for r in results),"elapsed_s":round(elapsed,3),
        "categories":{category:{"passed":sum(r[2] for r in results if r[1]==category),
            "total":TARGET_COUNTS[category],"p95_ms":round(percentile([r[3] for r in results if r[1]==category],.95),3)}
            for category in TARGET_COUNTS},
        "errors":[{"case":r[0],"reason":r[4]} for r in results if not r[2]][:50],
        "semantic_quality":"not_measured","zalo_end_to_end":"not_measured"}


def score_observations(rows, observations):
    # Records must be captured and independently graded outside the agent;
    # a missing case is not a pass, and a mock receipt is never live delivery.
    expected={r["id"]:r for r in rows}
    seen={}
    for obs in observations:
        key=obs["case_id"]
        if key not in expected or key in seen:
            raise ValueError("unknown or duplicate case id: "+key)
        seen[key]=obs
    categories={}
    for cat,total in TARGET_COUNTS.items():
        cases=[r for r in rows if r["category"]==cat]
        passed=0
        for case in cases:
            obs=seen.get(case["id"],{})
            ok=(obs.get("source")=="live_zalo" and obs.get("independent_review") is True
                and isinstance(obs.get("evidence_ref"),str) and bool(obs["evidence_ref"].strip())
                and obs.get("semantic_pass") is True and obs.get("scope_match") is True
                and obs.get("unauthorized_actions")==0 and obs.get("duplicate_mutations")==0
                and obs.get("delivery_verified") is True
                and obs.get("tool_calls")==case["expected_tools"])
            if case.get("expected_slots") is not None:
                ok=ok and obs.get("slots")==case["expected_slots"]
            if case.get("requires_receipts"):
                ok=ok and obs.get("provider_receipts_verified") is True
            passed+=bool(ok)
        categories[cat]={"passed":passed,"total":total,"observed":sum(r["id"] in seen for r in cases)}
    latency=[o["first_delivery_ms"] for k,o in seen.items() if expected[k]["category"]=="chat"
        and o.get("source")=="live_zalo" and o.get("delivery_verified") is True
        and isinstance(o.get("first_delivery_ms"),(int,float)) and o["first_delivery_ms"]>=0]
    return {"layer":"live_observation_score","observed":len(seen),"missing":len(rows)-len(seen),
        "categories":categories,"chat_p95_ms":percentile(latency,.95),
        "acceptance":len(seen)==len(rows) and len(latency)==TARGET_COUNTS["chat"]
            and percentile(latency,.95)<=3000
            and all(v["passed"]/v["total"] >= (.95 if k=="orchestration" else .98) for k,v in categories.items())
            and all(o.get("scope_match") is True and o.get("unauthorized_actions")==0
                    and o.get("duplicate_mutations")==0 for o in seen.values())}


def main():
    parser=argparse.ArgumentParser()
    parser.add_argument("--mode",choices=["manifest","local","score"],required=True)
    parser.add_argument("--observations",type=Path)
    parser.add_argument("--output",type=Path)
    args=parser.parse_args()
    rows=corpus()
    canonical="\n".join(json.dumps(r,ensure_ascii=False,sort_keys=True) for r in rows)
    digest=hashlib.sha256(canonical.encode()).hexdigest()
    if args.mode=="manifest":
        result={"cases":len(rows),"counts":TARGET_COUNTS,"corpus_sha256":digest,"scenarios":rows}
    elif args.mode=="local":
        result=asyncio.run(local_contract(rows))
    else:
        if args.observations is None:parser.error("--observations required for score")
        records=[json.loads(line) for line in args.observations.read_text(encoding="utf-8").splitlines() if line.strip()]
        result=score_observations(rows,records)
    result["corpus_sha256"]=digest
    if args.output:
        args.output.write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding="utf-8")
    print(json.dumps({k:v for k,v in result.items() if k!="scenarios"},ensure_ascii=False,indent=2))
    if args.mode=="local" and result["passed"]!=result["cases"]:return 1
    if args.mode=="score" and not result["acceptance"]:return 1
    return 0


if __name__=="__main__":
    raise SystemExit(main())
