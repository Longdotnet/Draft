import { createHash, randomUUID } from "node:crypto";
// The published 2.1.0 package points TypeScript at an invalid declaration entrypoint.
// Keep all untyped interaction isolated in this adapter while runtime exports remain valid.
import * as ZaloRuntime from "zca-js";
import { isZaloRateLimitError, upstreamErrorCode } from "./bridgeErrors.js";
import {
  boardEventDebounceKey,
  InboundMessageDeliveryGate,
} from "./inboundEventReliability.js";
import {
  activateListenerReplacement,
  beginIntentionalManualClose,
  cancelIntentionalManualClose,
  consumeIntentionalManualClose,
} from "./listenerReplacement.js";
import { wrapProviderReadApi } from "./providerApiBoundary.js";
import { zaloProviderTrafficGovernor } from "./zaloProviderTraffic.js";
import { consumesNpcCandidate, isNpcAddressCandidate, isNpcPrivateTarget, npcDotSettings, selectNpcDotEvent, type NpcDotEvent } from "./npcDotRouting.js";
import { loadNpcDotImage, npcDotImageFallback } from "./npcDotImage.js";
import { createNpcPollWithApi, npcPollMemberIds, type NpcPollInput } from "./npcPoll.js";
import { buildNpcMentions, resolveNpcMentionTargets, npcMentionFailure, validMentionLabel, findNpcMentionCandidates, npcMentionSelector, type NpcRichReply } from "./npcRichReply.js";
import { parseMentionSelection, resolveConditionalMention, buildConditionalMentionMessage } from "./npcConditionalMention.js";
import { readVerifiedNpcPoll } from "./npcGroupActions.js";
import { executeNpcActionWithApi, NpcOriginalCache, type NpcAction, type NpcActionApi, type NpcActionResult } from "./npcGroupActions.js";
import { NpcObservedHistory } from "./npcObservedHistory.js";
import type {
  BridgeBoardPage,
  BridgeGroup,
  BridgeGroupMemberDirectory,
  BridgeGroupRoles,
  BridgeHistoricalMessage,
  BridgeMember,
  BridgeMessageHistoryProbe,
  BridgeMention,
  BridgePoll,
  BridgeUserProfile,
  IncomingGroupMessageEvent,
  GroupMembershipChangedEvent,
  GroupPresenceSignalEvent,
  PollBoardChangedEvent,
  SendGroupMessageRequest,
  SendGroupVideoRequest,
  StartListenerRequest,
  ZaloCredentials,
} from "./contracts.js";
import {
  enrichMemberAvatars,
  type AvatarProfileApi,
} from "./avatarResolver.js";
import {
  mockCredentials,
  mockGroups,
  mockHistoricalMessages,
  mockMembers,
  mockPolls,
  mockUserProfiles,
} from "./mockData.js";
import {
  normalizeId,
  normalizeMember,
  normalizeMemberId,
  normalizePoll,
  isGroupMemberDirectoryComplete,
  shouldLoadGroupLinkDirectory,
  shouldRetryUnavailableGroupLinkDirectory,
  shouldIncludeOwnAccount,
} from "./pollLogic.js";
import {
  buildMessageHistoryProbe,
  buildUnsupportedMessageHistoryProbe,
  isHistoryEndpointUnavailable,
  normalizeHistoricalMessage,
  normalizeMessageQuote,
  normalizeUnixMs,
  type RawMessageQuote,
} from "./messageHistoryLogic.js";

type QrLoginStatus = "waiting_qr" | "waiting_scan" | "waiting_confirm" | "completed" | "expired" | "declined" | "failed";

type BridgeSendResult = {
  sent: boolean;
  mock: boolean;
  messageId: string | null;
  imageDelivered?: boolean;
  mentionDelivered?: boolean;
};

type MinimalZaloApi = AvatarProfileApi & {
  sendTypingEvent(threadId: string, type: number): Promise<{status: number}>;
  getOwnId(): string;
  getCookie(): { toJSON(): { cookies?: unknown[] } };
  leaveGroup(groupId: string, silent?: boolean): Promise<unknown>;
  fetchAccountInfo(): Promise<{ displayName?: string; zaloName?: string; avatar?: string }>;
  getAllGroups(): Promise<{ gridVerMap?: Record<string, string> }>;
  getGroupInfo(ids: string[]): Promise<{ gridInfoMap?: Record<string, Record<string, unknown>> }>;
  getGroupLinkDetail(groupId: string): Promise<{ link?: string; enabled?: number }>;
  getGroupLinkInfo(payload: { link: string; memberPage?: number }): Promise<Record<string, unknown>>;
  getListBoard(options: { page: number; count: number }, groupId: string): Promise<{
    items?: Array<{ boardType: number; data: Record<string, unknown> }>;
    count?: number;
  }>;
  getPollDetail(pollId: string): Promise<Record<string, unknown>>;
  createPoll(options: NpcPollInput & { expiredTime: number; allowAddNewOption: boolean; hideVotePreview: boolean; isAnonymous: boolean }, groupId: string): Promise<{poll_id?: unknown}>;
  getGroupMembersInfo(ids: string[]): Promise<{ profiles?: Record<string, Record<string, unknown>> }>;
  getUserInfo(ids: string[]): Promise<{
    changed_profiles?: Record<string, Record<string, unknown>>;
  }>;
  getGroupChatHistory(groupId: string, count?: number): Promise<{
    lastActionId?: string;
    lastActionIdOther?: string;
    more?: number;
    groupMsgs?: Array<{
      isSelf?: boolean;
      data?: {
        actionId?: string;
        msgId?: string;
        cliMsgId?: string;
        msgType?: string;
        uidFrom?: string;
        dName?: string;
        ts?: string | number;
        content?: unknown;
        quote?: RawMessageQuote;
      };
    }>;
  }>;
  undo(payload: { msgId: string | number; cliMsgId: string | number }, threadId: string, type?: number): Promise<{ status: number }>;
  listener: {
    on(event: "message", callback: (message: MinimalMessage) => unknown): void;
    on(event: "group_event", callback: (event: MinimalGroupEvent) => unknown): void;
    on(event: "typing", callback: (event: MinimalTyping) => unknown): void;
    on(event: "seen_messages", callback: (events: MinimalSeenMessage[]) => unknown): void;
    on(event: "error", callback: (error: unknown) => unknown): void;
    on(event: "closed", callback: (code: number, reason: string) => unknown): void;
    start(options?: { retryOnClose?: boolean }): void;
    stop(): void;
  };
  sendMessage(
    message: {
      msg: string;
      mentions?: BridgeMention[];
      attachments?: Array<string | { data: Buffer; filename: `${string}.${string}`; metadata: { totalSize: number } }>;
    },
    threadId: string,
    type: number,
  ): Promise<{
    message?: { msgId?: string | number } | null;
    attachment?: Array<{ msgId?: string | number }>;
  }>;
  sendVideo(
    options: {
      msg?: string;
      videoUrl: string;
      thumbnailUrl: string;
      duration?: number;
      width?: number;
      height?: number;
      ttl?: number;
    },
    threadId: string,
    type: number,
  ): Promise<{ msgId?: string | number }>;
  uploadAttachment(
    sources: Array<string | {
      data: Buffer;
      filename: `${string}.${string}`;
      metadata: { totalSize: number; width?: number; height?: number };
    }> | string | {
      data: Buffer;
      filename: `${string}.${string}`;
      metadata: { totalSize: number; width?: number; height?: number };
    },
    threadId: string,
    type: number,
  ): Promise<Array<{
    fileType: "image" | "video" | "others";
    fileUrl?: string;
    normalUrl?: string;
    thumbUrl?: string;
  }>>;
};

const npcOriginalMessages = new NpcOriginalCache();

type MinimalMessage = {
  type: number;
  threadId: string;
  isSelf: boolean;
  data: {
    msgId?: string;
    cliMsgId?: string;
    uidFrom?: string;
    dName?: string;
    ts?: string;
    content?: unknown;
    msgType?: string;
    mentions?: Array<{ uid?: string; pos?: number; len?: number }>;
    quote?: RawMessageQuote;
  };
};

type MinimalGroupEvent = {
  type: string;
  threadId: string;
  isSelf: boolean;
  data?: {
    sourceId?: string;
    creatorId?: string;
    time?: string | number;
    groupTopic?: Record<string, unknown> | null;
    extraData?: Record<string, unknown> | null;
    updateMembers?: Array<{ id?: string; dName?: string }> | null;
  };
};

type MinimalTyping = {
  type: number;
  threadId: string;
  isSelf: boolean;
  data: {
    uid?: string;
    ts?: string | number;
    gid?: string;
  };
};

type MinimalSeenMessage = {
  type: number;
  threadId: string;
  isSelf: boolean;
  data: {
    msgId?: string;
    groupId?: string;
    seenUids?: string[];
  };
};

type MinimalQrEvent = {
  type: number;
  data: Record<string, unknown> | null;
};

const outgoingIdempotency = new Map<string, { expiresAt: number; result: Promise<BridgeSendResult> }>();
const pendingBoardEvents = new Map<string, ReturnType<typeof setTimeout>>();
const inboundMessageGate = new InboundMessageDeliveryGate();
const npcDotInboundGate = new InboundMessageDeliveryGate();

type MinimalZaloClient = {
  login(credentials: ZaloCredentials): Promise<MinimalZaloApi>;
  loginQR(options: Record<string, unknown>, callback: (event: MinimalQrEvent) => void): Promise<MinimalZaloApi>;
};

const runtime = ZaloRuntime as unknown as {
  Zalo: new (options: Record<string, unknown>) => MinimalZaloClient;
  BoardType: { Poll: number };
  LoginQRCallbackEventType: {
    QRCodeGenerated: number;
    QRCodeExpired: number;
    QRCodeScanned: number;
    QRCodeDeclined: number;
    GotLoginInfo: number;
  };
  ThreadType: { Group: number; User: number };
};
const { Zalo, BoardType, LoginQRCallbackEventType, ThreadType } = runtime;

export type QrLoginSession = {
  id: string;
  status: QrLoginStatus;
  qrImageBase64: string | null;
  displayName: string | null;
  avatarUrl: string | null;
  accountZaloId: string | null;
  credentials: ZaloCredentials | null;
  error: string | null;
  expiresAt: string;
};

const qrSessions = new Map<string, QrLoginSession>();
const apiCache = new Map<string, { api: MinimalZaloApi; lastUsed: number }>();
const activeListeners = new Map<string, ActiveListener>();
const outboundCliMsgIds = new Map<string, { cliMsgId: string; expiresAt: number }>();
const unavailableGroupLinkDirectories = new Map<string, number>();
const unavailableGroupLinkDirectoryRetryMs = 15 * 60_000;
const mockMode = process.env.ZALO_BRIDGE_MOCK === "true";

type ActiveListener = {
  api: MinimalZaloApi | null;
  credentialFingerprint: string;
  groupIds: Set<string>;
  webhookUrl: string;
  webhookKey: string;
  botId: string;
  startedAt: number;
  pendingManualCloseEvents: number;
  npcHistory?: NpcObservedHistory;
};

