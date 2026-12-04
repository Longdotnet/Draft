import type { BridgeMember, BridgeMention } from "./contracts.js";

export type NpcRichReply = {
  accountId: string; groupId: string; actorId: string; message: string;
  idempotencyKey: string; imageSource?: string; mentionNames?: string[];
  allowAll: boolean; deadlineUnixSeconds: number; originalMessageId?: string;
};

export function normalizeNpcRichReply(value: unknown): NpcRichReply | null {
  if (!value || typeof value !== "object") return null;
  const v = value as Record<string, unknown>;
  const {accountId, groupId, actorId, message, idempotencyKey, allowAll, deadlineUnixSeconds} = v;
  if (typeof accountId !== "string" || typeof groupId !== "string" || typeof actorId !== "string" ||
      ![accountId, groupId, actorId].every(x => /^[1-9]\d{0,159}$/.test(x)) || accountId === actorId ||
      typeof message !== "string" || !message.trim() || message.length > 1800 || message.includes("\0") ||
      typeof idempotencyKey !== "string" || !/^npc-dot:[a-f0-9]{64}:\d+$/.test(idempotencyKey) ||
      typeof allowAll !== "boolean" || typeof deadlineUnixSeconds !== "number" ||
      !Number.isSafeInteger(deadlineUnixSeconds) || deadlineUnixSeconds > Date.now()/1000+1805) return null;
  const imageSource = v.imageSource ?? undefined;
  const names = v.mentionNames ?? undefined;
  const originalMessageId = v.originalMessageId ?? undefined;
  if (originalMessageId !== undefined && (typeof originalMessageId !== "string" || !/^[1-9]\d{0,159}$/.test(originalMessageId))) return null;
  if ((imageSource === undefined) === (names === undefined)) return null;
  if (imageSource !== undefined && (typeof imageSource !== "string" || !imageSource || imageSource.length > 241000)) return null;
  if (names !== undefined && (!Array.isArray(names) || names.length < 1 || names.length > 10 ||
      names.some(n => typeof n !== "string" || !n.trim() || n.length > 100 || /[\x00-\x1f\x7f]/u.test(n)))) return null;
  return {accountId,groupId,actorId,message,idempotencyKey,allowAll,deadlineUnixSeconds,
    ...(typeof imageSource === "string" ? {imageSource} : {}), ...(Array.isArray(names) ? {mentionNames:names as string[]} : {}),
    ...(typeof originalMessageId === "string" ? {originalMessageId} : {})};
}

const normalizedName = (name: string) => name.normalize("NFC").trim().replace(/\s+/gu," ").toLocaleLowerCase("vi");
const foldedName = (name:string) => normalizedName(name).normalize("NFD").replace(/\p{M}/gu,"").replace(/đ/gu,"d")
  .replace(/[^\p{L}\p{N}]+/gu," ").trim();
// Reserved semantic selectors; keep ordinary full names on the exact-name path.
export function npcMentionSelector(raw:string):string{
  const value=normalizedName(raw);
  const q=foldedName(value);
  if(["@all","@everyone","@mn"].includes(value)||["mn","moi nguoi","tat ca","tat ca thanh vien","ca nhom","everyone"].includes(q))return "@all";
  if(["@others"].includes(value)||["moi nguoi tru tui","moi nguoi tru minh","moi nguoi tru toi","nhung nguoi con lai","tat ca tru toi","tat ca tru tui","tat ca tru minh"].includes(q))return "@others";
  if(["@self","tui","tôi","mình","chính tôi","chính mình","chính tui"].includes(value))return "@self";
  if(["truong nhom","chu nhom","group owner"].includes(q))return "@leader";
  if(["pho nhom","cac pho nhom","tat ca pho nhom"].includes(q))return "@deputies";
  if(["truong pho nhom","truong va pho nhom","cac truong pho nhom"].includes(q))return "@leaders";
  return value;
}
export const validMentionLabel=(name:string)=>!!name.trim()&&!/^Zalo \d+$/iu.test(name)&&!/[\x00-\x1f\x7f]/u.test(name);
export type NpcMentionContext={mentionedIds?:string[];quotedId?:string;leaderId?:string;deputyIds?:string[];rolesVerified?:boolean};
type Resolution={ok:true;members:BridgeMember[];all:boolean}|{ok:false;reason:string;query:string;candidates?:string[]};
const aliases=(m:BridgeMember)=>[m.displayName,m.zaloName??""].filter(validMentionLabel);
export function findNpcMentionCandidates(query:string,members:BridgeMember[]):BridgeMember[]{
  const name=normalizedName(query.replace(/^@/u,""));
  if(!name||/^\d+$/u.test(name))return [];
  const exact=members.filter(m=>aliases(m).some(n=>normalizedName(n)===name));
  if(exact.length)return exact;
  const fold=foldedName(name);
  if(fold.length<2)return [];
  const foldedExact=members.filter(m=>aliases(m).some(n=>foldedName(n)===fold));
  if(foldedExact.length)return foldedExact;
  const polite=fold.replace(/^(?:anh|chi|em|ban|bac|chu|co)\s+/u,"");
  const matches=(q:string)=>members.filter(m=>aliases(m).some(n=>(" "+foldedName(n)+" ").includes(" "+q+" ")));
  return polite===fold?matches(fold):matches(polite);
}

