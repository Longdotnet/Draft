import { performance } from "node:perf_hooks";
import assert from "node:assert/strict";
import { npcDotSettings, selectNpcDotEvent } from "../src/npcDotRouting.js";

// Labeled synthetic acceptance corpus; not a sample of production traffic.
// Evaluate candidate selection, not authorization or end-to-end AI latency.
const config=npcDotSettings({NPC_DOT_ENABLED:"true",NPC_DOT_ACCOUNT_ID:"100",
  NPC_DOT_OWNER_ID:"101",NPC_DOT_DYNAMIC_ACCESS:"true",NPC_DOT_STRICT_GROUP:"true"});
const common={accountId:"100",botId:"100",threadId:"200",senderId:"102",messageId:"300",
  isSelf:false,kind:"group" as const,trackedGroup:true};
const positives=[
  "Bott hãy phân tích tâm lí học hành vi của Long từ đầu tới giờ",
  "Bott tìm ảnh giúp mình", "Bott giải thích SQL là gì", "Bott gửi ảnh gái xinh đi",
  "Bot tạo poll cho nhóm", "NPC lập lịch nhắc mình", "Bott tổng hợp tin nhắn hôm nay",
  "Bott tag Long đi", "Bott giúp tui tag mn", "Bott ơi, alo", "Hello, Bott!",
  "Bott hãy giúp mình tìm tài liệu", "Bott giúp em làm bài này", "Bott cho mình hỏi một chút",
  "Bott có thể đọc ảnh này không", "Bott biết gì về PostgreSQL?", "Bott trả lời câu này",
  "Bott dịch đoạn này sang tiếng Anh", "Bott viết email", "Bott sửa đoạn code này",
  "Bott kiểm tra giúp", "Bott tính 12 chia 3", "Bott so sánh hai bản",
  "Bott đọc lịch sử nhóm", "Bott liệt kê thành viên", "Bott nhắc mọi người",
  "Bott gửi voice đi", "Bott bình chọn phương án A", "Bott kể chuyện đi",
  "Bott hãy làm một bài thơ", "Bott tư vấn giúp mình", "Bott vẽ hình mèo",
  "Bott cho tui xem ảnh", "Bott làm được gì?", "Bott đang dùng database gì?",
  "Bott sao chưa trả lời?", "Bott này là gì?", "Bott 1+1 bằng mấy?",
  "Bott phân tích giúp tui với", "Bott nhớ nhắc mình lúc 8h",
  "Bott hay phan tich giup minh", "bott tim anh di", "BOT GIẢI THÍCH ĐI",
  "Bott, phân tích giúp mình", "Bott: research this", "NPC please summarize this",
  "Bot can you help me?", "Bott tell me a joke", "Bott what is SQLite?",
  "Bott ơi xem giúp", "/dot phân tích giúp mình", "/npc gửi ảnh",
  "Giúp mình với Bott ơi", "Tìm ảnh giúp mình nha Bott ơi",
  "Bott\u00a0hãy phân tích", "Bott\nphân tích giúp mình",
  "Bott cảm ơn nha", "Bott chúc ngủ ngon", "Bott xin lỗi nha",
  "Bott giải thích vì sao bot không trả lời", "Bott đừng tag mọi người nữa",
  "Bott không cần gửi ảnh nữa", "Bott hãy phân tích lại", "Bott hỗ trợ mình với",
];
const negatives=[
  "Fun ơi, Bott nói gì vậy?", "hôm nay Bott trả lời nhanh", "Bott đã gửi ảnh rồi",
  "Bott vừa tag Long", "Bott hôm qua gửi ảnh sai", "Bott đang soạn tin nhắn",
  "Bott chưa trả lời", "Bott không trả lời Fun", "Bott bị lỗi rồi",
  "Bott là bot nhóm", "Bott này dễ thương", "Bott có 3 tools",
  "Bott nói rằng không có quyền", "Bott bảo mình gửi ảnh", "Bott cũng biết mà",
  "Bott gửi ảnh rồi nha", "Bott tag Long hôm qua", "Bott làm xong rồi",
  "Bott trả lời đúng rồi", "Bott tìm ảnh sai rồi", "Bott chậm quá",
  "Bott gửi ảnh lúc nãy", "Bott phân tích xong rồi", "Bott sẽ gửi ảnh",
  "Bott đã được cấp quyền", "Bott với Long đang nói chuyện",
  "Bott có vẻ chậm", "Bott vẫn chưa phản hồi", "Bott chẳng làm gì",
  "Bott admin của nhóm", "Botnet là gì?", "NPC123 hãy làm bài",
  "Bot token lỗi", "NPC server đang chạy", "NPC chot slot",
  "hello", "chào bạn", "Long tìm ảnh đi", "Fun tag Long đi",
  "Mọi người đi ăn không?", "tìm ảnh giúp mình", "phân tích giúp tui",
  "nhắn Bott đi", "tui nói với Bott rồi", "câu lệnh Bott hãy phân tích",
  "Ví dụ: Bott hãy phân tích", "‘Bott tìm ảnh’ là câu lệnh",
  "https://example.com/Bott", "@Bott", "Bottleneck là gì?",
  "Bott gửi ảnh cho Fun rồi", "Bott đã phân tích", "Bott trả lời như vậy",
  "Bott gửi ảnh lúc 8h hôm qua", "Bott bảo Long đi ăn", "Bott nói chuyện với Fun",
  "Bott đang tìm ảnh", "Bott sẽ làm", "Bott nhận tin rồi", "Bott giỏi ghê",
  "Bott của nhóm này", "Bott không biết gì cả", "Bott chờ xíu là xong",
  "Bott có thể trả lời được", "Bott hay gửi ảnh linh tinh",
];
const cases=[
  ...positives.map(content=>({content,expected:true})),
  ...negatives.map(content=>({content,expected:false})),
];
// Native addressing and security boundaries are evaluated separately.
const boundary=[
  {content:"đọc giúp mình",mentionedBot:true,expected:true},
  {content:"cái này thì sao?",repliesToBot:true,expected:true},
  {content:"giải thích thêm",repliesToOther:true,expected:false},
  {content:"Bott hãy phân tích",isSelf:true,expected:false},
  {content:"Bott hãy phân tích",senderId:"100",expected:false},
  {content:"Bott hãy phân tích",accountId:"999",expected:false},
  {content:"Bott hãy phân tích",kind:"private" as const,expected:false},
  {content:"Bott hãy phân tích",messageId:"",expected:false},
];
const evaluate=(rows:typeof cases)=>rows.map(({expected,...c})=>({content:c.content,expected,
  actual:!!selectNpcDotEvent({...common,...c},config)}));