function publicError(error: unknown): string {
  return error instanceof Error ? error.message : "Zalo request failed";
}

function logZaloOperationFailure(
  operation: string,
  error: unknown,
  context: Record<string, string | number | boolean | null> = {},
): void {
  // A recoverable/fallback read is allowed to degrade on ordinary provider failures,
  // but 429 is an explicit traffic-control signal. Let it escape immediately because
  // the concrete SDK-call boundary has already opened the shared account cooldown.
  if (isZaloRateLimitError(error)) throw error;
  console.warn("[Zalo bridge] Zalo operation failed", {
    operation,
    ...context,
    error: publicError(error),
  });
}

function fingerprint(credentials: ZaloCredentials): string {
  return createHash("sha256").update(JSON.stringify(credentials)).digest("hex");
}

function governReadApi(credentials: ZaloCredentials, api: MinimalZaloApi): MinimalZaloApi {
  return wrapProviderReadApi(api, (operation, action) =>
    zaloProviderTrafficGovernor.runWithCredentials(credentials, action, operation));
}

async function getApi(credentials: ZaloCredentials, governLogin = true): Promise<MinimalZaloApi> {
  const key = fingerprint(credentials);
  const cached = apiCache.get(key);
  if (cached && Date.now() - cached.lastUsed < 10 * 60_000) {
    cached.lastUsed = Date.now();
    return governReadApi(credentials, cached.api);
  }

  const zalo = new Zalo({ logging: false, checkUpdate: false, selfListen: true });
  const api = governLogin
    ? await zaloProviderTrafficGovernor.runWithCredentials(
        credentials,
        () => zalo.login(credentials),
        "sdk.login",
      )
    : await zalo.login(credentials);
  apiCache.set(key, { api, lastUsed: Date.now() });
  return governReadApi(credentials, api);
}

function normalizeMentions(value: MinimalMessage["data"]["mentions"]): BridgeMention[] {
  if (!Array.isArray(value)) return [];
  return value
    .map((mention) => ({
      uid: normalizeMemberId(String(mention.uid ?? "")),
      pos: Number(mention.pos ?? 0),
      len: Number(mention.len ?? 0),
    }))
    .filter((mention) => mention.uid.length > 0 && mention.pos >= 0 && mention.len > 0);
}

async function postWebhook(
  listener: ActiveListener,
  event: IncomingGroupMessageEvent | PollBoardChangedEvent | GroupMembershipChangedEvent | GroupPresenceSignalEvent | NpcDotEvent,
  webhookUrl = listener.webhookUrl,
) {
  let lastError: unknown;
  for (let attempt = 1; attempt <= 3; attempt += 1) {
    try {
      const response = await fetch(webhookUrl, {
        method: "POST",
        headers: {
          "content-type": "application/json",
          "x-zalo-bridge-key": listener.webhookKey,
        },
        body: JSON.stringify(event),
        signal: AbortSignal.timeout(45_000),
      });
      if (response.ok) return true;
      // A denied NPC candidate is not a transport fault; leave the existing group
      // business handlers intact. No retry and no forwarding to the Dot.
      if (webhookUrl.endsWith("/dot-events") && response.status === 403) return false;
      const body = await response.text();
      throw new Error(`VolleyDraft webhook returned ${response.status}: ${body.slice(0, 300)}`);
    } catch (error) {
      lastError = error;
      if (attempt < 3) await new Promise((resolve) => setTimeout(resolve, attempt * 1000));
    }
  }
  throw lastError;
}

function pollWebhookUrl(messageWebhookUrl: string): string {
  const parsed = new URL(messageWebhookUrl);
  parsed.pathname = /\/events\/?$/.test(parsed.pathname)
    ? parsed.pathname.replace(/\/events\/?$/, "/poll-events")
    : `${parsed.pathname.replace(/\/$/, "")}/poll-events`;
  return parsed.toString();
}

function membershipWebhookUrl(messageWebhookUrl: string): string {
  const parsed = new URL(messageWebhookUrl);
  parsed.pathname = /\/events\/?$/.test(parsed.pathname)
    ? parsed.pathname.replace(/\/events\/?$/, "/membership-events")
    : `${parsed.pathname.replace(/\/$/, "")}/membership-events`;
  return parsed.toString();
}

function presenceWebhookUrl(messageWebhookUrl: string): string {
  const parsed = new URL(messageWebhookUrl);
  parsed.pathname = /\/events\/?$/.test(parsed.pathname)
    ? parsed.pathname.replace(/\/events\/?$/, "/presence-events")
    : `${parsed.pathname.replace(/\/$/, "")}/presence-events`;
  return parsed.toString();
}

function readTopicValue(topic: Record<string, unknown> | null | undefined, ...keys: string[]): string | null {
  if (!topic) return null;
  for (const key of keys) {
    const value = topic[key];
    if (typeof value === "string" || typeof value === "number") return String(value);
  }
  return null;
}

function handleBoardEvent(accountId: string, listener: ActiveListener, event: MinimalGroupEvent) {
  if (event.type !== "update_board" && event.type !== "remove_board") return;
  const eventType: PollBoardChangedEvent["eventType"] = event.type;
  const groupId = normalizeId(event.threadId);
  if (!groupId || !listener.groupIds.has(groupId)) return;
  const topic = event.data?.groupTopic;
  const boardId = readTopicValue(topic, "topicId", "id", "pollId")
    ?? readTopicValue(event.data?.extraData, "topicId", "id", "pollId");
  const key = boardEventDebounceKey({ accountId, groupId, eventType, boardId });
  const pending = pendingBoardEvents.get(key);
  if (pending) clearTimeout(pending);
  pendingBoardEvents.set(key, setTimeout(() => {
    pendingBoardEvents.delete(key);
    const rawTimestamp = Number(event.data?.time ?? Date.now());
    const occurredAtUnixMs = Number.isFinite(rawTimestamp)
      ? rawTimestamp < 10_000_000_000 ? rawTimestamp * 1000 : rawTimestamp
      : Date.now();
    void postWebhook(listener, {
      accountId,
      groupId,
      eventType,
      actorId: normalizeMemberId(String(event.data?.sourceId ?? event.data?.creatorId ?? "")) || null,
      boardType: readTopicValue(topic, "type", "topicType", "boardType"),
      boardId,
      occurredAtUnixMs,
    }, pollWebhookUrl(listener.webhookUrl)).catch((error) =>
      console.error(`[Zalo listener ${accountId}] Failed to forward poll board event:`, error),
    );
  }, 1_500));
}

function handleMembershipEvent(accountId: string, listener: ActiveListener, event: MinimalGroupEvent) {
  if (event.type !== "join" && event.type !== "leave" && event.type !== "remove_member") return;
  const groupId = normalizeId(event.threadId);
  if (!groupId || !listener.groupIds.has(groupId)) return;

  const rawMembers = event.data?.updateMembers;
  if (!Array.isArray(rawMembers)) return;
  const members = rawMembers
    .map((member) => ({
      zaloUserId: normalizeMemberId(String(member?.id ?? "")),
      displayName: String(member?.dName ?? "").trim(),
    }))
    .filter((member) => member.zaloUserId.length > 0);
  const memberIds = [...new Set(members.map((member) => member.zaloUserId))].sort();
  if (memberIds.length === 0) return;

  // Only a provider-supplied timestamp proves when membership changed. Falling
  // back to Date.now() would mislabel observation time as an actual join date.
  const rawTimestamp = Number(event.data?.time);
  if (event.data?.time == null || !Number.isFinite(rawTimestamp) || rawTimestamp <= 0) {
    console.warn(`[Zalo listener ${accountId}] Ignored membership event without provider timestamp`);
    return;
  }
  const occurredAtUnixMs = rawTimestamp < 10_000_000_000
    ? rawTimestamp * 1000
    : rawTimestamp;
  const actorId = normalizeMemberId(String(event.data?.sourceId ?? event.data?.creatorId ?? "")) || null;
  const eventId = createHash("sha256")
    .update([accountId, groupId, event.type, String(occurredAtUnixMs), ...memberIds].join(":"))
    .digest("hex");

  const payload: GroupMembershipChangedEvent = {
    accountId,
    groupId,
    eventType: event.type,
    actorId,
    memberIds,
    eventId,
    occurredAtUnixMs,
    members,
  };
  void postWebhook(listener, payload, membershipWebhookUrl(listener.webhookUrl)).catch((error) =>
    console.error(`[Zalo listener ${accountId}] Failed to forward membership event:`, error),
  );
}

function handleTypingEvent(accountId: string, listener: ActiveListener, event: MinimalTyping) {
  if (event.type !== ThreadType.Group || event.isSelf) return;
  const groupId = normalizeId(event.data?.gid ?? event.threadId);
  if (!groupId || !listener.groupIds.has(groupId)) return;
  const memberId = normalizeMemberId(String(event.data?.uid ?? ""));
  if (!memberId || memberId === listener.botId) return;

  const providerOccurredAtUnixMs = normalizeUnixMs(event.data?.ts);
  const payload: GroupPresenceSignalEvent = {
    accountId,
    groupId,
    eventType: "typing",
    memberIds: [memberId],
    messageId: null,
    providerOccurredAtUnixMs: providerOccurredAtUnixMs > 0 ? providerOccurredAtUnixMs : null,
    observedAtUnixMs: Date.now(),
  };
  void postWebhook(listener, payload, presenceWebhookUrl(listener.webhookUrl)).catch((error) =>
    console.error(`[Zalo listener ${accountId}] Failed to forward typing presence signal:`, error),
  );
}

function handleSeenMessages(accountId: string, listener: ActiveListener, events: MinimalSeenMessage[]) {
  if (!Array.isArray(events) || events.length === 0) return;
  const observedAtUnixMs = Date.now();
  for (const event of events) {
    if (event.type !== ThreadType.Group || event.isSelf) continue;
    const groupId = normalizeId(event.data?.groupId ?? event.threadId);
    if (!groupId || !listener.groupIds.has(groupId)) continue;
    const memberIds = [...new Set((event.data?.seenUids ?? [])
      .map((uid) => normalizeMemberId(String(uid ?? "")))
      .filter((uid) => uid.length > 0 && uid !== listener.botId))]
      .sort();
    if (memberIds.length === 0) continue;

    const payload: GroupPresenceSignalEvent = {
      accountId,
      groupId,
      eventType: "seen",
      memberIds,
      messageId: normalizeId(event.data?.msgId ?? "") || null,
      providerOccurredAtUnixMs: null,
      observedAtUnixMs,
    };
    void postWebhook(listener, payload, presenceWebhookUrl(listener.webhookUrl)).catch((error) =>
      console.error(`[Zalo listener ${accountId}] Failed to forward seen presence signal:`, error),
    );
  }
}

