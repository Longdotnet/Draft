import test from "node:test";
import assert from "node:assert/strict";
import type {BridgeMember} from "../src/contracts.js";
import {parseMentionSelection,resolveConditionalMention,buildConditionalMentionMessage,selectPollVoters} from "../src/npcConditionalMention.js";
import {readVerifiedNpcPoll,type NpcActionApi} from "../src/npcGroupActions.js";

const member=(id:string,name:string):BridgeMember=>({zaloUserId:id,displayName:name,zaloName:null,avatarUrl:null});
const directory=[member("100","Bott"),member("200","Long"),member("300","Pin"),member("400","Pin"),member("500","Vũ"),member("600","Nam")];
const raw={poll_id:123,question:"Vote tuần này",allow_multi_choices:true,options:[
  {option_id:1,content:"T7",votes:4,voters:["200","300","500","700"]},
  {option_id:2,content:"CN",votes:3,voters:["200","400","500"]},
  {option_id:3,content:"Nghỉ",votes:1,voters:["600"]}]};
const target={kind:"poll" as const,poll_id:"123",option_ids:["1"]};
test("exact visible Saturday audience, not Sunday or a different same-name member",()=>{
  const result=resolveConditionalMention({target},directory,"200","100",true,{},raw);
  assert.equal(result.ok,true);
  if(!result.ok)return;
  assert.deepEqual(result.members.map(x=>x.zaloUserId),["200","300","500"]);
  assert.equal(result.departed,1);
  const plan=buildConditionalMentionMessage(result.members,"Nhớ mang áo đội");
  assert.ok(plan);
  assert.deepEqual(plan.mentions.map(x=>x.uid),["200","300","500"]);
  for(const x of plan.mentions)assert.equal(plan.message.slice(x.pos,x.pos+x.len),"@"+directory.find(m=>m.zaloUserId===x.uid)!.displayName);
});
test("union, intersection, subtraction, nonvoters and requester exclusions",()=>{
  const cases=[
    [{...target,option_ids:["1","2"],match:"all" as const},["200","500"]],
    [{...target,option_ids:["1","2"],match:"any" as const},["200","300","500","400"]],
    [{...target,exclude_option_ids:["2"]},["300"]],
    [{...target,option_ids:["1","2"],match:"none" as const},["600"]]
  ] satisfies [Parameters<typeof selectPollVoters>[1],string[]][];
  for(const [t,expected] of cases){
    const r=resolveConditionalMention({target:t},directory,"200","100",true,{},raw);
    assert.ok(r.ok);assert.deepEqual(r.members.map(m=>m.zaloUserId),expected);
  }
  const r=resolveConditionalMention({target,exclude_self:true,exclude_names:["Vu"]},directory,"200","100",true,{},raw);
  assert.ok(r.ok);assert.deepEqual(r.members.map(m=>m.zaloUserId),["300"]);
});
test("anonymous, hidden, incomplete poll and ambiguous exclusion never guess",()=>{
  for(const data of [{...raw,is_anonymous:true},{...raw,is_hide_vote_preview:true},
    {...raw,options:[{...raw.options[0],votes:9},...raw.options.slice(1)]}]){
    assert.equal(resolveConditionalMention({target},directory,"200","100",true,{},data).ok,false);
  }
  assert.equal(resolveConditionalMention({target},directory,"200","100",false,{},raw).ok,false);
  assert.equal(resolveConditionalMention({target,exclude_names:["Pin"]},directory,"200","100",true,{},raw).ok,false);
  assert.equal(resolveConditionalMention({target:{...target,option_ids:["99"]}},directory,"200","100",true,{},raw).ok,false);
});
test("roster uses current member labels and stable IDs; duplicate names do not confuse it",()=>{
  const renamed=directory.map(m=>m.zaloUserId==="300"?{...m,displayName:"Pin Nguyễn"}:m);
  const r=resolveConditionalMention({target:{kind:"roster",member_ids:["300","400","700","100"]}},renamed,"200","100",true);
  assert.ok(r.ok);assert.deepEqual(r.members.map(m=>m.displayName),["Pin Nguyễn","Pin"]);
  assert.equal(r.departed,1);
  assert.equal(buildConditionalMentionMessage(r.members,"x")!.mentions[0]!.uid,"300");
});
test("explicit names reuse resolver; more than ten exact targets without all broadcast",()=>{
  const people=Array.from({length:18},(_,i)=>member(String(i+200),"Member "+String(i+1).padStart(2,"0")));
  const selection={target:{kind:"names" as const,names:people.map(m=>m.displayName)}};
  const r=resolveConditionalMention(selection,people,"200","100",true);
  assert.ok(r.ok);assert.equal(buildConditionalMentionMessage(r.members,"Nhớ đi đúng giờ")!.mentions.length,18);
  assert.equal(parseMentionSelection({target:{kind:"names",names:["@all"]},text:"x"},true),null);
  assert.equal(parseMentionSelection({target:{kind:"poll",poll_id:"123",option_ids:["1","1"]},text:"x"},true),null);
  assert.equal(buildConditionalMentionMessage(people,"x".repeat(1800)),null);
});
test("poll lookup checks board membership before provider detail and does not trust foreign poll IDs",async()=>{
  let detail=0;
  const api={getListBoard:async(_:unknown,group:string)=>{assert.equal(group,"200");return {items:[{boardType:3,data:raw}]}},
    getPollDetail:async()=>{detail++;return raw}} as unknown as NpcActionApi;
  assert.equal(await readVerifiedNpcPoll(api,"200","999",3),null);
  assert.equal(detail,0);
  assert.equal(await readVerifiedNpcPoll(api,"200","123",3),raw);
  assert.equal(detail,1);
  assert.equal(Array.isArray(selectPollVoters(raw,target,[])),true);
});
