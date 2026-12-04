import { normalizeId, normalizeMemberId, normalizePoll } from "./pollLogic.js";
import { loadNpcDotImage } from "./npcDotImage.js";
import { TextDecoder } from "node:util";
import { npcHistoryText } from "./npcObservedHistory.js";
import { isZaloRateLimitError, upstreamErrorCode } from "./bridgeErrors.js";
import { isHistoryEndpointUnavailable } from "./messageHistoryLogic.js";

export const npcActionKinds = ["react","quote_reply","list_polls","read_poll","vote_poll","create_reminder","list_reminders","send_file","send_video","send_voice","group_history","verify_membership","scheduled_text","permission_directory","resolve_group_members","resolve_mention_targets","send_conditional_mentions"] as const;
export type NpcActionKind = typeof npcActionKinds[number];
export type NpcAction = {accountId:string;groupId:string;actorId:string;messageId:string;action:NpcActionKind;
  args:Record<string,unknown>;allowAdmin:boolean;deadlineUnixSeconds:number};
export type NpcActionResult = {status:"ok"|"rejected"|"uncertain";receiptId?:string;reason?:string;data?:unknown};
export type NpcOriginal = {content:unknown;msgType:string;propertyExt?:unknown;uidFrom:string;msgId:string;cliMsgId:string;ts:string;ttl:number};
type Attachment = {data:Buffer;filename:`${string}.${string}`;metadata:{totalSize:number;width?:number;height?:number}};
export type NpcActionApi = {
  getGroupChatHistory?(groupId:string,count:number):Promise<{groupMsgs?:Array<{isSelf?:boolean;data?:{dName?:string;ts?:string|number;content?:unknown}}>;}>;
  addReaction(icon:string,dest:{data:{msgId:string;cliMsgId:string};threadId:string;type:number}):Promise<{msgIds?:unknown[]}>;
  sendMessage(message:{msg:string;quote?:NpcOriginal;attachments?:Attachment[]},threadId:string,type:number):Promise<{message?:{msgId?:unknown}|null;attachment?:{msgId?:unknown}[]}>;
  getListBoard(options:{page:number;count:number},groupId:string):Promise<{items?:{boardType:number;data:Record<string,unknown>}[];count?:number}>;
  getPollDetail(id:number):Promise<Record<string,unknown>>;
  votePoll(id:number,options:number[]):Promise<{options?:Record<string,unknown>[]}>;
  createReminder(options:{title:string;startTime:number;repeat:number},groupId:string,type:number):Promise<Record<string,unknown>>;
  getListReminder(options:{page:number;count:number},groupId:string,type:number):Promise<unknown>;
  uploadAttachment(source:Attachment,threadId:string,type:number):Promise<{fileType:string;fileUrl?:string;normalUrl?:string;thumbUrl?:string}[]>;
  sendVideo(options:{msg?:string;videoUrl:string;thumbnailUrl:string;duration?:number;width?:number;height?:number},threadId:string,type:number):Promise<{msgId?:unknown}>;
  sendVoice(options:{voiceUrl:string},threadId:string,type:number):Promise<{msgId?:unknown}>;
};
const id = (v:unknown):v is string=>typeof v==="string"&&/^[1-9]\d{0,159}$/.test(v);
const record = (v:unknown):v is Record<string,unknown>=>!!v&&typeof v==="object"&&!Array.isArray(v);
const str = (v:unknown,max:number):v is string=>typeof v==="string"&&v.trim().length>0&&v.length<=max&&!v.includes("\0");
const keys = (v:Record<string,unknown>,allowed:string[])=>Object.keys(v).every(k=>allowed.includes(k));
const reject = (reason:string):NpcActionResult=>({status:"rejected",reason});
const receipt = (v:unknown):NpcActionResult=>{
  const value=normalizeId(v);
  return /^[1-9]\d{0,159}$/.test(value)?{status:"ok",receiptId:value}:{status:"uncertain",reason:"provider_receipt_missing"};
};
function reminderView(r:Record<string,unknown>){
  let params=r.params;
  if(typeof params==="string"){try{params=JSON.parse(params);}catch{params=null;}}
  const time=Number(r.startTime);
  const repeat=Number(r.repeat);
  return {id:normalizeId(r.id??r.reminderId),title:record(params)?String(params.title??"").slice(0,200):"",
    start_time_ms:Number.isFinite(time)&&time>0?time:null,
    repeat:r.repeat!=null&&Number.isInteger(repeat)&&repeat>=0&&repeat<=3?repeat:null};
}
function logNpcReadFailure(operation:string,error:unknown){
  console.warn("[NPC] provider read unavailable",{operation,
    kind:error instanceof SyntaxError?"parse":error instanceof TypeError?"type":isHistoryEndpointUnavailable(error)?"http_404":"provider",
    code:upstreamErrorCode(error)});
}
const adminActions=new Set(["vote_poll","create_reminder","scheduled_text"]);
const reactionCodes:Record<string,string>={heart:"/-heart",like:"/-strong",laugh:":>",wow:":o",sad:":-((",angry:":-h",none:""};
const repeatModes:Record<string,number>={once:0,daily:1,weekly:2,monthly:3};
const mediaHosts=new Set(["upload.wikimedia.org","cdn.openai.com","raw.githubusercontent.com","images.ctfassets.net"]);
export function normalizeNpcGroupAction(v:unknown):NpcAction|null {
  if(!record(v)||!keys(v,["accountId","groupId","actorId","messageId","action","args","allowAdmin","deadlineUnixSeconds"])||
    !id(v.accountId)||!id(v.groupId)||!id(v.actorId)||v.actorId===v.accountId||!str(v.messageId,160)||
    !npcActionKinds.includes(v.action as NpcActionKind)||!record(v.args)||typeof v.allowAdmin!=="boolean"||
    typeof v.deadlineUnixSeconds!=="number"||!Number.isSafeInteger(v.deadlineUnixSeconds)||v.deadlineUnixSeconds>Date.now()/1000+1805)return null;
  return v as NpcAction;
}