async function handleIncomingMessage(accountId: string, listener: ActiveListener, message: MinimalMessage) {
  const dotConfig=npcDotSettings();
  const dotEvent = selectNpcDotEvent({
    accountId,
    botId: listener.botId,
    threadId: message.type === ThreadType.User ? normalizeMemberId(message.threadId) : normalizeId(message.threadId),
    senderId: normalizeMemberId(message.data.uidFrom),
    messageId: normalizeId(message.data.msgId || message.data.cliMsgId),
    content: message.data.content,
    msgType: message.data.msgType,
    isSelf: message.isSelf,
    kind: message.type === ThreadType.User ? "private" : message.type === ThreadType.Group ? "group" : "other",
    trackedGroup: listener.groupIds.has(normalizeId(message.threadId)),
    mentionedBot: normalizeMentions(message.data.mentions).some(mention => mention.uid === listener.botId),
    repliesToBot: normalizeMessageQuote(message.data.quote)?.senderId === listener.botId,
    repliesToOther: !!message.data.quote && normalizeMessageQuote(message.data.quote)?.senderId !== listener.botId,
    quote: message.data.quote,
    mentions: normalizeMentions(message.data.mentions),
  },dotConfig);
  // Preserve the native envelope for the Draft domain ownership decision. The
  // backend must use the actual quote, actor and mention spans, not Dot prompt text.
  const original = message.type === ThreadType.Group && typeof message.data.content === "string" ? {
    accountId, botId: listener.botId, groupId: normalizeId(message.threadId),
    messageId: normalizeId(message.data.msgId || message.data.cliMsgId || ""),
    senderId: normalizeMemberId(String(message.data.uidFrom ?? "")),
    senderName: String(message.data.dName || `Zalo ${message.data.uidFrom}`),
    content: message.data.content, mentions: normalizeMentions(message.data.mentions),
    mentionedBot: normalizeMentions(message.data.mentions).some(m => m.uid === listener.botId),
    sentAtUnixMs: (() => { const ts = Number(message.data.ts ?? Date.now()); return ts < 10_000_000_000 ? ts * 1000 : ts; })(),
    quote: normalizeMessageQuote(message.data.quote),
  } : undefined;
  if(!dotEvent && message.type===ThreadType.Group && !message.isSelf &&
     accountId===dotConfig.accountId && dotConfig.enabled &&
     isNpcAddressCandidate(message.data.content))
    console.info("[NPC] addressed candidate not routed",JSON.stringify({reason:"invocation_or_scope_not_matched"}));
  if (dotEvent) {
    // Keep this event separate from the existing group analytics / business handlers.
    const reservation = npcDotInboundGate.reserve(accountId,
      JSON.stringify([dotEvent.scope, dotEvent.threadId, dotEvent.senderId, dotEvent.messageId]));
    if (!reservation) return;
    if (dotEvent.scope === "group") npcOriginalMessages.remember(accountId,dotEvent.threadId,dotEvent.senderId,dotEvent.messageId,message.data);
    try {
      const url = new URL(listener.webhookUrl);
      url.pathname = url.pathname.replace(/\/events\/?$/, "/dot-events");
      if (!url.pathname.endsWith("/dot-events")) throw new Error("Invalid NPC event endpoint");
      const accepted = await postWebhook(listener, original ? { ...dotEvent, original } : dotEvent, url.toString());
      if(dotEvent.scope==="group"&&!accepted)
        console.info("[NPC] routed candidate not accepted",JSON.stringify({reason:"draft_http_403",continuation:!!dotEvent.continuation}));
      npcDotInboundGate.commit(reservation);
      if(accepted&&dotEvent.scope==="group"&&!dotEvent.adminCommand&&!dotEvent.imageUrl&&activeListeners.get(accountId)===listener){
        (listener.npcHistory??=new NpcObservedHistory()).observe(dotEvent.threadId,message.data,message.isSelf,true);
      }
      if (consumesNpcCandidate(dotEvent, accepted,dotConfig)) return;
    } catch (error) {
      npcDotInboundGate.release(reservation);
      throw error;
    }
  }
  if (message.type !== ThreadType.Group) return;
  const groupId = normalizeId(message.threadId);
  if(!dotEvent&&activeListeners.get(accountId)===listener)
    listener.npcHistory?.observe(groupId,message.data,message.isSelf);
  if (!listener.groupIds.has(groupId)) return;

  if (message.isSelf) {
    const messageId = normalizeId(String(message.data.msgId ?? ""));
    const cliMsgId = normalizeId(String(message.data.cliMsgId ?? ""));
    if (messageId && cliMsgId) {
      outboundCliMsgIds.set(`${accountId}:${groupId}:${messageId}`, {
        cliMsgId,
        expiresAt: Date.now() + 30 * 24 * 60 * 60_000,
      });
    }
    return;
  }
  if (typeof message.data.content !== "string") return;

  const messageId = normalizeId(String(message.data.msgId || message.data.cliMsgId || ""));
  const senderId = normalizeMemberId(String(message.data.uidFrom ?? ""));
  if (!messageId || !senderId || senderId === listener.botId) return;
  const reservation = inboundMessageGate.reserve(accountId, messageId);
  if (!reservation) return;

  const mentions = normalizeMentions(message.data.mentions);
  const rawTimestamp = Number(message.data.ts ?? Date.now());
  const sentAtUnixMs = rawTimestamp < 10_000_000_000 ? rawTimestamp * 1000 : rawTimestamp;
  try {
    await postWebhook(listener, {
      accountId,
      botId: listener.botId,
      groupId,
      messageId,
      senderId,
      senderName: String(message.data.dName || `Zalo ${senderId}`),
      content: message.data.content,
      mentions,
      mentionedBot: mentions.some((mention) => mention.uid === listener.botId),
      sentAtUnixMs,
      quote: normalizeMessageQuote(message.data.quote),
    });
    inboundMessageGate.commit(reservation);
  } catch (error) {
    inboundMessageGate.release(reservation);
    throw error;
  }
}

function attachListenerHandlers(accountId: string, listener: ActiveListener): void {
  if (!listener.api) return;
  listener.api.listener.on("message", (message) => {
    void handleIncomingMessage(accountId, listener, message).catch((error) =>
      console.error(`[Zalo listener ${accountId}] Failed to forward message:`, error),
    );
  });
  listener.api.listener.on("group_event", (event) => {
    handleBoardEvent(accountId, listener, event);
    handleMembershipEvent(accountId, listener, event);
  });
  listener.api.listener.on("typing", (event) => {
    handleTypingEvent(accountId, listener, event);
  });
  listener.api.listener.on("seen_messages", (events) => {
    handleSeenMessages(accountId, listener, events);
  });
  listener.api.listener.on("error", (error) => console.error(`[Zalo listener ${accountId}]`, error));
  listener.api.listener.on("closed", (code, reason) => {
    if (consumeIntentionalManualClose(listener, code)) {
      console.info(`[Zalo listener ${accountId}] ignored intentional close (${code}): ${reason}`);
      return;
    }
    if (activeListeners.get(accountId) === listener) activeListeners.delete(accountId);
    console.warn(`[Zalo listener ${accountId}] closed (${code}): ${reason}`);
  });
}

function stopForReplacement(listener: ActiveListener): void {
  if (!listener.api) return;
  beginIntentionalManualClose(listener);
  try {
    listener.api.listener.stop();
  } catch (error) {
    cancelIntentionalManualClose(listener);
    throw error;
  }
}

function activateListener(accountId: string, listener: ActiveListener): void {
  if (!listener.api) return;
  activeListeners.set(accountId, listener);
  try {
    listener.api.listener.start({ retryOnClose: true });
  } catch (error) {
    if (activeListeners.get(accountId) === listener) activeListeners.delete(accountId);
    throw error;
  }
}

export async function startListener(request: StartListenerRequest) {
  const accountId = normalizeMemberId(request.accountId);
  const groupIds = new Set(request.groupIds.map(normalizeId).filter(Boolean));
  const credentialFingerprint = fingerprint(request.credentials);
  const current = activeListeners.get(accountId);

  if (current && current.credentialFingerprint === credentialFingerprint) {
    current.groupIds = groupIds;
    current.webhookUrl = request.webhookUrl;
    current.webhookKey = request.webhookKey;
    return { accountId, botId: current.botId, startedAt: current.startedAt, groupCount: groupIds.size };
  }

  if (mockMode) {
    const startedAt = Date.now();
    activeListeners.set(accountId, {
      api: null,
      credentialFingerprint,
      groupIds,
      webhookUrl: request.webhookUrl,
      webhookKey: request.webhookKey,
      botId: accountId,
      startedAt,
      pendingManualCloseEvents: 0,
    });
    return { accountId, botId: accountId, startedAt, groupCount: groupIds.size };
  }

  let listener: ActiveListener;
  try {
    listener = await activateListenerReplacement({
      prepare: async () => {
        // listener.start is already one account-governed lifecycle operation at the HTTP
        // boundary, so do not nest the login call into the same serialized governor.
        const api = await getApi(request.credentials, false);
        const candidate: ActiveListener = {
          api,
          credentialFingerprint,
          groupIds,
          webhookUrl: request.webhookUrl,
          webhookKey: request.webhookKey,
          botId: normalizeMemberId(api.getOwnId()),
          startedAt: Date.now(),
          pendingManualCloseEvents: 0,
        };
        attachListenerHandlers(accountId, candidate);
        return candidate;
      },
      deactivateCurrent: current?.api ? () => stopForReplacement(current) : undefined,
      activateCandidate: (candidate) => activateListener(accountId, candidate),
      reactivateCurrent: current?.api ? () => activateListener(accountId, current) : undefined,
    });
  } catch (error) {
    apiCache.delete(credentialFingerprint);
    console.error(`[Zalo listener ${accountId}] Failed to replace listener safely:`, error);
    throw error;
  }

  return { accountId, botId: listener.botId, startedAt: listener.startedAt, groupCount: groupIds.size };
}

export function stopListener(accountIdValue: string) {
  const accountId = normalizeMemberId(accountIdValue);
  const listener = activeListeners.get(accountId);
  listener?.api?.listener.stop();
  activeListeners.delete(accountId);
  return { stopped: Boolean(listener) };
}

export function getListenerStatuses() {
  return [...activeListeners.entries()].map(([accountId, listener]) => ({
    accountId,
    botId: listener.botId,
    startedAt: listener.startedAt,
    groupIds: [...listener.groupIds],
  }));
}

export function getActiveListenerWebhookUrls(): string[] {
  return [...new Set([...activeListeners.values()].map((listener) => listener.webhookUrl))];
}

async function downloadImage(url: string) {
  const response = await fetch(url, { signal: AbortSignal.timeout(20_000) });
  if (!response.ok) throw new Error(`Cannot download configured image (${response.status})`);
  const data = Buffer.from(await response.arrayBuffer());
  if (data.length > 10 * 1024 * 1024) throw new Error("Configured image exceeds 10 MB");
  const contentType = response.headers.get("content-type") ?? "image/jpeg";
  const extension = contentType.includes("png") ? "png" : contentType.includes("webp") ? "webp" : "jpg";
  return { data, filename: `location.${extension}` as `${string}.${string}`, metadata: { totalSize: data.length } };
}