const results=evaluate(cases);
const tp=results.filter(r=>r.expected&&r.actual).length,fn=positives.length-tp;
const fp=results.filter(r=>!r.expected&&r.actual).length,tn=negatives.length-fp;
const precision=tp/(tp+fp),recall=tp/(tp+fn);
const samples:number[]=[];
const run=()=>{const start=performance.now();for(let n=0;n<50;n++)for(const c of cases)
  selectNpcDotEvent({...common,content:c.content},config);return (performance.now()-start)*1000/(50*cases.length);};
for(let i=0;i<15;i++)run();
for(let i=0;i<100;i++)samples.push(run());
samples.sort((a,b)=>a-b);
const boundaryFailures=evaluate(boundary).filter(r=>r.actual!==r.expected);
console.log(JSON.stringify({cases:cases.length,tp,tn,fp,fn,precision,recall,f1:2*precision*recall/(precision+recall),
  p50Us:samples[49],p95Us:samples[94],p99Us:samples[98],evaluations:100*50*cases.length,
  boundaryFailures,errors:results.filter(r=>r.expected!==r.actual)},null,2));
if(process.argv.includes("--gate")){
  assert.ok(precision>=.98&&recall>=.98,"routing quality below 98%");
  assert.equal(boundaryFailures.length,0);
  assert.ok(samples[94]!<100,"routing batch-average p95 exceeds 100us/message");
}
