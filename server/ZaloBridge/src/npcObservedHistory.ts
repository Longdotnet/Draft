import { normalizeId } from "./pollLogic.js";
import { normalizeUnixMs } from "./messageHistoryLogic.js";

export type NpcHistoryText = {sender:string;text:string;sent_at:string};
type RawText = {msgId?:unknown;cliMsgId?:unknown;dName?:unknown;ts?:unknown;content?:unknown};
type Entry = {at:number;value:NpcHistoryText};
const retention = 24 * 3600_000;

export function npcHistoryText(data:RawText, isSelf=false):NpcHistoryText|null {
  const time=normalizeUnixMs(data.ts);
  if(typeof data.content!=="string"||!data.content.trim()||!time||time>Date.now()+60000)return null;
  const name=typeof data.dName==="string"?data.dName.trim():"";
  return {sender:(name&&!/^\d+$/u.test(name)?name:isSelf?"NPC":"Member").slice(0,100),
    text:data.content.replace(/https?:\/\/\S+/gu,"[link]")
      .replace(/((?:xác minh|xac minh)\s+)[a-z0-9]{6}\b/giu,"$1[ẩn]").slice(0,1200),
    sent_at:new Date(time).toISOString()};
}

// Per active listener. No disk, no private conversations, no cross-group reads.
// Addressed, ACL-accepted NPC turns may be retained. Ordinary group text is only
// observed after an authorized admin requests history in that group (24h window).
export class NpcObservedHistory {
  private groups=new Map<string,{until:number;entries:Map<string,Entry>}>();
  constructor(private now=Date.now){}
  private prune(){
    const now=this.now();
    for(const [group,state] of this.groups){
      for(const [id,row] of state.entries)if(row.at<=now-retention)state.entries.delete(id);
      if(!state.entries.size&&state.until<=now)this.groups.delete(group);
    }
  }
  private state(group:string){
    let state=this.groups.get(group);
    if(!state){
      if(this.groups.size>=32){const oldest=this.groups.keys().next().value;if(oldest)this.groups.delete(oldest);}
      state={until:0,entries:new Map()};this.groups.set(group,state);
    }
    return state;
  }
  enable(group:string){this.prune();this.state(group).until=this.now()+retention;}
  observe(group:string,data:RawText,isSelf:boolean,acceptedNpc=false){
    this.prune();
    if(!acceptedNpc&&(this.groups.get(group)?.until??0)<=this.now())return;
    const value=npcHistoryText(data,isSelf),id=normalizeId(data.msgId??data.cliMsgId);
    if(!id||!value)return;
    const at=Date.parse(value.sent_at);
    if(at<=this.now()-retention)return;
    const entries=this.state(group).entries;
    if(entries.has(id))return;
    entries.set(id,{at,value});
    if(entries.size>200){const first=entries.keys().next().value;if(first)entries.delete(first);}
  }
  read(group:string,hours:number,limit:number):NpcHistoryText[]{
    this.prune();
    return [...(this.groups.get(group)?.entries.values()??[])]
      .filter(x=>x.at>=this.now()-hours*3600_000)
      .sort((a,b)=>a.at-b.at).slice(-limit).map(x=>x.value);
  }
}
