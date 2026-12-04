import assert from "node:assert/strict";
import { performance } from "node:perf_hooks";
import { npcDotSettings, selectNpcDotEvent } from "../src/npcDotRouting.js";

// Frozen, labeled synthetic continuation corpus. This measures candidate
// routing only; Draft's scoped lease and ACL are independent acceptance gates.
const config = npcDotSettings({NPC_DOT_ENABLED:"true", NPC_DOT_ACCOUNT_ID:"100",
  NPC_DOT_OWNER_ID:"101", NPC_DOT_DYNAMIC_ACCESS:"true", NPC_DOT_STRICT_GROUP:"true"});
const common = {accountId:"100", botId:"100", threadId:"200", senderId:"102",
  messageId:"300", isSelf:false, kind:"group" as const, trackedGroup:true};
type Kind = "continuation" | "explicit" | "none";
type Case = {text:string; expected:Kind; category:string; overrides?: Partial<Parameters<typeof selectNpcDotEvent>[0]>};
const cases:Case[] = [];
function add(category:string, expected:Kind, texts:string[]) {
  for (const text of texts) cases.push({text,expected,category});
}
add("correction","continuation",[
  "đổi giờ thành 8h nha", "doi gio thanh 8h nha", "ĐỔI THỜI GIAN THÀNH 19H",
  "đổi ngày thành thứ 7", "đổi tiêu đề thành Sân bóng", "sửa giờ thành 20h",
  "sua tieu de thanh San moi", "đổi thành phương án B", "sửa lại đoạn cuối",
  "không phải ảnh đó", "khong phai anh do", "ý tui là ảnh phong cảnh",
  "cho thêm 5 cái nữa", "cho them 2 lua chon nua", "thêm 3 phương án nữa",
  "bớt 1 lựa chọn đi", "giảm xuống còn 3 cái", "đổi sang ảnh khác đi",
  "đổi ảnh khác đi", "thay giờ bằng 19h", "thay tieu de bang San thu 7",
]);
add("reference","continuation",[
  "cái lúc nãy ấy", "cai luc nay ay", "cái ảnh lúc nãy", "cái poll lúc nãy",
  "còn cái lúc trước", "còn phần thứ hai", "vậy thì giải thích thêm",
  "thế còn phương án B", "giống lần trước", "giong lan truoc",
  "làm giống hôm qua", "lam giong hom qua",
]);
add("resume","continuation",[
  "làm tiếp đi", "lam tiep di", "tiếp tục", "tiep tuc", "thử lại nhé",
  "thu lai nhe", "giải thích thêm", "giai thich them", "nói rõ hơn",
  "nói tiếp", "ví dụ nữa", "vi du nua", "retry", "try again",
  "bỏ hết làm lại", "bo het lam lai", "thôi khỏi tạo poll nữa",
  "thoi khoi tao poll nua", "thôi khỏi gửi ảnh nữa",
]);
add("ambient","none",[
  "ok", "ừ", "được", "ừ tạo đi", "đúng rồi", "tối nay đi ăn không",
  "18h nha", "UTE với Sư Vạn Hạnh", "đổi tiền ở đâu", "đổi sân rồi",
  "đổi giờ tập rồi", "đổi giờ học không", "sửa xe ở đâu", "cho thêm đá",
  "cho thêm 5 người vào đội", "thêm bạn Long vào đội", "bớt ăn cay",
  "giảm giá hôm nay", "thay áo đi", "thay giờ tập rồi",
  "cái lúc nãy mình nói với Long", "cái ảnh lúc nãy đẹp", "cái poll lúc nãy có ai vote chưa",
  "giống lần trước ghê", "làm giống hôm qua rồi", "thôi khỏi đi ăn",
  "thôi khỏi tạo tài khoản", "thôi khỏi gửi đồ", "Bott đã gửi ảnh",
  "Bott nói chuyện với Long", "hôm qua NPC trả lời chậm", "Long nhắn Bott đi",
]);
add("explicit","explicit",[
  "Bott ơi đổi giờ thành 8h", "Bott hãy tạo poll rồi tag trưởng nhóm",
  "/npc bỏ hết làm lại", "/dot ừ tạo đi", "Bott gửi ảnh khác đi",
  "Bott ơi UTE với Sư Vạn Hạnh", "Bott: cái lúc nãy ấy",
]);
for (const text of ["đổi giờ thành 8h nha","cho thêm 5 cái nữa","làm tiếp đi","cái lúc nãy ấy"]) {
  cases.push({text,expected:"none",category:"boundary",overrides:{repliesToOther:true}});
  cases.push({text,expected:"none",category:"boundary",overrides:{mentions:[{uid:"999",pos:0,len:2}]}});
  cases.push({text,expected:"none",category:"boundary",overrides:{isSelf:true}});
  cases.push({text,expected:"none",category:"boundary",overrides:{accountId:"999"}});
  cases.push({text,expected:"explicit",category:"boundary",overrides:{repliesToBot:true}});
}
const runCase = (c:Case):Kind => {
  const result = selectNpcDotEvent({...common,content:c.text,...c.overrides},config);
  return !result?"none":result.continuation?"continuation":"explicit";
};
const results=cases.map(c=>({...c,actual:runCase(c)}));
const errors=results.filter(c=>c.expected!==c.actual);
const positives=results.filter(c=>c.expected!=="none");
const negatives=results.filter(c=>c.expected==="none");
const tp=positives.filter(c=>c.actual!=="none").length;
const fp=negatives.filter(c=>c.actual!=="none").length;
const recall=tp/positives.length, precision=tp/(tp+fp);
const samples:number[]=[];
function batch() {
  const start=performance.now();
  for(let n=0;n<50;n++) for(const c of cases) runCase(c);
  return (performance.now()-start)*1000/(50*cases.length);
}
for(let i=0;i<15;i++) batch();
for(let i=0;i<100;i++) samples.push(batch());
samples.sort((a,b)=>a-b);
const categories=Object.fromEntries([...new Set(cases.map(c=>c.category))].map(category=>{
  const rows=results.filter(c=>c.category===category);
  return [category,{passed:rows.filter(c=>c.actual===c.expected).length,total:rows.length}];
}));
console.log(JSON.stringify({cases:cases.length,passed:cases.length-errors.length,precision,recall,
  fp,fn:positives.length-tp,categories,p95Us:samples[94],evaluations:100*50*cases.length,errors},null,2));
if(process.argv.includes("--gate")){
  assert.equal(errors.length,0,"P1 continuation routing regression");
  assert.ok(samples[94]!<100,"routing batch-average p95 exceeds 100us/message");
}