// Only real addressed group messages; never accept an invented quote or reaction destination.
export class NpcOriginalCache {
  private entries=new Map<string,{expires:number;original:NpcOriginal;names:Map<string,string>;mentionedIds:string[];quotedId?:string}>();
  private key(account:string,group:string,actor:string,message:string){return JSON.stringify([account,group,actor,message]);}
  remember(account:string,group:string,actor:string,message:string,raw:Record<string,unknown>){
    const msgId=normalizeId(raw.msgId),cliMsgId=normalizeId(raw.cliMsgId),uidFrom=normalizeId(raw.uidFrom);
    if(!id(msgId)||!id(cliMsgId)||uidFrom!==actor||msgId!==message||typeof raw.msgType!=="string"||
       !/^\d{10,16}$/u.test(String(raw.ts??"")))return;
    if(typeof raw.content!=="string"&&!record(raw.content))return;
    if(JSON.stringify(raw.content).length>20000)return;
    const original:NpcOriginal={msgId,cliMsgId,uidFrom,msgType:raw.msgType,content:raw.content,ts:String(raw.ts),
      ttl:typeof raw.ttl==="number"?raw.ttl:0,propertyExt:raw.propertyExt};
    const now=Date.now();
    for(const [k,v] of this.entries)if(v.expires<=now)this.entries.delete(k);
    if(this.entries.size>=1000){const first=this.entries.keys().next().value;if(first)this.entries.delete(first);}
    const names=new Map<string,string>();
    const mentionedIds:string[]=[];
    if(typeof raw.dName==="string"&&raw.dName.trim())names.set(actor,raw.dName.trim().slice(0,100));
    // Native mention spans are display labels only; they never establish ACL.
    if(typeof raw.content==="string"&&Array.isArray(raw.mentions))for(const m of raw.mentions.slice(0,20)){
      if(!record(m)||!Number.isInteger(m.pos)||!Number.isInteger(m.len))continue;
      const uid=normalizeMemberId(m.uid),pos=Number(m.pos),len=Number(m.len);
      if(!id(uid)||pos<0||len<2||pos+len>raw.content.length||raw.content[pos]!=="@")continue;
      names.set(uid,raw.content.slice(pos+1,pos+len).trim().slice(0,100));
      if(!mentionedIds.includes(uid))mentionedIds.push(uid);
    }
    const quotedId=record(raw.quote)?normalizeMemberId(raw.quote.ownerId):"";
    this.entries.set(this.key(account,group,actor,message),{original,names,mentionedIds,
      ...(id(quotedId)?{quotedId}:{}),expires:now+10*60_000});
  }
  get(a:string,g:string,u:string,m:string){const item=this.entries.get(this.key(a,g,u,m));return item&&item.expires>Date.now()?item.original:undefined;}
  displayNames(a:string,g:string,u:string,m:string){const item=this.entries.get(this.key(a,g,u,m));return item&&item.expires>Date.now()?item.names:new Map<string,string>();}
  mentionContext(a:string,g:string,u:string,m:string){const item=this.entries.get(this.key(a,g,u,m));
    return item&&item.expires>Date.now()?{mentionedIds:item.mentionedIds,quotedId:item.quotedId}:{};}
}
function summarizePoll(raw:Record<string,unknown>){
  const p=normalizePoll(raw);
  return {poll_id:p.id,question:p.question.slice(0,200),closed:p.isClosed,multiple:p.allowMultipleChoices,
    created_at_ms:p.createdAtUnixMs||null,updated_at_ms:p.updatedAtUnixMs||null,expires_at_ms:p.expiredAtUnixMs||null,
    anonymous:p.isAnonymous,hidden_results:p.hideVotePreview,options:p.options.slice(0,30).map(o=>({
      option_id:o.id,text:o.content.slice(0,200),...(!p.hideVotePreview?{votes:o.voteCount}:{})}))};
}
async function groupPolls(api:NpcActionApi,groupId:string,pollBoardType:number){
  const polls=new Map<string,Record<string,unknown>>();
  let complete=false;
  for(let page=1;page<=3;page++){
    const r=await api.getListBoard({page,count:50},groupId);
    const items=r.items??[];
    for(const item of items)if(item.boardType===pollBoardType&&record(item.data)){
      const p=normalizePoll(item.data);if(id(p.id))polls.set(p.id,item.data);
    }
    if(items.length<50){complete=true;break;}
  }
  return {polls,complete};
}

