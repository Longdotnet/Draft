import { normalizeId, normalizeMemberId } from "./pollLogic.js";

export type NpcDotScope = "private" | "group";
export type NpcDotEvent = {
  scope: NpcDotScope;
  accountId: string;
  threadId: string;
  senderId: string;
  messageId: string;
  text: string;
};

export function npcDotSettings(env: NodeJS.ProcessEnv = process.env) {
  return {
    enabled: env.NPC_DOT_ENABLED === "true",
    accountId: normalizeMemberId(env.NPC_DOT_ACCOUNT_ID),
    ownerId: normalizeMemberId(env.NPC_DOT_OWNER_ID),
    groupEnabled: env.NPC_DOT_GROUP_ENABLED === "true",
    groupIds: new Set((env.NPC_DOT_GROUP_IDS ?? "").split(",").map(normalizeId).filter(Boolean)),
  };
}

type Candidate = {
  accountId: string; botId: string; threadId: string; senderId: string;
  messageId: string; content: unknown; isSelf: boolean; msgType?: string;
  kind: "private" | "group" | "other"; trackedGroup: boolean;
};

export function selectNpcDotEvent(
  candidate: Candidate,
  config = npcDotSettings(),
): NpcDotEvent | null {
  const { accountId, botId, senderId, threadId, messageId, content } = candidate;
  if (!config.enabled || !config.accountId || accountId !== config.accountId ||
      !botId || candidate.isSelf || !senderId || senderId === botId ||
      !threadId || !messageId || messageId.length > 160) return null;
  let scope: NpcDotScope;
  let text: string;
  if (candidate.kind === "private") {
    if (!config.ownerId || senderId !== config.ownerId || threadId !== config.ownerId) return null;
    if (typeof content === "string") text = content.trim();
    else {
      // zca-js TAttachmentContent for webchat/chat.link, not arbitrary attachments.
      if (!content || typeof content !== "object" || Array.isArray(content) ||
          !["webchat", "chat.link"].includes(candidate.msgType ?? "")) return null;
      const { href, title, description } = content as Record<string, unknown>;
      if (typeof href !== "string") return null;
      try {
        const url = new URL(href);
        if (!["http:", "https:"].includes(url.protocol) || url.username || url.password) return null;
      } catch { return null; }
      text = [href.trim(), ...[title, description].filter((v): v is string =>
        typeof v === "string" && !!v.trim()).map(v => v.trim())].filter((v, i, a) => a.indexOf(v) === i).join("\n");
    }
    scope = "private";
  } else if (candidate.kind === "group") {
    if (!config.groupEnabled || !candidate.trackedGroup || !config.groupIds.has(threadId)) return null;
    if (typeof content !== "string") return null;
    text = content.trim();
    // Explicitly opt in per turn. Do not steal existing volleyball commands or
    // forward ambient conversation. A group Dot must be isolated from personal memory.
    const command = /^\/dot\s+([\s\S]+)$/iu.exec(text);
    if (!command?.[1]) return null;
    text = command[1].trim();
    scope = "group";
  } else return null;
  if (!text || text.length > 16000) return null;
  return { scope, accountId, threadId, senderId, messageId, text };
}

export function isNpcPrivateTarget(accountId: string, threadId: string, config = npcDotSettings()): boolean {
  return config.enabled && !!config.accountId && !!config.ownerId &&
    accountId === config.accountId && threadId === config.ownerId;
}
