import { performance } from "node:perf_hooks";
import { npcDotSettings, selectNpcDotEvent } from "../src/npcDotRouting.js";

// Reproducible synthetic routing microbenchmark, not a network/AI SLA.
// Compare legacy opt-in configuration and strict configuration on the same inputs.
const base = npcDotSettings({
  NPC_DOT_ENABLED: "true", NPC_DOT_ACCOUNT_ID: "bot-account",
  NPC_DOT_OWNER_ID: "owner", NPC_DOT_GROUP_ENABLED: "false",
  NPC_DOT_DYNAMIC_ACCESS: "true",
});
const common = {
  accountId: "bot-account", botId: "bot", threadId: "group",
  senderId: "owner", messageId: "1", isSelf: false,
  kind: "group" as const, trackedGroup: true,
};
const text = "NPC ơi, cấp quyền admin cho @Pin";
const cases = [
  { ...common, content: "hello" },
  { ...common, content: "Long ơi, hôm nay đánh mấy giờ?" },
  { ...common, content: "Bott ơi, alo" },
  { ...common, content: "NPC ơi, tìm giúp mình thông tin" },
  { ...common, content: "/dot hello" },
  { ...common, content: "/npc hello" },
  { ...common, content: "/npc ping" },
  { ...common, content: "@Bott alo", mentionedBot: true },
  { ...common, content: "Hỏi tiếp nhé", repliesToBot: true },
  { ...common, content: text, mentions: [{ uid: "123456", pos: text.indexOf("@Pin"), len: 4 }] },
  { ...common, content: "/npc cấp quyền admin cho tui" },
  { ...common, content: "/dot /npc grant 123456 admin" },
];
const configs = [{ ...base, strictGroup: false }, { ...base, strictGroup: true }];
const samples: number[][] = [[], []];
const routed = configs.map(config => cases.filter(c => selectNpcDotEvent(c, config)).length);
const batch = 100;
function run(index: number) {
  const start = performance.now();
  for (let i = 0; i < batch; i++) {
    for (const c of cases) selectNpcDotEvent(c, configs[index]!);
  }
  return (performance.now() - start) / (batch * cases.length);
}
for (let i = 0; i < 50; i++) { run(0); run(1); }
for (let i = 0; i < 1000; i++) {
  for (const index of i % 2 === 0 ? [0, 1] : [1, 0]) samples[index]!.push(run(index));
}
for (const [i, values] of samples.entries()) {
  values.sort((a,b) => a-b);
  const q = (p: number) => values[Math.floor((values.length-1)*p)]!;
  console.log(JSON.stringify({
    mode: i ? "strict" : "legacy-config", syntheticCases: cases.length,
    routed: routed[i], samples: values.length, messagesPerSample: batch*cases.length,
    meanUs: values.reduce((a,b)=>a+b,0)/values.length*1000,
    p50Us: q(.5)*1000, p95Us: q(.95)*1000, p99Us: q(.99)*1000,
  }));
}