export async function readVerifiedNpcPoll(api:NpcActionApi,groupId:string,pollId:string,pollBoardType:number){
  if(!id(pollId)||!Number.isSafeInteger(Number(pollId)))return null;
  const {polls}=await groupPolls(api,groupId,pollBoardType);
  if(!polls.has(pollId))return null;
  const raw=await api.getPollDetail(Number(pollId));
  return normalizePoll(raw).id===pollId?raw:null;
}
// Model media is never passed as a local filename or unchecked URL to zca-js.
export async function bytesFrom(args:Record<string,unknown>,mime:string,fetcher:typeof fetch=fetch):Promise<Buffer>{
  const enc=args.base64,source=args.url;
  if((enc===undefined)===(source===undefined))throw new Error("media_source_invalid");
  if(typeof enc==="string"){
    const maxEncoded=mime==="video/mp4"?Math.ceil(10*1024*1024/3)*4:750000;
    if(enc.length>maxEncoded||enc.length%4!==0||!/^[A-Za-z0-9+/]+={0,2}$/.test(enc))throw new Error("media_source_invalid");
    const b=Buffer.from(enc,"base64");if(!b.length||b.length>(mime==="video/mp4"?10*1024*1024:562500)||b.toString("base64")!==enc)throw new Error("media_source_invalid");return b;
  }
  if(typeof source!=="string"||source.length>1500)throw new Error("media_source_invalid");
  const url=new URL(source);
  if(url.protocol!=="https:"||url.username||url.password||url.port||!mediaHosts.has(url.hostname)||
    url.hostname==="images.ctfassets.net"&&!url.pathname.startsWith("/kftzwdyauwt9/"))throw new Error("media_source_invalid");
  const r=await fetcher(url,{redirect:"error",signal:AbortSignal.timeout(30000)});
  const type=(r.headers.get("content-type")??"").split(";")[0]!.trim().toLowerCase();
  if(!r.ok||!r.body){await r.body?.cancel();throw new Error("media_http_unavailable");}
  if(type!==mime&&!["","application/octet-stream","binary/octet-stream"].includes(type)){
    await r.body.cancel();throw new Error("media_content_type_unsupported");}
  if(Number(r.headers.get("content-length"))>20*1024*1024){await r.body.cancel();throw new Error("media_size_limit");}
  const reader=r.body.getReader(),chunks:Buffer[]=[];let n=0;
  try{for(;;){const {done,value}=await reader.read();if(done)break;n+=value.byteLength;
    if(n>20*1024*1024)throw new Error("media_size_limit");chunks.push(Buffer.from(value));}}
  finally{await reader.cancel();reader.releaseLock();}
  if(!n)throw new Error("media_download_invalid");return Buffer.concat(chunks,n);
}
function file(data:Buffer,name:string):Attachment{return {data,filename:name as Attachment["filename"],metadata:{totalSize:data.length}};}
function validMp4(data:Buffer){return data.length>=16&&data.subarray(4,8).toString("ascii")==="ftyp";}
function providerMediaUrl(v:unknown):v is string{
  if(typeof v!=="string"||v.length>4096)return false;
  // These download CDN domains are used by Zalo as well as zdn.vn/zadn.vn.
  // This check applies only to provider upload receipts, never model media input.
  try{const u=new URL(v);return u.protocol==="https:"&&!u.username&&!u.password&&!u.port&&
    /(^|\.)(zdn\.vn|zadn\.vn|zalo\.me|dlmd\.me|dlfl\.me|dlfl\.vn)$/u.test(u.hostname);}catch{return false;}
}
function logMediaUploadRejection(operation:string,stage:string,v:unknown){
  let kind="missing",domain:string|undefined;
  if(typeof v==="string"&&v.length){
    kind="invalid_url";
    try{
      const u=new URL(v);
      // Never log the URL, its credentials, path, query, or file identifiers.
      const suffix=u.hostname.split(".").slice(-2).join(".");
      if(/^[a-z-]{1,40}\.[a-z]{2,12}$/u.test(suffix))domain=suffix;
      kind=u.protocol!=="https:"?"non_https":u.username||u.password||u.port?"invalid_authority":"host_or_length_rejected";
    }catch{}
  }
  console.warn("[NPC] media upload receipt rejected",JSON.stringify({operation,stage,kind,domain}));
}
export function validateFileInput(a:Record<string,unknown>):Attachment|null{
  if(!keys(a,["filename","text","base64","caption"])||!str(a.filename,100)||
     !/^[\p{L}\p{N} _.-]+\.(txt|csv|json|pdf)$/iu.test(a.filename)||a.filename.includes("..")||
     (a.caption!==undefined&&!str(a.caption,500))||(a.text===undefined)===(a.base64===undefined))return null;
  const ext=a.filename.split(".").pop()!.toLowerCase();
  let b:Buffer;
  if(typeof a.text==="string"&&a.text.length<=50000&&ext!=="pdf")b=Buffer.from(a.text,"utf8");
  else if(typeof a.base64==="string"&&a.base64.length<=750000&&a.base64.length%4===0&&/^[A-Za-z0-9+/]+={0,2}$/.test(a.base64)){
    b=Buffer.from(a.base64,"base64");if(b.toString("base64")!==a.base64)return null;
  }else return null;
  if(!b.length)return null;
  if(ext==="pdf"){if(!b.subarray(0,5).equals(Buffer.from("%PDF-")))return null;}
  else{try{const t=new TextDecoder("utf-8",{fatal:true}).decode(b);if(t.includes("\0"))return null;if(ext==="json")JSON.parse(t);}catch{return null;}}
  return file(b,a.filename);
}