export function decodeInlineImage(request: SendGroupMessageRequest) {
  const encoded = request.imageBase64?.trim();
  if (!encoded) return null;
  if (!/^[A-Za-z0-9+/]+={0,2}$/.test(encoded) || encoded.length % 4 !== 0) {
    throw new Error("Inline image is not valid base64");
  }

  const data = Buffer.from(encoded, "base64");
  if (data.length === 0) throw new Error("Inline image is empty");
  if (data.length > 10 * 1024 * 1024) throw new Error("Inline image exceeds 10 MB");

  const contentType = request.imageContentType?.trim().toLowerCase() ?? "image/png";
  const extension = contentType === "image/webp"
    ? "webp"
    : contentType === "image/jpeg" || contentType === "image/jpg"
      ? "jpg"
      : "png";
  const requestedName = request.imageFileName?.trim() ?? `team-result.${extension}`;
  const baseName = requestedName
    .replace(/[^a-zA-Z0-9._-]/g, "-")
    .replace(/\.[^.]+$/, "")
    .slice(0, 80) || "team-result";
  const filename = `${baseName}.${extension}` as `${string}.${string}`;
  return { data, filename, metadata: { totalSize: data.length } };
}

export function decodeInlineVideo(request: SendGroupVideoRequest) {
  const encoded = request.videoBase64?.trim();
  if (!encoded) return null;
  if (!/^[A-Za-z0-9+/]+={0,2}$/.test(encoded) || encoded.length % 4 !== 0) {
    throw new Error("Inline video is not valid base64");
  }

  const data = Buffer.from(encoded, "base64");
  if (data.length === 0) throw new Error("Inline video is empty");
  if (data.length > 8 * 1024 * 1024) throw new Error("Inline video exceeds 8 MB");

  const contentType = request.videoContentType?.trim().toLowerCase() ?? "video/mp4";
  if (contentType !== "video/mp4") throw new Error("Inline video must be video/mp4");
  const requestedName = request.videoFileName?.trim() ?? "trend-music.mp4";
  const baseName = requestedName
    .replace(/[^a-zA-Z0-9._-]/g, "-")
    .replace(/\.[^.]+$/, "")
    .slice(0, 80) || "trend-music";
  const filename = `${baseName}.mp4` as `${string}.${string}`;
  return { data, filename, metadata: { totalSize: data.length } };
}

export function decodeInlineVideoThumbnail(request: SendGroupVideoRequest) {
  const encoded = request.thumbnailBase64?.trim();
  if (!encoded) return null;
  if (!/^[A-Za-z0-9+/]+={0,2}$/.test(encoded) || encoded.length % 4 !== 0) {
    throw new Error("Inline video thumbnail is not valid base64");
  }
  const data = Buffer.from(encoded, "base64");
  if (data.length === 0) throw new Error("Inline video thumbnail is empty");
  if (data.length > 2 * 1024 * 1024) throw new Error("Inline video thumbnail exceeds 2 MB");
  const contentType = request.thumbnailContentType?.trim().toLowerCase() ?? "image/jpeg";
  const extension = contentType === "image/png"
    ? "png"
    : contentType === "image/webp"
      ? "webp"
      : contentType === "image/jpeg" || contentType === "image/jpg"
        ? "jpg"
        : null;
  if (!extension) throw new Error("Inline video thumbnail must be jpeg, png or webp");
  const requestedName = request.thumbnailFileName?.trim() ?? `trend-music-thumb.${extension}`;
  const baseName = requestedName
    .replace(/[^a-zA-Z0-9._-]/g, "-")
    .replace(/\.[^.]+$/, "")
    .slice(0, 80) || "trend-music-thumb";
  const filename = `${baseName}.${extension}` as `${string}.${string}`;
  return {
    data,
    filename,
    metadata: {
      totalSize: data.length,
      width: request.width && request.width > 0 ? Math.trunc(request.width) : 720,
      height: request.height && request.height > 0 ? Math.trunc(request.height) : 1280,
    },
  };
}

export async function leaveGroup(accountId: string, groupId: string): Promise<{ left: boolean; mock: boolean }> {
  const account = normalizeMemberId(accountId);
  const target = normalizeId(groupId);
  const listener = activeListeners.get(account);
  if (!listener) throw new Error("Zalo listener is not active for this account");
  if (!target) throw new Error("Group ID is required");
  if (mockMode) {
    console.info(`[Zalo mock] leave group ${target} for account ${account}`);
    return { left: true, mock: true };
  }
  if (!listener.api) throw new Error("Zalo provider API is not available for group leave");
  await listener.api.leaveGroup(target, false);
  console.info(`[Zalo bridge] left group ${target} for account ${account}`);
  return { left: true, mock: false };
}

export async function createNpcGroupPoll(accountId: string, groupId: string, actorId: string, poll: NpcPollInput, deadlineUnixSeconds: number) {
  const expired = () => Date.now() >= deadlineUnixSeconds * 1000;
  const rejected = (reason: string) => {
    console.info("[Zalo bridge] npc.poll.rejected", { reason });
    return { created: false, mock: false, pollId: null, reason };
  };
  if (expired()) return rejected("deadline_expired");
  const listener = activeListeners.get(accountId);
  if (mockMode || !listener?.api || accountId === actorId) throw new Error("Native poll provider unavailable");
  const api = listener.api;
  // Recheck actual membership from the current provider, not from the model.
  // Listener API already wraps read methods in the provider governor.
  // An outer governor here would acquire the same serialized lock twice.
  const info = await api.getGroupInfo([groupId]);
  const group = info.gridInfoMap?.[groupId];
  if (!group) return rejected("group_info_unavailable");
  const ids = npcPollMemberIds(group);
  if (!ids.has(actorId) && (Number(group.totalMember ?? 0) > ids.size || Number(group.hasMoreMember ?? 0) > 0)) {
    try {
      // Existing read-only directory fallback; do not create/change an invite link.
      const linked = await getMembersFromGroupLink(api, groupId);
      for (const member of linked.members) ids.add(member.zaloUserId);
    } catch {
      return rejected("membership_directory_unavailable");
    }
  }
  if (!ids.has(actorId)) return rejected("actor_membership_unverified");
  if (activeListeners.get(accountId) !== listener) throw new Error("Native poll listener changed");
  return zaloProviderTrafficGovernor.runWithAccount(accountId, async () => {
    if (expired()) return rejected("deadline_expired");
    if (activeListeners.get(accountId) !== listener) throw new Error("Native poll listener changed");
    return createNpcPollWithApi(api, groupId, poll);
  }, "npc.poll.create");
}

// Shared live membership evidence for read-only preflight and actual native send.
async function npcMentionDirectory(api:MinimalZaloApi,groupId:string,group:Record<string,unknown>,
  accountId:string,actorId:string,originalMessageId:string,full:boolean){
  const ids=npcPollMemberIds(group),ownId=normalizeMemberId(api.getOwnId());
  const expected=Number(group.totalMember??0),creator=normalizeMemberId(group.creatorId);
  const admins=Array.isArray(group.adminIds)?group.adminIds.map(normalizeMemberId):[];
  let seeds=membersFromCurrentList(group.currentMems);
  if((full||!ids.has(actorId))&&(expected>ids.size+(ids.has(ownId)?0:1)||Number(group.hasMoreMember??0)>0)){
    try{
      const linked=await getMembersFromGroupLink(api,groupId);
      for(const m of linked.members)ids.add(m.zaloUserId);
      seeds=[...new Map([...seeds,...linked.members].map(m=>[m.zaloUserId,m])).values()];
    }catch{/* incomplete directory stays incomplete */}
  }
  const context=npcOriginalMessages.mentionContext(accountId,groupId,actorId,originalMessageId);
  const labels=npcOriginalMessages.displayNames(accountId,groupId,actorId,originalMessageId);
  const rolesVerified=!!creator&&Array.isArray(group.adminIds)&&[creator,...admins].every(x=>
    /^[1-9]\d{0,159}$/.test(x)&&(x===ownId||ids.has(x)));
  const targets=full?[...ids].filter(id=>id!==ownId):[actorId];
  const members=ids.has(actorId)&&targets.length<=1000?await resolveMembers(api,targets,
    seeds.filter(m=>validMentionLabel(m.displayName))):[];
  const complete=full&&expected>0&&ids.size+(ids.has(ownId)?0:1)>=expected&&
    members.length===targets.length&&members.every(m=>validMentionLabel(m.displayName));
  // A trusted original-message label can recover a single native target, but
  // must not turn a partially hydrated directory into a complete named lookup.
  for(const m of members){
    const label=labels.get(m.zaloUserId);
    if(!validMentionLabel(m.displayName)&&label&&validMentionLabel(label))m.displayName=label;
  }
  return {members,complete,ownId,ids,expected,context:{...context,rolesVerified,leaderId:creator,
    deputyIds:admins.filter(x=>x!==creator)}};
}

export async function sendNpcRichGroupMessage(request: NpcRichReply): Promise<BridgeSendResult> {
  const {accountId,groupId,actorId,deadlineUnixSeconds,imageSource,mentionNames,allowAll}=request;
  const listener=activeListeners.get(accountId);
  if (mockMode || !listener?.api || Date.now()>=deadlineUnixSeconds*1000) throw new Error("NPC group rich reply unavailable");
  const api=listener.api;
  // Read methods already have provider traffic governance. Do not acquire the
  // mutation lock until directory resolution/download have completed.
  const group=(await api.getGroupInfo([groupId])).gridInfoMap?.[groupId];
  if (!group) throw new Error("NPC group information unavailable");
  const ids=npcPollMemberIds(group);
  const expected=Number(group.totalMember??0),ownId=normalizeMemberId(api.getOwnId());
  if (!ids.has(actorId) && (expected>ids.size+(ids.has(ownId)?0:1) || Number(group.hasMoreMember??0)>0)) {
    try {
      const linked=await getMembersFromGroupLink(api,groupId);
      for(const member of linked.members) ids.add(member.zaloUserId);
    } catch { /* Incomplete directory must fail closed below. */ }
  }
  if (!ids.has(actorId)) throw new Error("NPC group actor membership unverified");
  let message=request.message;
  let mentions: BridgeMention[] | undefined;
  let attachment: Awaited<ReturnType<typeof loadNpcDotImage>> | undefined;
  if (mentionNames) {
    const all=mentionNames.length===1&&npcMentionSelector(mentionNames[0]!)==="@all";
    const directory=all?{members:[],complete:false,context:{},ownId,ids}:
      await npcMentionDirectory(api,groupId,group,accountId,actorId,request.originalMessageId??"",
        mentionNames.some(n=>npcMentionSelector(n)!=="@self"));
    if(!directory.ids.has(actorId))throw new Error("NPC group actor membership unverified");
    const resolution=resolveNpcMentionTargets(mentionNames,directory.members,actorId,ownId,directory.complete,allowAll,directory.context);
    const plan=resolution.ok?buildNpcMentions(mentionNames,message,directory.members,actorId,ownId,directory.complete,allowAll,directory.context):null;
    if (plan) {message=plan.message;mentions=plan.mentions;}
    else message=resolution.ok?"Tin nhắn tag vượt quá giới hạn độ dài của Zalo.":npcMentionFailure(resolution);
  }
  if (imageSource) {
    try {attachment=await loadNpcDotImage(imageSource,fetch,true);}
    catch {message="Không thể gửi ảnh đính kèm: ảnh không khả dụng hoặc không được hỗ trợ.";}
  }
  return zaloProviderTrafficGovernor.runWithAccount(accountId,async()=>{
    if (activeListeners.get(accountId)!==listener || Date.now()>=deadlineUnixSeconds*1000) throw new Error("NPC rich reply expired or listener changed");
    return sendNpcRichGroupMessageWithApi(api,groupId,message,mentions,attachment,!!imageSource,!!mentionNames);
  },"message.send");
}

