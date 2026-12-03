import test from "node:test";
import assert from "node:assert/strict";
import { ZaloRateLimitGuard } from "../src/zaloRateLimitGuard.js";

test("typing never queues behind a real provider action or its pacing gap",async()=>{
  let now=10000;
  const guard=new ZaloRateLimitGuard({now:()=>now,minGapMs:750});
  let release!:()=>void;
  const gate=new Promise<void>(resolve=>{release=resolve;});
  const active=guard.run("account",()=>gate,"message.send");
  let count=0;
  const typing=()=>guard.tryRunIdle("account",async()=>++count,"npc.typing");
  assert.equal(await typing(),undefined);
  release();await active;
  assert.equal(await typing(),undefined);
  now+=750;
  assert.equal(await typing(),1);
  assert.equal(await typing(),undefined);
  assert.equal(count,1);
});