export async function executeNpcActionWithApi(api:NpcActionApi,request:NpcAction,original:NpcOriginal|undefined,
  pollBoardType:number,runMutation:<T>(fn:()=>Promise<T>)=>Promise<T>):Promise<NpcActionResult>{
  const {action,args:a,groupId,allowAdmin}=request;
  if(adminActions.has(action)&&!allowAdmin)return reject("admin_required");
  if(Date.now()>=request.deadlineUnixSeconds*1000)return reject("deadline_expired");
  if(action==="verify_membership")return keys(a,[])?{status:"ok"}:reject("invalid_args");
  if(action==="scheduled_text"){
    if(!/^schedule:[a-f0-9]{64}:\d+$/.test(request.messageId)||!keys(a,["text"])||!str(a.text,1800))
      return reject("invalid_scheduled_text");
    const result=await runMutation(()=>api.sendMessage({msg:a.text as string},groupId,1));
    return receipt(result.message?.msgId);
  }
  if(action==="group_history"){
    if(!allowAdmin||!keys(a,["hours","limit"])||!Number.isInteger(a.hours)||!Number.isInteger(a.limit)||
      Number(a.hours)<1||Number(a.hours)>24||Number(a.limit)<1||Number(a.limit)>50)return reject("invalid_history");
    if(!api.getGroupChatHistory)return reject("history_unavailable");
    try{
      const raw=await api.getGroupChatHistory(groupId,Number(a.limit));
      const since=Date.now()-Number(a.hours)*3600000;
      const messages=(raw.groupMsgs??[]).flatMap(x=>{
        const value=x.data&&npcHistoryText(x.data,x.isSelf);
        return value&&Date.parse(value.sent_at)>=since?[value]:[];
      }).sort((a,b)=>a.sent_at.localeCompare(b.sent_at)).slice(-Number(a.limit));
      if(!messages.length)return reject("history_unavailable");
      return {status:"ok",data:{source:"zalo_recent_text",complete:false,messages}};
    }catch(error){
      if(isZaloRateLimitError(error))throw error;
      logNpcReadFailure("group_history",error);
      return reject("history_unavailable");
    }
  }
  if(action==="react"){
    if(!keys(a,["reaction"])||typeof a.reaction!=="string"||!Object.hasOwn(reactionCodes,a.reaction))return reject("invalid_reaction");
    if(!original)return reject("original_message_unavailable");
    const result=await runMutation(()=>api.addReaction(reactionCodes[a.reaction as string]!,{data:{msgId:original.msgId,cliMsgId:original.cliMsgId},threadId:groupId,type:1}));
    return receipt(result.msgIds?.[0]);
  }
  if(action==="quote_reply"){
    if(!keys(a,["text"])||!str(a.text,1800))return reject("invalid_quote");
    if(!original||typeof original.content!=="string")return reject("original_message_unavailable");
    const result=await runMutation(()=>api.sendMessage({msg:a.text as string,quote:original},groupId,1));
    return receipt(result.message?.msgId);
  }
  if(action==="list_polls"||action==="read_poll"||action==="vote_poll"){
    if(action==="list_polls"&&!keys(a,[]))return reject("invalid_poll");
    if(action!=="list_polls"&&(!keys(a,action==="vote_poll"?["poll_id","option_ids"]:["poll_id"])||!id(a.poll_id)))return reject("invalid_poll");
    const {polls,complete}=await groupPolls(api,groupId,pollBoardType);
    if(action==="list_polls")return {status:"ok",data:{complete:complete&&polls.size<=30,polls:[...polls.values()].slice(0,30).map(summarizePoll)}};
    const pollId=a.poll_id as string;
    if(!polls.has(pollId)||!Number.isSafeInteger(Number(pollId)))return reject("poll_not_verified_in_group");
    const raw=await api.getPollDetail(Number(pollId));
    const p=summarizePoll(raw);
    if(p.poll_id!==pollId)return reject("poll_not_verified_in_group");
    if(action==="read_poll")return {status:"ok",data:p};
    const ids=a.option_ids;
    if(!Array.isArray(ids)||ids.length<1||ids.length>10||(!p.multiple&&ids.length!==1)||new Set(ids).size!==ids.length||
       !ids.every(x=>id(x)&&p.options.some(o=>o.option_id===x)&&Number.isSafeInteger(Number(x)))||
       !Number.isSafeInteger(Number(pollId))||p.closed||Number(raw.expired_time??0)>0&&Number(raw.expired_time)<=Date.now())return reject("invalid_or_closed_poll");
    const result=await runMutation(()=>api.votePoll(Number(pollId),ids.map(Number)));
    const voted=(result.options??[]).filter(o=>o.voted===true||o.voted===1).map(o=>normalizeId(o.option_id));
    if(voted.length!==ids.length||!ids.every(i=>voted.includes(i)))return {status:"uncertain",reason:"vote_receipt_unverified"};
    return {status:"ok",receiptId:pollId,data:{voted_option_ids:voted}};
  }
  if(action==="create_reminder"){
    if(!keys(a,["title","start_time","repeat"])||!str(a.title,200)||typeof a.start_time!=="string"||
       !/^\d{4}-\d\d-\d\dT\d\d:\d\d(?::\d\d)?(?:Z|[+-]\d\d:\d\d)$/.test(a.start_time)||
       typeof a.repeat!=="string"||!Object.hasOwn(repeatModes,a.repeat))return reject("invalid_reminder");
    const start=Date.parse(a.start_time);
    if(!Number.isFinite(start)||start<Date.now()+30000||start>Date.now()+365*86400000)return reject("invalid_reminder_time");
    const result=await runMutation(()=>api.createReminder({title:(a.title as string).trim(),startTime:start,repeat:repeatModes[a.repeat as string]!},groupId,1));
    const r=receipt(result.id??result.reminderId);
    return r.status==="ok"?{...r,data:{start_time:new Date(start).toISOString(),repeat:a.repeat}}:r;
  }
  if(action==="list_reminders"){
    if(!keys(a,[]))return reject("invalid_reminder");
    try{
      const reminders=await api.getListReminder({page:1,count:30},groupId,1);
      if(Array.isArray(reminders)&&reminders.every(record)){
        const normalized=reminders.slice(0,30).map(reminderView);
        if(normalized.every(r=>id(r.id)&&r.start_time_ms!==null))
          return {status:"ok",data:{source:"zalo_reminders",complete:reminders.length<30,reminders:normalized}};
      }
      console.warn("[NPC] reminder payload unrecognized");
    }catch(error){
      if(isZaloRateLimitError(error))throw error;
      logNpcReadFailure("list_reminders",error);
    }
    // zca-js creates reminders and notes through topic/createv2. A reminder has
    // a positive startTime; a plain note uses -1. Read the same group's board
    // if the dedicated listing fails, but never claim this is a complete list.
    try{
      const reminders=new Map<string,ReturnType<typeof reminderView>>();
      for(let page=1;page<=3;page++){
        const board=await api.getListBoard({page,count:50},groupId);
        if(!Array.isArray(board.items))return reject("reminder_unavailable");
        for(const item of board.items){
          if(item.boardType!==1||!record(item.data)||Number(item.data.type)!==0)continue;
          const r=reminderView(item.data);
          if(id(r.id)&&r.start_time_ms!==null)reminders.set(r.id,r);
        }
        if(board.items.length<50||reminders.size>=30)break;
      }
      return {status:"ok",data:{source:"zalo_group_board",complete:false,reminders:[...reminders.values()].slice(0,30)}};
    }catch(error){
      if(isZaloRateLimitError(error))throw error;
      logNpcReadFailure("list_reminders_board",error);
      return reject("reminder_unavailable");
    }
  }
  if(action==="send_file"){
    const attachment=validateFileInput(a);if(!attachment)return reject("invalid_file");
    const result=await runMutation(()=>api.sendMessage({msg:typeof a.caption==="string"?a.caption:"",attachments:[attachment]},groupId,1));
    return receipt(result.attachment?.[0]?.msgId);
  }
  if(action==="send_video"||action==="send_voice"){
    const video=action==="send_video";
    if(!keys(a,video?["base64","url","thumbnail","caption","duration_ms","width","height"]:["base64","url"]))return reject("invalid_media");
    if(video&&(!str(a.thumbnail,241000)||a.caption!==undefined&&(typeof a.caption!=="string"||a.caption.length>500||a.caption.includes("\0"))||
      ![a.duration_ms,a.width,a.height].every(v=>typeof v==="number"&&Number.isSafeInteger(v)&&v>0&&v<=600000)||
      Number(a.width)>4096||Number(a.height)>4096))return reject("invalid_video");
    let bytes:Buffer,thumb:Attachment|undefined;
    try{bytes=await bytesFrom(a,video?"video/mp4":"audio/mp4");if(!validMp4(bytes))return reject("invalid_media_bytes");}
    catch(e){const reason=e instanceof Error?e.message:"";return reject(["media_http_unavailable","media_content_type_unsupported","media_size_limit","media_source_invalid"].includes(reason)?reason:"media_download_failed");}
    if(video){try{thumb=await loadNpcDotImage(a.thumbnail as string);}catch{return reject("video_thumbnail_unavailable_or_invalid");}}
    return runMutation(async()=>{
      const uploaded=await api.uploadAttachment(file(bytes,video?"npc-video.mp4":"npc-voice.m4a"),groupId,1);
      const candidates=uploaded.filter(r=>r.fileType===(video?"video":"others"));
      const source=candidates.map(r=>r.fileUrl).find(providerMediaUrl);
      if(!source){logMediaUploadRejection(action,"source",candidates.find(r=>r.fileUrl)?.fileUrl);return reject("provider_upload_url_unavailable");}
      if(!video)return receipt((await api.sendVoice({voiceUrl:source},groupId,1)).msgId);
      const thumbnails=await api.uploadAttachment(thumb!,groupId,1);
      const previews=thumbnails.filter(r=>r.fileType==="image");
      const urls=previews.flatMap(r=>[r.normalUrl,r.thumbUrl]);
      const thumbnail=urls.find(providerMediaUrl);
      if(!thumbnail){logMediaUploadRejection(action,"thumbnail",urls.find(Boolean));return reject("provider_thumbnail_unavailable");}
      return receipt((await api.sendVideo({msg:a.caption as string|undefined,videoUrl:source,thumbnailUrl:thumbnail,
        duration:a.duration_ms as number,width:a.width as number,height:a.height as number},groupId,1)).msgId);
    });
  }
  return reject("unsupported_action");
}