export async function executeNpcGroupAction(request:NpcAction):Promise<NpcActionResult>{
  const {accountId,groupId,actorId,deadlineUnixSeconds}=request;
  const listener=activeListeners.get(accountId);
  if(mockMode||!listener?.api)return {status:"rejected",reason:"native_provider_unavailable"};
  if(Date.now()>=deadlineUnixSeconds*1000)return {status:"rejected",reason:"deadline_expired"};
  const api=listener.api;
  const group=(await api.getGroupInfo([groupId])).gridInfoMap?.[groupId];
  if(!group)return {status:"rejected",reason:"group_info_unavailable"};
  const ids=npcPollMemberIds(group);
  if(!ids.has(actorId)&&(Number(group.totalMember??0)>ids.size||Number(group.hasMoreMember??0)>0)){
    try{for(const member of (await getMembersFromGroupLink(api,groupId)).members)ids.add(member.zaloUserId);}
    catch{return {status:"rejected",reason:"membership_directory_unavailable"};}
  }
  if(!ids.has(actorId))return {status:"rejected",reason:"actor_membership_unverified"};
  if(request.action==="resolve_mention_targets"||request.action==="send_conditional_mentions"){
    const sending=request.action==="send_conditional_mentions";
    const selection=parseMentionSelection(request.args,sending);
    if(!selection)return {status:"rejected",reason:"invalid_targets"};
    if(!npcOriginalMessages.get(accountId,groupId,actorId,request.messageId))return {status:"rejected",reason:"original_message_unavailable"};
    const poll=selection.target.kind==="poll"?await readVerifiedNpcPoll(api as unknown as NpcActionApi,groupId,selection.target.poll_id,Number(BoardType.Poll)):undefined;
    if(poll===null)return {status:"rejected",reason:"poll_not_verified_in_group"};
    const directory=await npcMentionDirectory(api,groupId,group,accountId,actorId,request.messageId,true);
    const result=resolveConditionalMention(selection,directory.members,actorId,directory.ownId,directory.complete,directory.context,poll);
    if(!result.ok)return {status:"rejected",reason:result.reason,data:{query:result.query}};
    const data={count:result.members.length,members:result.members.map(m=>({name:m.displayName,is_requester:m.zaloUserId===actorId})),departed:result.departed};
    if(activeListeners.get(accountId)!==listener||Date.now()>=deadlineUnixSeconds*1000)return {status:"rejected",reason:"request_no_longer_available"};
    if(!sending)return {status:"ok",data};
    if(!result.members.length)return {status:"rejected",reason:"empty_audience",data};
    const plan=buildConditionalMentionMessage(result.members,selection.text!);
    if(!plan)return {status:"rejected",reason:"mention_message_too_large"};
    return zaloProviderTrafficGovernor.runWithAccount(accountId,async()=>{
      if(activeListeners.get(accountId)!==listener||Date.now()>=deadlineUnixSeconds*1000)return {status:"rejected",reason:"request_no_longer_available"} as NpcActionResult;
      const sent=await sendNpcRichGroupMessageWithApi(api,groupId,plan.message,plan.mentions,undefined,false,true);
      if(!sent.mentionDelivered||!sent.messageId||!/^[1-9]\d{0,159}$/.test(sent.messageId))return {status:"uncertain",reason:"provider_receipt_missing"} as NpcActionResult;
      return {status:"ok",receiptId:sent.messageId,data} as NpcActionResult;
    },"npc.action.send_conditional_mentions");
  }
  if(request.action==="resolve_group_members"){
    const {names,query}=request.args;
    if(Object.keys(request.args).some(k=>k!=="names"&&k!=="query")||
       (names!==undefined&&(!Array.isArray(names)||names.length<1||names.length>10||
        names.some(n=>typeof n!=="string"||!n.trim()||n.length>100||/[\x00-\x1f\x7f]/u.test(n))))||
       (query!==undefined&&(typeof query!=="string"||!query.trim()||query.length>100||/[\x00-\x1f\x7f]/u.test(query)))||
       (names!==undefined&&query!==undefined))return {status:"rejected",reason:"invalid_targets"};
    if(!npcOriginalMessages.get(accountId,groupId,actorId,request.messageId))return {status:"rejected",reason:"original_message_unavailable"};
    const d=await npcMentionDirectory(api,groupId,group,accountId,actorId,request.messageId,true);
    if(!d.ids.has(actorId)||activeListeners.get(accountId)!==listener||Date.now()>=deadlineUnixSeconds*1000)
      return {status:"rejected",reason:"request_no_longer_available"};
    const view=(m:BridgeMember)=>({name:m.displayName,
      is_requester:m.zaloUserId===actorId,
      role:!d.context.rolesVerified?"unknown":m.zaloUserId===d.context.leaderId?"leader":
        d.context.deputyIds.includes(m.zaloUserId)?"deputy":"member"});
    const contextView={
      mentioned_members:d.members.filter(m=>d.context.mentionedIds?.includes(m.zaloUserId)&&validMentionLabel(m.displayName)).map(view),
      quoted_member:d.members.filter(m=>d.context.quotedId===m.zaloUserId&&validMentionLabel(m.displayName)).map(view)[0]??null
    };
    if(Array.isArray(names)){
      const result=resolveNpcMentionTargets(names as string[],d.members,actorId,d.ownId,d.complete,request.allowAdmin,d.context);
      console.info("[NPC] mention preflight",JSON.stringify({status:result.ok?"ok":"rejected",complete:d.complete,
        count:result.ok?result.members.length:0,...(!result.ok?{reason:result.reason}:{})}));
      if(!result.ok)return {status:"rejected",reason:result.reason,data:{query:result.query,candidates:result.candidates??[],
        complete:d.complete,message:npcMentionFailure(result),...contextView}};
      return {status:"ok",data:{complete:d.complete,broadcast:result.all,members:result.members.map(view),...contextView}};
    }
    const named=d.members.filter(m=>validMentionLabel(m.displayName));
    const found=typeof query==="string"?findNpcMentionCandidates(query,named):named;
    console.info("[NPC] member directory",JSON.stringify({complete:d.complete,count:found.length,rolesVerified:d.context.rolesVerified}));
    return {status:"ok",data:{complete:d.complete&&found.length<=100,roles_verified:d.context.rolesVerified,
      total_members:d.expected>0?d.expected:null,bot_excluded:true,members:found.slice(0,100).map(view),...contextView}};
  }
  // Internal owner-only permission reads. Use the already-connected SDK, not a
  // second login; never expose this directory through a model-callable action.
  if(request.action==="permission_directory"){
    const settings=npcDotSettings();
    if(!request.allowAdmin||actorId!==settings.ownerId||accountId!==settings.accountId||
      Object.keys(request.args).length!==0)return {status:"rejected",reason:"owner_required"};
    const ownId=normalizeMemberId(api.getOwnId());
    const creator=normalizeMemberId(group.creatorId);
    const admins=Array.isArray(group.adminIds)?group.adminIds.map(normalizeMemberId):[];
    const leaders=[...new Set([creator,...admins])].filter(x=>/^[1-9]\d{0,159}$/.test(x));
    let seeds=membersFromCurrentList(group.currentMems);
    const expected=Number(group.totalMember??0);
    if(expected>ids.size+(ids.has(ownId)?0:1)||Number(group.hasMoreMember??0)>0){
      try{const linked=await getMembersFromGroupLink(api,groupId);
        for(const m of linked.members)ids.add(m.zaloUserId);
        seeds=[...new Map([...seeds,...linked.members].map(m=>[m.zaloUserId,m])).values()];
      }catch{/* partial directory is reported, not invented */}
    }
    if(creator&&leaders.includes(creator))ids.add(creator);
    const targets=[...ids].filter(x=>x!==ownId);
    if(targets.length>1000)return {status:"rejected",reason:"directory_too_large"};
    const members=await resolveMembers(api,targets,seeds.filter(m=>m.displayName.trim()&&!/^Zalo \d+$/u.test(m.displayName)));
    const labels=npcOriginalMessages.displayNames(accountId,groupId,actorId,request.messageId);
    if(activeListeners.get(accountId)!==listener||Date.now()>=deadlineUnixSeconds*1000)return {status:"rejected",reason:"deadline_expired"};
    const verifiedRoles=!!creator&&Array.isArray(group.adminIds)&&admins.every(x=>/^[1-9]\d{0,159}$/.test(x))&&leaders.includes(creator)&&leaders.every(x=>x===ownId||ids.has(x));
    const complete=expected>0&&ids.size+(ids.has(ownId)?0:1)>=expected;
    console.info("[NPC] permission directory",{count:members.length,complete,rolesVerified:verifiedRoles});
    return {status:"ok",data:{members:members.map(m=>({uid:m.zaloUserId,name:/^Zalo \d+$/u.test(m.displayName)?labels.get(m.zaloUserId)??m.displayName:m.displayName})),
      complete,leaders,rolesVerified:verifiedRoles}};
  }
  const original=npcOriginalMessages.get(accountId,groupId,actorId,request.messageId);
  // The existing listener is a governed SDK proxy. Reads are individually paced;
  // only mutations acquire the outer provider lock, never nested read locks.
  const result=await executeNpcActionWithApi(api as unknown as NpcActionApi,request,original,Number(BoardType.Poll),
    fn=>zaloProviderTrafficGovernor.runWithAccount(accountId,async()=>{
      if(activeListeners.get(accountId)!==listener||Date.now()>=deadlineUnixSeconds*1000)
        throw new Error("NPC action expired or listener changed");
      return fn();
    },"npc.action."+request.action));
  if(request.action==="group_history"&&request.allowAdmin&&
     (result.status==="ok"||result.reason==="history_unavailable")&&
     activeListeners.get(accountId)===listener&&Date.now()<deadlineUnixSeconds*1000){
    const history=listener.npcHistory??=new NpcObservedHistory();
    history.enable(groupId);
    if(result.reason==="history_unavailable"){
      const messages=history.read(groupId,Number(request.args.hours),Number(request.args.limit));
      if(messages.length)return {status:"ok",data:{source:"observed_npc_group_text",complete:false,messages}};
    }
  }
  return result;
}

