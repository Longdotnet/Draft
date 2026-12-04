import type { BridgeMember, BridgeMention } from "./contracts.js";
import { normalizePoll, normalizeMemberId } from "./pollLogic.js";
import { resolveNpcMentionTargets, npcMentionSelector, validMentionLabel, type NpcMentionContext } from "./npcRichReply.js";

type Selection = {kind:"poll";poll_id:string;option_ids:string[];match?:"any"|"all"|"none";exclude_option_ids?:string[]}
  | {kind:"names";names:string[]}
  | {kind:"roster";member_ids:string[]};
export type MentionSelection = {target:Selection;exclude_names?:string[];exclude_self?:boolean;text?:string};
type Failure={ok:false;reason:string;query?:string};
type Success={ok:true;members:BridgeMember[];departed:number};
const fail=(reason:string,query?:string):Failure=>({ok:false,reason,...(query?{query}:{})});
const id=(v:unknown):v is string=>typeof v==="string"&&/^[1-9]\d{0,159}$/.test(v);
const object=(v:unknown):v is Record<string,unknown>=>!!v&&typeof v==="object"&&!Array.isArray(v);
const keys=(v:Record<string,unknown>,allowed:string[])=>Object.keys(v).every(k=>allowed.includes(k));
const labels=(v:unknown):v is string[]=>Array.isArray(v)&&v.length<=100&&v.every(n=>typeof n==="string"&&!!n.trim()&&n.length<=100&&!/[\x00-\x1f\x7f]/u.test(n));
const ids=(v:unknown):v is string[]=>Array.isArray(v)&&v.length<=100&&v.every(id)&&new Set(v).size===v.length;
const broad=(n:string)=>["@all","@others"].includes(npcMentionSelector(n));

export function parseMentionSelection(value:unknown,send:boolean):MentionSelection|null{
  if(!object(value)||!keys(value,["target","exclude_names","exclude_self","text"])||!object(value.target))return null;
  if(value.exclude_names!==undefined&&(!labels(value.exclude_names)||value.exclude_names.some(broad)))return null;
  if(value.exclude_self!==undefined&&typeof value.exclude_self!=="boolean")return null;
  if(send?(typeof value.text!=="string"||!value.text.trim()||value.text.length>1000||value.text.includes("\0")):value.text!==undefined)return null;
  const t=value.target;
  if(t.kind==="poll"){
    if(!keys(t,["kind","poll_id","option_ids","match","exclude_option_ids"])||!id(t.poll_id)||!ids(t.option_ids)||!t.option_ids.length||t.option_ids.length>30||
      (t.match!==undefined&&(typeof t.match!=="string"||!["any","all","none"].includes(t.match)))||
      (t.exclude_option_ids!==undefined&&(!ids(t.exclude_option_ids)||t.exclude_option_ids.length>30)))return null;
  }else if(t.kind==="names"){
    if(!keys(t,["kind","names"])||!labels(t.names)||!t.names.length||t.names.some(broad))return null;
  }else if(t.kind==="roster"){
    if(!keys(t,["kind","member_ids"])||!ids(t.member_ids)||!t.member_ids.length)return null;
  }else return null;
  return value as MentionSelection;
}

