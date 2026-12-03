import type { BridgeMember, BridgeMention } from "./contracts.js";

export type NpcRichReply = {
  accountId: string; groupId: string; actorId: string; message: string;
  idempotencyKey: string; imageSource?: string; mentionNames?: string[];
  allowAll: boolean; deadlineUnixSeconds: number;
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
  if ((imageSource === undefined) === (names === undefined)) return null;
  if (imageSource !== undefined && (typeof imageSource !== "string" || !imageSource || imageSource.length > 241000)) return null;
  if (names !== undefined && (!Array.isArray(names) || names.length < 1 || names.length > 10 ||
      names.some(n => typeof n !== "string" || !n.trim() || n.length > 100 || /[\x00-\x1f\x7f]/u.test(n)))) return null;
  return {accountId,groupId,actorId,message,idempotencyKey,allowAll,deadlineUnixSeconds,
    ...(typeof imageSource === "string" ? {imageSource} : {}), ...(Array.isArray(names) ? {mentionNames:names as string[]} : {})};
}

const normalizedName = (name: string) => name.normalize("NFC").trim().replace(/\s+/gu," ").toLocaleLowerCase("vi");

// Never accept model-supplied UIDs. All target IDs come from the current provider directory.
export function buildNpcMentions(names: string[], body: string, members: BridgeMember[], actorId: string,
  botId: string, complete: boolean, allowAll: boolean): {message: string; mentions: BridgeMention[]} | null {
  if (names.length === 1 && normalizedName(names[0]!) === "@all") {
    return allowAll && body.length <= 1795 ? {message:`@all ${body}`,mentions:[{uid:"-1",pos:0,len:4}]} : null;
  }
  const mentions: BridgeMention[] = [];
  const selected = new Set<string>();
  let message = "";
  for (const raw of names) {
    const query = normalizedName(raw);
    if (query === "@all") return null;
    const eligible = members.filter(m => m.zaloUserId !== botId && /^[1-9]\d{0,159}$/.test(m.zaloUserId));
    // @self is bound to the authenticated request actor, not display name.
    // Named requests require a complete hydrated directory: never guess among duplicates.
    let matches = query === "@self" ? eligible.filter(m=>m.zaloUserId===actorId) :
      complete ? eligible.filter(m=>[m.displayName,m.zaloName ?? ""].some(n=>normalizedName(n)===query.replace(/^@/u,""))) : [];
    if (matches.length===0 && complete && query!=="@self") {
      const short=query.replace(/^@/u,"");
      if (short.length>=2 && !short.includes(" ")) matches=eligible.filter(m=>
        [m.displayName,m.zaloName??""].some(n=>normalizedName(n).split(/\s+/u).includes(short)));
    }
    if (matches.length !== 1) return null;
    const member=matches[0]!;
    if (selected.has(member.zaloUserId)) continue;
    if (!member.displayName.trim() || /^Zalo \d+$/u.test(member.displayName) || /[\x00-\x1f\x7f]/u.test(member.displayName)) return null;
    selected.add(member.zaloUserId);
    const label="@"+member.displayName.trim();
    mentions.push({uid:member.zaloUserId,pos:message.length,len:label.length});
    message+=label+" ";
  }
  message+=body;
  return mentions.length && message.length<=1800 ? {message,mentions} : null;
}