// A typing pulse is not a message and must not consume the normal reply path.
// The internal caller selects a live, authorized, accepted group job. Original
// event evidence prevents arbitrary destinations or scheduled turns.
const npcTypingLast = new Map<string, number>();
export async function sendNpcGroupTyping(accountId:string,groupId:string,actorId:string,messageId:string,deadlineUnixSeconds:number) {
  const listener=activeListeners.get(accountId);
  if(mockMode||!listener?.api||typeof listener.api.sendTypingEvent!=="function"||
     !npcOriginalMessages.get(accountId,groupId,actorId,messageId))return {sent:false,reason:"unavailable"};
  const api=listener.api;
  const key=JSON.stringify([accountId,groupId]);
  const now=Date.now();
  if(now>=deadlineUnixSeconds*1000)return {sent:false,reason:"expired"};
  if((npcTypingLast.get(key)??0)+3000>now)return {sent:false,reason:"coalesced"};
  for(const [k,v] of npcTypingLast)if(v<now-60000)npcTypingLast.delete(k);
  npcTypingLast.set(key,now);
  const result=await zaloProviderTrafficGovernor.tryRunIdleWithAccount(accountId,async()=>{
    if(activeListeners.get(accountId)!==listener||listener.api!==api||Date.now()>=deadlineUnixSeconds*1000)return false;
    const receipt=await api.sendTypingEvent(groupId,ThreadType.Group);
    // The SDK throws on provider error. No message ID exists for typing.
    console.info("[NPC] native typing provider accepted", {status:receipt?.status??null});
    return true;
  },"npc.typing");
  return {sent:result===true,reason:result===true?undefined:"provider_busy"};
}

export async function sendNpcRichGroupMessageWithApi(api: Pick<MinimalZaloApi,"sendMessage">, groupId: string,
  message: string, mentions: BridgeMention[] | undefined, attachment: Awaited<ReturnType<typeof loadNpcDotImage>> | undefined,
  requestedImage: boolean, requestedMentions: boolean): Promise<BridgeSendResult> {
  const sent=await api.sendMessage({msg:message,mentions,attachments:attachment?[attachment]:undefined},groupId,ThreadType.Group);
  const messageId=normalizeId(attachment?sent.attachment?.[0]?.msgId:sent.message?.msgId)||null;
  return {sent:true,mock:false,messageId,...(requestedImage?{imageDelivered:!!attachment&&!!messageId}:{}),
    ...(requestedMentions?{mentionDelivered:!!mentions?.length&&!!messageId}:{})};
}

export async function sendGroupMessage(request: SendGroupMessageRequest) {
  const idempotencyKey = request.idempotencyKey?.trim();
  const now = Date.now();
  for (const [key, entry] of outgoingIdempotency) {
    if (entry.expiresAt <= now) outgoingIdempotency.delete(key);
  }
  if (idempotencyKey) {
    const existing = outgoingIdempotency.get(idempotencyKey);
    if (existing && existing.expiresAt > now) return existing.result;
    const result = sendGroupMessageCore(request).catch((error) => {
      outgoingIdempotency.delete(idempotencyKey);
      throw error;
    });
    outgoingIdempotency.set(idempotencyKey, { expiresAt: now + 24 * 60 * 60 * 1000, result });
    return result;
  }
  return sendGroupMessageCore(request);
}

export async function sendNpcPrivateMessage(accountId: string, threadId: string, message: string, imageSource?: string, imageCaption?: string): Promise<BridgeSendResult> {
  if (!isNpcPrivateTarget(accountId, threadId)) throw new Error("NPC private target not authorized");
  const listener = activeListeners.get(accountId);
  if (!listener) throw new Error("Zalo listener is not active for this account");
  if (mockMode) return { sent: true, mock: true, messageId: null };
  if (!listener.api) throw new Error("Zalo provider API is not available");
  return sendNpcPrivateMessageWithApi(listener.api, threadId, message, imageSource, imageCaption);
}

export async function sendNpcPrivateMessageWithApi(api: Pick<MinimalZaloApi, "sendMessage">, threadId: string,
  message: string, imageSource?: string, imageCaption?: string): Promise<BridgeSendResult> {
  let attachment: Awaited<ReturnType<typeof loadNpcDotImage>> | undefined;
  if (imageSource) {
    try {
      attachment = await loadNpcDotImage(imageSource);
      message = imageCaption ?? message;
    }
    catch { if (!imageCaption) message = npcDotImageFallback(message, imageSource); }
  }
  // Only fall back before calling the provider; a failed/ambiguous provider send
  // must remain uncertain to avoid duplicate messages or images.
  const sent = await api.sendMessage({ msg: message, attachments: attachment ? [attachment] : undefined }, threadId, ThreadType.User);
  const messageId = normalizeId(attachment ? sent.attachment?.[0]?.msgId : sent.message?.msgId) || null;
  return { sent: true, mock: false, messageId, ...(imageSource ? { imageDelivered: !!attachment && !!messageId } : {}) };
}

export async function sendGroupVideo(request: SendGroupVideoRequest): Promise<BridgeSendResult> {
  const accountId = normalizeMemberId(request.accountId);
  const groupId = normalizeId(request.groupId);
  const listener = activeListeners.get(accountId);
  if (!listener) throw new Error("Zalo listener is not active for this account");
  if (!groupId) throw new Error("Group ID is required");

  if (mockMode) {
    console.log(`[Zalo mock video -> ${groupId}] ${request.message ?? ""}`);
    return { sent: true, mock: true, messageId: null };
  }
  if (!listener.api) throw new Error("Zalo provider API is not available for video send");

  return sendGroupVideoWithApi(listener.api, request, groupId);
}

export async function undoGroupMessage(
  accountIdValue: string,
  groupIdValue: string,
  messageIdValue: string,
  cliMsgIdValue?: string | null,
): Promise<{ undone: boolean; messageId: string; status: number | null }> {
  const accountId = normalizeMemberId(accountIdValue);
  const groupId = normalizeId(groupIdValue);
  const messageId = normalizeId(messageIdValue);
  const listener = activeListeners.get(accountId);
  if (!listener) throw new Error("Zalo listener is not active for this account");
  if (!listener.api) throw new Error("Zalo provider API is not available for undo");
  if (!groupId || !messageId) throw new Error("Group ID and message ID are required");
  if (mockMode) return { undone: true, messageId, status: 0 };
  const cacheKey = `${accountId}:${groupId}:${messageId}`;
  const cached = outboundCliMsgIds.get(cacheKey);
  if (cached && cached.expiresAt <= Date.now()) outboundCliMsgIds.delete(cacheKey);
  const cliMsgId = normalizeId(String(
    (cached && cached.expiresAt > Date.now() ? cached.cliMsgId : null) ?? cliMsgIdValue ?? "",
  ));
  if (!cliMsgId) {
    throw new Error("Outbound cliMsgId is unavailable; this message predates self-listen recall tracking");
  }
  const result = await listener.api.undo(
    { msgId: messageId, cliMsgId },
    groupId,
    ThreadType.Group,
  );
  outboundCliMsgIds.delete(cacheKey);
  return { undone: true, messageId, status: Number(result.status ?? 0) };
}

export type NativeVideoApi = {
  uploadAttachment: MinimalZaloApi["uploadAttachment"];
  sendVideo: MinimalZaloApi["sendVideo"];
};

export async function sendGroupVideoWithApi(
  api: NativeVideoApi,
  request: SendGroupVideoRequest,
  groupId: string,
): Promise<BridgeSendResult> {

  const inlineVideo = decodeInlineVideo(request);
  const inlineThumbnail = decodeInlineVideoThumbnail(request);
  const videoUrl = request.videoUrl?.trim();
  if (inlineVideo && videoUrl) throw new Error("Provide either videoBase64 or videoUrl, not both");
  if (!inlineVideo && !videoUrl) throw new Error("videoBase64 or videoUrl is required");

  if (inlineVideo) {
    if (!inlineThumbnail) throw new Error("thumbnailBase64 is required when videoBase64 is used");
    const [videoUploads, thumbnailUploads] = await Promise.all([
      api.uploadAttachment(inlineVideo, groupId, ThreadType.Group),
      api.uploadAttachment(inlineThumbnail, groupId, ThreadType.Group),
    ]);
    const uploadedVideo = videoUploads.find((item) => item.fileType === "video" && item.fileUrl);
    const uploadedThumbnail = thumbnailUploads.find((item) => item.fileType === "image" && (item.normalUrl || item.thumbUrl));
    if (!uploadedVideo?.fileUrl || !(uploadedThumbnail?.normalUrl || uploadedThumbnail?.thumbUrl)) {
      throw new Error("Zalo did not return playable uploaded video/thumbnail URLs");
    }
    const sent = await api.sendVideo(
      {
        msg: request.message?.trim() || undefined,
        videoUrl: uploadedVideo.fileUrl,
        thumbnailUrl: uploadedThumbnail.normalUrl ?? uploadedThumbnail.thumbUrl!,
        duration: request.durationMs && request.durationMs > 0 ? Math.trunc(request.durationMs) : undefined,
        width: request.width && request.width > 0 ? Math.trunc(request.width) : undefined,
        height: request.height && request.height > 0 ? Math.trunc(request.height) : undefined,
      },
      groupId,
      ThreadType.Group,
    );
    return {
      sent: true,
      mock: false,
      messageId: normalizeId(String(sent.msgId ?? "")) || null,
    };
  }

  const thumbnailUrl = request.thumbnailUrl?.trim();
  if (!thumbnailUrl) throw new Error("thumbnailUrl is required when videoUrl is used");
  const sent = await api.sendVideo(
    {
      msg: request.message?.trim() || undefined,
      videoUrl: videoUrl!,
      thumbnailUrl,
      duration: request.durationMs && request.durationMs > 0 ? Math.trunc(request.durationMs) : undefined,
      width: request.width && request.width > 0 ? Math.trunc(request.width) : undefined,
      height: request.height && request.height > 0 ? Math.trunc(request.height) : undefined,
    },
    groupId,
    ThreadType.Group,
  );
  return {
    sent: true,
    mock: false,
    messageId: normalizeId(String(sent.msgId ?? "")) || null,
  };
}

async function sendGroupMessageCore(request: SendGroupMessageRequest): Promise<BridgeSendResult> {
  const accountId = normalizeMemberId(request.accountId);
  const listener = activeListeners.get(accountId);
  if (!listener) throw new Error("Zalo listener is not active for this account");
  if (mockMode || !listener.api) {
    console.log(`[Zalo mock -> ${request.groupId}] ${request.message}`);
    return { sent: true, mock: true, messageId: null };
  }
  let attachments: Array<Awaited<ReturnType<typeof downloadImage>>> | undefined;
  const inlineImage = decodeInlineImage(request);
  if (inlineImage) {
    attachments = [inlineImage];
  } else if (request.imageUrl) {
    try {
      attachments = [await downloadImage(request.imageUrl)];
    } catch (error) {
      console.warn(`[Zalo message ${accountId}] Could not attach configured image:`, error);
    }
  }
  const sent = await listener.api.sendMessage(
    { msg: request.message, mentions: request.mentions, attachments },
    normalizeId(request.groupId),
    ThreadType.Group,
  );
  const messageId = normalizeId(String(sent.message?.msgId ?? sent.attachment?.[0]?.msgId ?? "")) || null;
  return { sent: true, mock: false, messageId };
}