// Poll voter IDs are consumed inside the bridge, not disclosed to the model.
// A count without the matching complete voter list is not audience evidence.
export function selectPollVoters(raw:Record<string,unknown>,target:Extract<Selection,{kind:"poll"}>,universe:string[]):string[]|Failure{
  const poll=normalizePoll(raw);
  if(poll.id!==target.poll_id)return fail("poll_not_verified_in_group");
  if(poll.isAnonymous||poll.hideVotePreview)return fail("poll_voters_not_visible");
  const options=new Map<string,Set<string>>();
  for(const wanted of new Set([...target.option_ids,...(target.exclude_option_ids??[])])){
    const rows=Array.isArray(raw.options)?raw.options.filter(o=>object(o)&&String(o.option_id)===wanted):[];
    if(rows.length!==1)return fail("poll_option_not_found");
    const row=rows[0] as Record<string,unknown>;
    const count=Number(row.votes);
    if(!(typeof row.votes==="number"||typeof row.votes==="string"&&/^\d+$/.test(row.votes))||!Number.isSafeInteger(count)||count<0||
      (count>0&&!Array.isArray(row.voters)))return fail("poll_voters_incomplete");
    const values=Array.isArray(row.voters)?row.voters:[];
    if(values.some(v=>!(typeof v==="string"||typeof v==="number"&&Number.isSafeInteger(v))||!id(normalizeMemberId(v))))return fail("poll_voters_incomplete");
    const voters=new Set(values.map(normalizeMemberId));
    if(voters.size!==count)return fail("poll_voters_incomplete");
    options.set(wanted,voters);
  }
  const selected=target.option_ids.map(x=>options.get(x)!);
  const union=new Set(selected.flatMap(x=>[...x]));
  const initial=target.match==="none"?universe.filter(x=>!union.has(x)):
    target.match==="all"?[...selected[0]!].filter(x=>selected.every(s=>s.has(x))):[...union];
  const excluded=new Set((target.exclude_option_ids??[]).flatMap(x=>[...options.get(x)!]));
  return initial.filter(x=>!excluded.has(x));
}

export function resolveConditionalMention(selection:MentionSelection,members:BridgeMember[],actor:string,bot:string,
  complete:boolean,context:NpcMentionContext={},poll?:Record<string,unknown>):Success|Failure{
  const directory=new Map(members.filter(m=>id(m.zaloUserId)&&m.zaloUserId!==bot).map(m=>[m.zaloUserId,m]));
  if(!directory.has(actor))return fail("actor_membership_unverified");
  // For exact set semantics, never turn partial membership into a complete audience.
  if(!complete)return fail("directory_incomplete");
  const resolveNames=(names:string[]):string[]|Failure=>{
    const chosen=new Set<string>();
    for(const name of names){
      if(broad(name))return fail("broadcast_forbidden");
      const r=resolveNpcMentionTargets([name],members,actor,bot,complete,false,context);
      if(!r.ok)return fail(r.reason,r.query);
      r.members.forEach(m=>chosen.add(m.zaloUserId));
    }
    return [...chosen];
  };
  const t=selection.target;
  const base=t.kind==="poll"?(poll?selectPollVoters(poll,t,[...directory.keys()]):fail("poll_not_verified_in_group")):
    t.kind==="roster"?t.member_ids:resolveNames(t.names);
  if(!Array.isArray(base))return base;
  const exclude=resolveNames(selection.exclude_names??[]);
  if(!Array.isArray(exclude))return exclude;
  const removed=new Set([...exclude,bot,...(selection.exclude_self?[actor]:[])]);
  const targets=[...new Set(base)].filter(x=>!removed.has(x));
  const present=targets.flatMap(x=>directory.has(x)?[directory.get(x)!]:[]);
  if(present.some(m=>!validMentionLabel(m.displayName)))return fail("display_name_unavailable");
  return {ok:true,members:present,departed:targets.length-present.length};
}

export function buildConditionalMentionMessage(members:BridgeMember[],body:string):{message:string;mentions:BridgeMention[]}|null{
  if(!members.length||members.length>100||new Set(members.map(m=>m.zaloUserId)).size!==members.length)return null;
  let message="";
  const mentions:BridgeMention[]=[];
  for(const m of members){
    if(!id(m.zaloUserId)||!validMentionLabel(m.displayName))return null;
    const label="@"+m.displayName.trim();
    mentions.push({uid:m.zaloUserId,pos:message.length,len:label.length});
    message+=label+" ";
  }
  message+=body.trim();
  return message.length<=1800?{message,mentions}:null;
}