// All identities are selected from the live group, never from model-provided IDs.
export function resolveNpcMentionTargets(names:string[],members:BridgeMember[],actorId:string,botId:string,
  complete:boolean,allowAll:boolean,context:NpcMentionContext={}):Resolution{
  const eligible=[...new Map(members.filter(m=>m.zaloUserId!==botId&&/^[1-9]\d{0,159}$/.test(m.zaloUserId))
    .map(m=>[m.zaloUserId,m])).values()];
  const fail=(reason:string,query:string,candidates?:string[]):Resolution=>({ok:false,reason,query,...(candidates?{candidates}:{})});
  if(!names.length||names.length>10)return fail("invalid_targets","");
  const queries=names.map(npcMentionSelector);
  if(queries.includes("@all"))return queries.length===1&&allowAll?{ok:true,members:[],all:true}:fail("broadcast_forbidden","@all");
  const chosen=new Map<string,BridgeMember>();
  for(const query of queries){
    let matches:BridgeMember[]=[];
    let ids:string[]|undefined;
    if(query==="@self")ids=[actorId];
    else if(query==="@mentioned")ids=(context.mentionedIds??[]).filter(x=>x!==botId);
    else if(query==="@quoted")ids=context.quotedId?[context.quotedId]:[];
    else if(query==="@others"){
      if(!allowAll)return fail("broadcast_forbidden",query);
      if(!complete)return fail("directory_incomplete",query);
      ids=eligible.filter(m=>m.zaloUserId!==actorId).map(m=>m.zaloUserId);
    }else if(["@leader","@deputies","@leaders"].includes(query)){
      if(!context.rolesVerified)return fail("roles_unverified",query);
      ids=[...(query!=="@deputies"&&context.leaderId?[context.leaderId]:[]),
        ...(query!=="@leader"?context.deputyIds??[]:[])];
    }
    if(ids!==undefined){
      ids=[...new Set(ids)].filter(x=>x!==botId);
      matches=ids.map(id=>eligible.find(m=>m.zaloUserId===id)).filter((m):m is BridgeMember=>m!==undefined);
      if(!ids.length||matches.length!==ids.length)return fail("context_target_unavailable",query);
    }else{
      if(!complete)return fail("directory_incomplete",query);
      matches=findNpcMentionCandidates(query,eligible);
      if(matches.length>1)return fail("ambiguous_name",query,matches.slice(0,10).map(m=>m.displayName));
      if(!matches.length)return fail("name_not_found",query);
    }
    if(matches.some(m=>!validMentionLabel(m.displayName)))return fail("display_name_unavailable",query);
    for(const m of matches)chosen.set(m.zaloUserId,m);
    if(chosen.size>10)return fail("too_many_targets",query);
  }
  return chosen.size?{ok:true,members:[...chosen.values()],all:false}:fail("name_not_found","");
}

export function npcMentionFailure(result:Extract<Resolution,{ok:false}>):string{
  const q=result.query.slice(0,100);
  switch(result.reason){
    case "broadcast_forbidden":return "Chỉ Admin hoặc Super Admin được tag tất cả/mọi người còn lại. Không thể kết hợp @all với tên riêng.";
    case "ambiguous_name":return "Tên "+q+" chưa xác định duy nhất ("+(result.candidates??[]).join(", ")+"). Bạn chọn tag Zalo thật của người đó giúp mình nhé.";
    case "directory_incomplete":return "Danh bạ nhóm chưa đầy đủ, mình chưa thể xác định đúng người. Bạn có thể chọn tag Zalo thật hoặc thử lại.";
    case "roles_unverified":return "Chưa xác minh được trưởng/phó nhóm hiện tại.";
    case "context_target_unavailable":return "Không có đối tượng tag phù hợp trong tin nhắn hoặc nhóm hiện tại.";
    case "too_many_targets":return "Một tin chỉ hỗ trợ tối đa 10 người được tag riêng. Admin có thể yêu cầu @all nếu thực sự muốn gọi cả nhóm.";
    default:return "Chưa tìm được thành viên "+q+". Bạn cho mình tên hiển thị đầy đủ hoặc chọn tag Zalo thật nhé.";
  }
}

// Never accept model-supplied UIDs. All target IDs come from the current provider directory.
export function buildNpcMentions(names: string[], body: string, members: BridgeMember[], actorId: string,
  botId: string, complete: boolean, allowAll: boolean,context:NpcMentionContext={}): {message: string; mentions: BridgeMention[]} | null {
  const resolution=resolveNpcMentionTargets(names,members,actorId,botId,complete,allowAll,context);
  if(!resolution.ok)return null;
  if(resolution.all)return body.length<=1795?{message:`@all ${body}`,mentions:[{uid:"-1",pos:0,len:4}]}:null;
  const mentions: BridgeMention[] = [];
  let message = "";
  for (const member of resolution.members) {
    const label="@"+member.displayName.trim();
    mentions.push({uid:member.zaloUserId,pos:message.length,len:label.length});
    message+=label+" ";
  }
  message+=body;
  return mentions.length && message.length<=1800 ? {message,mentions} : null;
}