function onQrEvent(session: QrLoginSession, event: MinimalQrEvent) {
  switch (event.type) {
    case LoginQRCallbackEventType.QRCodeGenerated:
      session.qrImageBase64 = String(event.data?.image ?? "");
      session.status = "waiting_scan";
      break;
    case LoginQRCallbackEventType.QRCodeScanned:
      session.displayName = String(event.data?.display_name ?? "");
      session.avatarUrl = String(event.data?.avatar ?? "");
      session.status = "waiting_confirm";
      break;
    case LoginQRCallbackEventType.QRCodeExpired:
      session.status = "expired";
      break;
    case LoginQRCallbackEventType.QRCodeDeclined:
      session.status = "declined";
      break;
    case LoginQRCallbackEventType.GotLoginInfo:
      session.credentials = {
        cookie: Array.isArray(event.data?.cookie) ? event.data.cookie : [],
        imei: String(event.data?.imei ?? ""),
        userAgent: String(event.data?.userAgent ?? ""),
        language: "vi",
      };
      break;
  }
}

async function runQrLogin(session: QrLoginSession) {
  if (mockMode) {
    session.status = "completed";
    session.qrImageBase64 = null;
    session.displayName = "Zalo Mock";
    session.accountZaloId = "mock-account";
    session.credentials = mockCredentials;
    return;
  }

  try {
    const zalo = new Zalo({ logging: true, checkUpdate: false });
    const api = await zalo.loginQR({}, (event: MinimalQrEvent) => onQrEvent(session, event));
    if (session.credentials) {
      const finalCookies = api.getCookie().toJSON().cookies;
      if (Array.isArray(finalCookies) && finalCookies.length > 0) {
        session.credentials = {
          ...session.credentials,
          cookie: finalCookies,
        };
      }
    }
    session.accountZaloId = normalizeMemberId(api.getOwnId());
    try {
      const account = await api.fetchAccountInfo();
      session.displayName = account.displayName || account.zaloName || session.displayName;
      session.avatarUrl = account.avatar || session.avatarUrl;
    } catch {
      // Login is still valid when optional profile enrichment fails.
    }
    session.status = "completed";
  } catch (error) {
    console.error("[Zalo QR] Login failed:", error);
    if (session.status !== "expired" && session.status !== "declined") {
      session.status = "failed";
      session.error = publicError(error);
    }
  }
}

export function createQrLogin(): QrLoginSession {
  const id = randomUUID();
  const session: QrLoginSession = {
    id,
    status: "waiting_qr",
    qrImageBase64: null,
    displayName: null,
    avatarUrl: null,
    accountZaloId: null,
    credentials: null,
    error: null,
    expiresAt: new Date(Date.now() + 120_000).toISOString(),
  };
  qrSessions.set(id, session);
  void runQrLogin(session);
  return session;
}

export function getQrLogin(id: string): QrLoginSession | null {
  return qrSessions.get(id) ?? null;
}

export async function getGroups(credentials: ZaloCredentials): Promise<BridgeGroup[]> {
  if (mockMode) return mockGroups;
  const api = await getApi(credentials);
  const list = await api.getAllGroups();
  const ids = Object.keys(list.gridVerMap ?? {});
  const groups: BridgeGroup[] = [];

  for (let offset = 0; offset < ids.length; offset += 50) {
    const batch = ids.slice(offset, offset + 50);
    let response: { gridInfoMap?: Record<string, Record<string, unknown>> };
    try {
      response = await api.getGroupInfo(batch);
    } catch (error) {
      logZaloOperationFailure("getGroupInfo.list", error, {
        groupCount: batch.length,
        offset,
      });
      for (const groupId of batch) {
        groups.push({
          id: normalizeId(groupId),
          name: `Nhóm Zalo ${normalizeId(groupId)}`,
          avatarUrl: null,
          totalMembers: 0,
        });
      }
      continue;
    }
    for (const groupId of batch) {
      const group = response.gridInfoMap?.[groupId];
      if (!group) {
        groups.push({
          id: normalizeId(groupId),
          name: `Nhóm Zalo ${normalizeId(groupId)}`,
          avatarUrl: null,
          totalMembers: 0,
        });
        continue;
      }
      groups.push({
        id: normalizeId(group.groupId || groupId),
        name: String(group.name ?? ""),
        avatarUrl: group.fullAvt ? String(group.fullAvt) : group.avt ? String(group.avt) : null,
        totalMembers: Number(group.totalMember || 0),
      });
    }
  }

  return groups.sort((left, right) => left.name.localeCompare(right.name, "vi"));
}

export async function getGroupMemberDirectory(
  credentials: ZaloCredentials,
  groupId: string,
): Promise<BridgeGroupMemberDirectory> {
  const normalizedGroupId = normalizeId(groupId);
  if (mockMode) {
    const group = mockGroups.find((item) => item.id === normalizedGroupId);
    if (!group) throw new Error("Group information is unavailable");
    return {
      groupId: normalizedGroupId,
      groupName: group.name,
      groupCreatedAtUnixMs: Date.now() - 365 * 86_400_000,
      expectedMemberCount: mockMembers.length,
      isComplete: true,
      members: mockMembers,
    };
  }

  const api = await getApi(credentials);
  let info: Record<string, unknown> | null = null;
  let primaryError: unknown = null;
  try {
    const response = await api.getGroupInfo([normalizedGroupId]);
    info = response.gridInfoMap?.[normalizedGroupId] ?? null;
  } catch (error) {
    primaryError = error;
    logZaloOperationFailure("getGroupInfo.members", error, {
      groupId: normalizedGroupId,
    });
  }

  const directMembers = membersFromCurrentList(info?.currentMems);
  const memberIds = new Set<string>([
    ...readMemberIds(info?.memberIds),
    ...directMembers.map((member) => member.zaloUserId),
  ]);
  let expectedMemberCount = Math.max(
    Number(info?.totalMember ?? 0),
    memberIds.size,
  );
  let groupName = String(info?.name ?? "");
  let groupCreatedAtUnixMs = normalizeUnixMs(info?.createdTime);
  let linkDirectoryComplete = false;

  // Zalo's group member payload commonly excludes the connected account
  // while totalMember includes it. Fill that exact one-member gap before
  // deciding whether the invite-link directory is still needed.
  const ownId = normalizeMemberId(api.getOwnId());
  if (shouldIncludeOwnAccount(
    expectedMemberCount,
    memberIds.size,
    ownId,
    memberIds.has(ownId),
  )) {
    try {
      const account = await api.fetchAccountInfo();
      const ownMember = normalizeMember(ownId, {
        id: ownId,
        displayName: account.displayName,
        zaloName: account.zaloName,
        avatar: account.avatar,
      });
      memberIds.add(ownId);
      directMembers.push(ownMember);
    } catch (error) {
      logZaloOperationFailure("fetchAccountInfo.members", error, {
        groupId: normalizedGroupId,
      });
    }
  }

  // getGroupInfo.memberIds is the authoritative UID directory. currentMems is
  // often only a hydrated subset, so comparing it with totalMember incorrectly
  // calls the invite-link endpoint even when every UID is already known.
  const groupLinkDirectoryKey = `${fingerprint(credentials)}:${normalizedGroupId}`;
  const unavailableUntil = unavailableGroupLinkDirectories.get(groupLinkDirectoryKey);
  const nowUnixMs = Date.now();
  if (unavailableUntil !== undefined && unavailableUntil <= nowUnixMs) {
    unavailableGroupLinkDirectories.delete(groupLinkDirectoryKey);
  }
  const canRetryGroupLinkDirectory = shouldRetryUnavailableGroupLinkDirectory(unavailableUntil, nowUnixMs);

  if (shouldLoadGroupLinkDirectory(Boolean(info), expectedMemberCount, memberIds.size) && canRetryGroupLinkDirectory) {
    try {
      const linked = await getMembersFromGroupLink(api, normalizedGroupId);
      unavailableGroupLinkDirectories.delete(groupLinkDirectoryKey);
      for (const member of linked.members) {
        memberIds.add(member.zaloUserId);
        const existingIndex = directMembers.findIndex(
          (candidate) => candidate.zaloUserId === member.zaloUserId,
        );
        if (existingIndex >= 0) directMembers[existingIndex] = member;
        else directMembers.push(member);
      }
      expectedMemberCount = Math.max(
        expectedMemberCount,
        linked.expectedMemberCount,
        memberIds.size,
      );
      groupName ||= linked.groupName;
      linkDirectoryComplete = linked.isComplete;
    } catch (error) {
      if (upstreamErrorCode(error) === "114") {
        unavailableGroupLinkDirectories.set(
          groupLinkDirectoryKey,
          Date.now() + unavailableGroupLinkDirectoryRetryMs,
        );
        console.info("[Zalo bridge] group member link directory unavailable", {
          groupId: normalizedGroupId,
          retryAfterSeconds: Math.ceil(unavailableGroupLinkDirectoryRetryMs / 1_000),
        });
      } else {
        logZaloOperationFailure("getGroupLinkInfo.members", error, {
          groupId: normalizedGroupId,
        });
        if (!info && memberIds.size === 0) {
          throw primaryError ?? error;
        }
      }
    }
  }

  const uniqueIds = [...memberIds];
  const members = await resolveMembers(api, uniqueIds, directMembers);
  const hasMoreMember = Number(info?.hasMoreMember ?? 0);
  const isComplete = isGroupMemberDirectoryComplete(
    Boolean(info),
    linkDirectoryComplete,
    expectedMemberCount,
    members.length,
    hasMoreMember,
  );
  return {
    groupId: normalizedGroupId,
    groupName,
    groupCreatedAtUnixMs,
    expectedMemberCount,
    isComplete,
    members,
  };
}

export async function getBoardPage(
  credentials: ZaloCredentials,
  groupId: string,
  pageValue: number,
  pageSizeValue: number,
): Promise<BridgeBoardPage> {
  const normalizedGroupId = normalizeId(groupId);
  const page = Math.max(1, Math.trunc(pageValue || 1));
  const pageSize = Math.min(100, Math.max(1, Math.trunc(pageSizeValue || 50)));
  if (mockMode) {
    const allItems = normalizedGroupId === mockGroups[0]?.id
      ? mockPolls.map((poll) => ({
          stableId: `poll:${poll.id}`,
          boardType: Number(BoardType.Poll),
          isPoll: true,
          pollId: poll.id,
          poll,
        }))
      : [];
    const start = (page - 1) * pageSize;
    return {
      groupId: normalizedGroupId,
      page,
      pageSize,
      totalCount: allItems.length,
      items: allItems.slice(start, start + pageSize),
    };
  }

  const api = await getApi(credentials);
  const response = await api.getListBoard({ page, count: pageSize }, normalizedGroupId);
  const items = (response.items ?? []).map((item) => {
    const raw = item.data as Record<string, unknown>;
    const poll = item.boardType === BoardType.Poll ? normalizePoll(raw) : null;
    const rawStableId = normalizeId(
      raw.poll_id ?? raw.note_id ?? raw.pin_id ?? raw.topic_id ?? raw.id ?? "",
    );
    const fallback = createHash("sha256")
      .update(`${item.boardType}:${JSON.stringify(raw)}`)
      .digest("hex")
      .slice(0, 24);
    return {
      stableId: `${item.boardType}:${rawStableId || fallback}`,
      boardType: Number(item.boardType),
      isPoll: item.boardType === BoardType.Poll,
      pollId: poll?.id || null,
      poll,
    };
  });
  return {
    groupId: normalizedGroupId,
    page,
    pageSize,
    totalCount: Number(response.count ?? items.length),
    items,
  };
}

