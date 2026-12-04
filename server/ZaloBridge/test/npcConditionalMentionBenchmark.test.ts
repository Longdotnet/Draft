import test from "node:test";
import assert from "node:assert/strict";
import {performance} from "node:perf_hooks";
import {resolveConditionalMention,buildConditionalMentionMessage} from "../src/npcConditionalMention.js";
import {buildNpcMentions} from "../src/npcRichReply.js";
import type {BridgeMember} from "../src/contracts.js";

// Same independently computed expected ID set for both implementations.
// Baseline is deliberately given the correct names, an optimistic upper bound;
// it could not itself read the voter identities from its MCP poll result.
test("1000 deterministic exact-audience backend cases, baseline vs candidate",()=>{
  let before=0,after=0,wrong=0;
  const elapsed:number[]=[];
  for(let i=0;i<1000;i++){
    const size=4+i%37;
    const members:BridgeMember[]=Array.from({length:size},(_,j)=>({zaloUserId:String(j+200),displayName:j===1||j===2?"Pin":"Member "+(j+1),zaloName:null,avatarUrl:null}));
    const a=members.filter((_,j)=>(j+i)%3!==0).map(m=>m.zaloUserId);
    const b=members.filter((_,j)=>(j+i)%4<2).map(m=>m.zaloUserId);
    const mode=i%5;
    const exclude=i%2===0;
    const wanted=members.filter(m=>{
      const x=a.includes(m.zaloUserId),y=b.includes(m.zaloUserId);
      return (mode===0?x:mode===1?x||y:mode===2?x&&y:mode===3?x&&!y:!x&&!y)&&(!exclude||m.zaloUserId!=="200");
    }).map(m=>m.zaloUserId).sort();
    const raw={poll_id:123,options:[{option_id:1,votes:a.length,voters:a},{option_id:2,votes:b.length,voters:b}]};
    const target={kind:"poll" as const,poll_id:"123",option_ids:mode===0||mode===3?["1"]:["1","2"],
      match:mode===2?"all" as const:mode===4?"none" as const:"any" as const,
      exclude_option_ids:mode===3?["2"]:[]};
    const old=buildNpcMentions(wanted.map(id=>members.find(m=>m.zaloUserId===id)!.displayName),"Reminder",members,"200","100",true,false);
    if(wanted.length?JSON.stringify(old?.mentions.map(m=>m.uid).sort())===JSON.stringify(wanted):old===null)before++;
    const start=performance.now();
    const r=resolveConditionalMention({target,exclude_self:exclude},members,"200","100",true,{},raw);
    const plan=r.ok?buildConditionalMentionMessage(r.members,"Reminder"):null;
    elapsed.push(performance.now()-start);
    const got=plan?.mentions.map(m=>m.uid).sort()??[];
    if(r.ok&&JSON.stringify(got)===JSON.stringify(wanted))after++;
    if(got.some(id=>!wanted.includes(id)))wrong++;
  }
  elapsed.sort((a,b)=>a-b);
  console.log(JSON.stringify({cases:1000,baseline_exact:before,candidate_exact:after,wrong_audience_cases:wrong,candidate_cpu_p95_ms:elapsed[949]}));
  assert.equal(after,1000);
  assert.equal(wrong,0);
});