export async function getPolls(credentials: ZaloCredentials, groupId: string): Promise<BridgePoll[]> {
  if (mockMode) return groupId === mockGroups[0]?.id ? mockPolls : [];
  const api = await getApi(credentials);
  const polls = new Map<string, BridgePoll>();
  const pageSize = 50;

  for (let page = 1; page <= 10; page += 1) {
    const response = await api.getListBoard({ page, count: pageSize }, groupId);
    for (const item of response.items ?? []) {
      if (item.boardType !== BoardType.Poll) continue;
      const poll = normalizePoll(item.data as unknown as Record<string, unknown>);
      if (poll.id) polls.set(poll.id, poll);
    }
    if ((response.items?.length ?? 0) < pageSize) break;
  }

  return [...polls.values()].sort((left, right) => right.createdAtUnixMs - left.createdAtUnixMs);
}

export async function getPoll(credentials: ZaloCredentials, pollId: string): Promise<BridgePoll> {
  if (mockMode) {
    const poll = mockPolls.find((item) => item.id === pollId);
    if (!poll) throw new Error("Poll not found");
    return poll;
  }
  const api = await getApi(credentials);
  const detail = await api.getPollDetail(normalizeId(pollId));
  return normalizePoll(detail as unknown as Record<string, unknown>);
}

export async function getMembers(credentials: ZaloCredentials, memberIds: string[]): Promise<BridgeMember[]> {
  const uniqueIds = [...new Set(memberIds.map(normalizeMemberId).filter(Boolean))];
  if (mockMode) return mockMembers.filter((member) => uniqueIds.includes(member.zaloUserId));
  const api = await getApi(credentials);
  const members = await resolveMembers(api, uniqueIds);
  let largeAvatarFailures = 0;
  let fullAvatarFailures = 0;
  const enriched = await enrichMemberAvatars(api, members, (operation) => {
    if (operation === "getAvatarUrlProfile") largeAvatarFailures += 1;
    else fullAvatarFailures += 1;
  });
  const upgradedCount = enriched.filter((member, index) =>
    member.avatarUrl && member.avatarUrl !== members[index]?.avatarUrl,
  ).length;
  if (upgradedCount > 0 || largeAvatarFailures > 0 || fullAvatarFailures > 0) {
    console.info("[Zalo bridge] avatar enrichment", {
      requested: uniqueIds.length,
      upgraded: upgradedCount,
      largeAvatarFailures,
      fullAvatarFailures,
    });
  }
  return enriched;
}

export async function getUserProfiles(
  credentials: ZaloCredentials,
  memberIds: string[],
): Promise<BridgeUserProfile[]> {
  const uniqueIds = [...new Set(memberIds.map(normalizeMemberId).filter(Boolean))];
  if (mockMode) return mockUserProfiles.filter((profile) => uniqueIds.includes(profile.zaloUserId));

  const api = await getApi(credentials);
  const profiles = new Map<string, BridgeUserProfile>();
  for (let offset = 0; offset < uniqueIds.length; offset += 50) {
    const batch = uniqueIds.slice(offset, offset + 50);
    try {
      const response = await api.getUserInfo(batch);
      for (const [profileKey, raw] of Object.entries(response.changed_profiles ?? {})) {
        const zaloUserId = normalizeMemberId(raw.userId || raw.id || raw.uid || profileKey);
        if (!zaloUserId || !uniqueIds.includes(zaloUserId)) continue;
        const rawBirthDate = typeof raw.sdob === "string" ? raw.sdob.trim() : "";
        const rawDob = typeof raw.dob === "number"
          ? raw.dob
          : typeof raw.dob === "string" && raw.dob.trim() !== ""
            ? Number(raw.dob)
            : Number.NaN;
        profiles.set(zaloUserId, {
          zaloUserId,
          displayName: String(raw.displayName || raw.dName || raw.zaloName || `Zalo ${zaloUserId}`),
          zaloName: raw.zaloName ? String(raw.zaloName) : null,
          avatarUrl: raw.avatar ? String(raw.avatar) : null,
          birthDate: rawBirthDate || null,
          birthDateUnix: Number.isFinite(rawDob) && rawDob > 0 ? Math.trunc(rawDob) : null,
          isFriend: raw.isFr === undefined || raw.isFr === null ? null : Number(raw.isFr) === 1,
        });
      }
    } catch (error) {
      logZaloOperationFailure("getUserInfo.profiles", error, {
        memberCount: batch.length,
        offset,
      });
      if (isZaloRateLimitError(error)) throw error;
    }
  }
  return uniqueIds.flatMap((id) => profiles.has(id) ? [profiles.get(id)!] : []);
}

function readMemberIds(value: unknown): string[] {
  return Array.isArray(value)
    ? [...new Set(value.map(normalizeMemberId).filter(Boolean))]
    : [];
}

function membersFromCurrentList(value: unknown): BridgeMember[] {
  if (!Array.isArray(value)) return [];
  const members = new Map<string, BridgeMember>();
  for (const current of value) {
    if (!current || typeof current !== "object") continue;
    const raw = current as Record<string, unknown>;
    const member = normalizeMember(String(raw.id ?? ""), raw);
    if (member.zaloUserId) members.set(member.zaloUserId, member);
  }
  return [...members.values()];
}

async function getMembersFromGroupLink(
  api: MinimalZaloApi,
  groupId: string,
): Promise<{
  groupName: string;
  expectedMemberCount: number;
  isComplete: boolean;
  members: BridgeMember[];
}> {
  const detail = await api.getGroupLinkDetail(groupId);
  const link = String(detail.link ?? "").trim();
  if (!link || Number(detail.enabled ?? 1) === 0) {
    throw new Error("Group invite link is unavailable");
  }

  const members = new Map<string, BridgeMember>();
  let expectedMemberCount = 0;
  let groupName = "";
  let isComplete = false;

  for (let memberPage = 1; memberPage <= 100; memberPage += 1) {
    const page = await api.getGroupLinkInfo({ link, memberPage });
    const pageMembers = membersFromCurrentList(page.currentMems);
    const sizeBefore = members.size;
    for (const member of pageMembers) members.set(member.zaloUserId, member);

    groupName ||= String(page.name ?? "");
    expectedMemberCount = Math.max(
      expectedMemberCount,
      Number(page.totalMember ?? 0),
      members.size,
    );
    const hasMoreMember = Number(page.hasMoreMember ?? 0);
    if (
      hasMoreMember === 0 ||
      (expectedMemberCount > 0 && members.size >= expectedMemberCount)
    ) {
      isComplete = true;
      break;
    }
    if (pageMembers.length === 0 || members.size === sizeBefore) break;
  }

  return {
    groupName,
    expectedMemberCount,
    isComplete,
    members: [...members.values()],
  };
}

async function resolveMembers(
  api: MinimalZaloApi,
  uniqueIds: string[],
  seedMembers: BridgeMember[] = [],
): Promise<BridgeMember[]> {
  const members = new Map<string, BridgeMember>(
    seedMembers
      .filter((member) => member.zaloUserId)
      .map((member) => [member.zaloUserId, member]),
  );
  const unresolvedIds = uniqueIds.filter((id) => !members.has(id));

  for (let offset = 0; offset < unresolvedIds.length; offset += 50) {
    const batch = unresolvedIds.slice(offset, offset + 50);
    let response: { profiles?: Record<string, Record<string, unknown>> };
    try {
      response = await api.getGroupMembersInfo(batch);
    } catch (error) {
      logZaloOperationFailure("getGroupMembersInfo", error, {
        memberCount: batch.length,
        offset,
      });
      continue;
    }
    for (const [profileKey, value] of Object.entries(response.profiles ?? {})) {
      const member = normalizeMember(profileKey, value as unknown as Record<string, unknown>);
      if (member.zaloUserId) members.set(member.zaloUserId, member);
    }
  }

  for (const id of uniqueIds) {
    if (!members.has(id)) {
      members.set(id, { zaloUserId: id, displayName: `Zalo ${id}`, zaloName: null, avatarUrl: null });
    }
  }

  return uniqueIds.map((id) => members.get(id)!);
}

export async function getGroupMessageHistory(
  credentials: ZaloCredentials,
  groupId: string,
  requestedCountValue: number,
): Promise<BridgeMessageHistoryProbe> {
  const normalizedGroupId = normalizeId(groupId);
  const requestedCount = Math.min(5_000, Math.max(1, Math.trunc(requestedCountValue || 500)));
  if (mockMode) {
    const messages = mockHistoricalMessages.slice(-requestedCount);
    return buildMessageHistoryProbe(
      normalizedGroupId,
      requestedCount,
      messages,
      0,
      "mock-last",
      null,
    );
  }

  const api = await getApi(credentials);
  if (typeof api.getGroupChatHistory !== "function") {
    return buildUnsupportedMessageHistoryProbe(
      normalizedGroupId,
      requestedCount,
      "LibraryMethodUnavailable",
    );
  }
  let response: Awaited<ReturnType<MinimalZaloApi["getGroupChatHistory"]>>;
  try {
    response = await api.getGroupChatHistory(normalizedGroupId, requestedCount);
  } catch (error) {
    if (!isHistoryEndpointUnavailable(error)) throw error;
    return buildUnsupportedMessageHistoryProbe(
      normalizedGroupId,
      requestedCount,
      "ZaloHistoryEndpointNotFound",
    );
  }
  const messages = (response.groupMsgs ?? [])
    .map(normalizeHistoricalMessage)
    .filter((message): message is BridgeHistoricalMessage => message !== null);
  return buildMessageHistoryProbe(
    normalizedGroupId,
    requestedCount,
    messages,
    Number(response.more ?? 0),
    response.lastActionId ? String(response.lastActionId) : null,
    response.lastActionIdOther ? String(response.lastActionIdOther) : null,
  );
}

export async function getGroupRoles(credentials: ZaloCredentials, groupId: string): Promise<BridgeGroupRoles> {
  const normalizedGroupId = normalizeId(groupId);
  if (mockMode) {
    return {
      groupId: normalizedGroupId,
      creatorId: mockMembers[0]?.zaloUserId ?? "",
      adminIds: mockMembers.slice(1, 3).map((member) => member.zaloUserId),
    };
  }

  const api = await getApi(credentials);
  const response = await api.getGroupInfo([normalizedGroupId]);
  const info = response.gridInfoMap?.[normalizedGroupId];
  if (!info) throw new Error("Group information is unavailable");

  const creatorId = normalizeMemberId(String(info.creatorId ?? ""));
  const adminIds = Array.isArray(info.adminIds)
    ? [...new Set(info.adminIds.map((id) => normalizeMemberId(String(id))).filter(Boolean))]
    : [];
  return { groupId: normalizedGroupId, creatorId, adminIds };
}
