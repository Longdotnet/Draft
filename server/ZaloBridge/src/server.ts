import { randomUUID } from "node:crypto";
import express, { type NextFunction, type Request, type Response } from "express";
import {
  BridgeHttpError,
  bridgeErrorLogFields,
  classifyBridgeError,
} from "./bridgeErrors.js";
import {
  getApiKeepAliveConfiguration,
  getApiKeepAliveRuntimeStatus,
  startApiKeepAlive,
} from "./apiKeepAlive.js";
import type {
  SendGroupMessageRequest,
  SendGroupVideoRequest,
  SendGroupStickerRequest,
  StartListenerRequest,
  ZaloCredentials,
} from "./contracts.js";
import { quiesceListenersAndDrain } from "./gracefulShutdown.js";
import { KeyedSerialExecutor } from "./keyedSerialExecutor.js";
import { ScopedOutboundIdempotency } from "./outboundIdempotency.js";
import { normalizeGroupVideoRequest } from "./groupVideoRequest.js";
import { isStickerReaction } from "./stickerLogic.js";
import { sendGroupSticker } from "./stickerGateway.js";
import { zaloProviderTrafficGovernor } from "./zaloProviderTraffic.js";
import { isNpcPrivateTarget } from "./npcDotRouting.js";
import { normalizeNpcPoll } from "./npcPoll.js";
import { normalizeNpcRichReply } from "./npcRichReply.js";
import { normalizeNpcGroupAction } from "./npcGroupActions.js";
import {
  drainWebhookDeliveries,
  getWebhookDeliveryStats,
} from "./webhookFetchReliability.js";
import {
  createQrLogin,
  getActiveListenerWebhookUrls,
  getBoardPage,
  getGroups,
  getGroupMemberDirectory,
  getGroupMessageHistory,
  getGroupRoles,
  leaveGroup,
  getListenerStatuses,
  getMembers,
  getPoll,
  getPolls,
  createNpcGroupPoll,
  getQrLogin,
  getUserProfiles,
  sendGroupMessage,
  sendNpcPrivateMessage,
  sendNpcRichGroupMessage,
  executeNpcGroupAction,
  sendNpcGroupTyping,
  sendGroupVideo,
  undoGroupMessage,
  startListener,
  stopListener,
} from "./zaloGateway.js";

const app = express();
const port = Number(process.env.PORT || 3000);
const configuredInternalKey = process.env.ZALO_BRIDGE_INTERNAL_KEY;
if (!configuredInternalKey && process.env.NODE_ENV === "production") {
  throw new Error("ZALO_BRIDGE_INTERNAL_KEY is required in production.");
}
const internalKey = configuredInternalKey || "development-zalo-bridge-key";
const apiKeepAliveConfiguration = getApiKeepAliveConfiguration();
const outboundMessageIdempotency = new ScopedOutboundIdempotency<Awaited<ReturnType<typeof sendGroupMessage>>>();
const outboundNpcPrivateIdempotency = new ScopedOutboundIdempotency<Awaited<ReturnType<typeof sendNpcPrivateMessage>>>();
const outboundNpcRichIdempotency = new ScopedOutboundIdempotency<Awaited<ReturnType<typeof sendNpcRichGroupMessage>>>();
const outboundVideoIdempotency = new ScopedOutboundIdempotency<Awaited<ReturnType<typeof sendGroupVideo>>>();
const outboundStickerIdempotency = new ScopedOutboundIdempotency<Awaited<ReturnType<typeof sendGroupSticker>>>();
const listenerLifecycle = new KeyedSerialExecutor();
const configuredShutdownDrainMs = Number(process.env.ZALO_BRIDGE_SHUTDOWN_DRAIN_MS ?? 20_000);
const shutdownDrainMs = Math.min(25_000, Math.max(1_000,
  Number.isFinite(configuredShutdownDrainMs) ? configuredShutdownDrainMs : 20_000));
const boardEventQuiesceMs = 1_750;

app.disable("x-powered-by");
// Team-result posters are sent inline so the bridge does not need to call back into
// the public API after a draft. A 10 MB binary attachment expands to ~13.4 MB in base64.
app.use(express.json({ limit: "16mb" }));

app.get("/health", (_request, response) => {
  response.json({
    status: "ok",
    mockMode: process.env.ZALO_BRIDGE_MOCK === "true",
    activeListenerCount: getListenerStatuses().length,
    providerTraffic: zaloProviderTrafficGovernor.getHealthSnapshot(),
    webhookDelivery: getWebhookDeliveryStats(),
    apiKeepAlive: {
      ...apiKeepAliveConfiguration,
      ...getApiKeepAliveRuntimeStatus(),
    },
    revision: process.env.RENDER_GIT_COMMIT?.slice(0, 7) ?? null,
  });
});

app.use("/v1", (request, response, next) => {
  const requestId = request.header("x-request-id")?.trim() || randomUUID();
  response.setHeader("x-volley-bridge-response", "1");
  response.setHeader("x-volley-bridge-request-id", requestId);
  next();
});

app.use("/v1", (request, response, next) => {
  if (request.header("x-internal-key") !== internalKey) {
    response.status(401).json({ error: "Unauthorized bridge request" });
    return;
  }
  next();
});

// Experimental local-only embedding probe. Uses the same internal-key guard as
// every /v1 operation; disabled by default and never changes Zalo/ERP state.
app.post("/v1/nlu/embed", async (request, response) => {
  if (process.env.ZALO_BRIDGE_NLU_ENABLED !== "true") {
    response.status(404).json({ error: "nlu_disabled" });
    return;
  }
  try {
    const { embedNluText, NluEmbeddingError } = await import("./nlu/bridgeMultilingualEmbedding.js");
    const result = await embedNluText(request.body?.text);
    response.json(result);
  } catch (error) {
    const { NluEmbeddingError } = await import("./nlu/bridgeMultilingualEmbedding.js");
    if (error instanceof NluEmbeddingError) {
      response.status(error.status).json({ error: error.code });
      return;
    }
    // Do not log raw request text, protected names, or embeddings.
    console.error("Bridge NLU probe failed", { type: error instanceof Error ? error.name : "unknown" });
    response.status(503).json({ error: "nlu_unavailable" });
  }
});

app.get("/v1/provider-traffic", (_request, response) => {
  response.json(zaloProviderTrafficGovernor.getDiagnostics());
});

app.post("/v1/qr-logins", (_request, response) => {
  const session = createQrLogin();
  response.status(202).json({ id: session.id, status: session.status, expiresAt: session.expiresAt });
});

app.get("/v1/qr-logins/:id", (request, response) => {
  const session = getQrLogin(request.params.id);
  if (!session) {
    response.status(404).json({ error: "QR login session not found" });
    return;
  }
  response.json(session);
});

function credentialsFrom(request: Request): ZaloCredentials {
  const credentials = request.body?.credentials as ZaloCredentials | undefined;
  if (!credentials?.imei || !credentials?.userAgent || !Array.isArray(credentials.cookie)) {
    throw new BridgeHttpError(
      400,
      "bridge-validation",
      "invalid_credentials",
      false,
      "Valid Zalo credentials are required.",
    );
  }
  return credentials;
}

app.post("/v1/groups", async (request, response) => {
  const credentials = credentialsFrom(request);
  response.json({
    groups: await zaloProviderTrafficGovernor.coalesceReadWithCredentials(
      credentials,
      "groups",
      () => getGroups(credentials),
      "groups.list",
    ),
  });
});

app.post("/v1/groups/:groupId/polls", async (request, response) => {
  const credentials = credentialsFrom(request);
  const groupId = request.params.groupId;
  response.json({
    polls: await zaloProviderTrafficGovernor.coalesceReadWithCredentials(
      credentials,
      `group:${groupId}:polls`,
      () => getPolls(credentials, groupId),
      "polls.list",
    ),
  });
});

app.post("/v1/groups/:groupId/members", async (request, response) => {
  const credentials = credentialsFrom(request);
  const groupId = request.params.groupId;
  response.json(await zaloProviderTrafficGovernor.coalesceReadWithCredentials(
    credentials,
    `group:${groupId}:members`,
    () => getGroupMemberDirectory(credentials, groupId),
    "members.directory",
  ));
});

app.post("/v1/groups/:groupId/board-pages", async (request, response) => {
  const credentials = credentialsFrom(request);
  const groupId = request.params.groupId;
  const page = Number(request.body?.page ?? 1);
  const pageSize = Number(request.body?.pageSize ?? 50);
  response.json(await zaloProviderTrafficGovernor.coalesceReadWithCredentials(
    credentials,
    `group:${groupId}:board:${page}:${pageSize}`,
    () => getBoardPage(credentials, groupId, page, pageSize),
    "board.page",
  ));
});

app.post("/v1/groups/:groupId/message-history", async (request, response) => {
  const credentials = credentialsFrom(request);
  const groupId = request.params.groupId;
  const count = Number(request.body?.count ?? 500);
  response.json(await zaloProviderTrafficGovernor.coalesceReadWithCredentials(
    credentials,
    `group:${groupId}:history:${count}`,
    () => getGroupMessageHistory(credentials, groupId, count),
    "history.read",
  ));
});

app.post("/v1/groups/:groupId/roles", async (request, response) => {
  const credentials = credentialsFrom(request);
  const groupId = request.params.groupId;
  response.json(await zaloProviderTrafficGovernor.coalesceReadWithCredentials(
    credentials,
    `group:${groupId}:roles`,
    () => getGroupRoles(credentials, groupId),
    "roles.read",
  ));
});

app.post("/v1/groups/:groupId/leave", async (request, response) => {
  const accountId = typeof request.body?.accountId === "string" ? request.body.accountId.trim() : "";
  const groupId = request.params.groupId.trim();
  if (!accountId || !groupId) {
    response.status(400).json({ error: "accountId and groupId are required" });
    return;
  }
  response.json(await zaloProviderTrafficGovernor.runWithAccount(
    accountId,
    () => leaveGroup(accountId, groupId),
    "group.leave",
  ));
});

app.post("/v1/polls/:pollId", async (request, response) => {
  const credentials = credentialsFrom(request);
  const pollId = request.params.pollId;
  response.json(await zaloProviderTrafficGovernor.coalesceReadWithCredentials(
    credentials,
    `poll:${pollId}`,
    () => getPoll(credentials, pollId),
    "poll.detail",
  ));
});

app.post("/v1/group-members", async (request, response) => {
  const credentials = credentialsFrom(request);
  const memberIds = Array.isArray(request.body?.memberIds) ? request.body.memberIds.map(String) : [];
  if (memberIds.length > 500) {
    response.status(400).json({ error: "A maximum of 500 member IDs is allowed" });
    return;
  }
  const normalizedMemberKey = [...new Set(memberIds)].sort().join(",");
  response.json({
    members: await zaloProviderTrafficGovernor.coalesceReadWithCredentials(
      credentials,
      `members:${normalizedMemberKey}`,
      () => getMembers(credentials, memberIds),
      "members.resolve",
    ),
  });
});

app.post("/v1/user-profiles", async (request, response) => {
  const credentials = credentialsFrom(request);
  const memberIds = Array.isArray(request.body?.memberIds) ? request.body.memberIds.map(String) : [];
  if (memberIds.length > 500) {
    response.status(400).json({ error: "A maximum of 500 member IDs is allowed" });
    return;
  }
  const normalizedMemberKey = [...new Set(memberIds)].sort().join(",");
  response.json({
    profiles: await zaloProviderTrafficGovernor.coalesceReadWithCredentials(
      credentials,
      `profiles:${normalizedMemberKey}`,
      () => getUserProfiles(credentials, memberIds),
      "profiles.resolve",
    ),
  });
});

app.put("/v1/listeners/:accountId", async (request, response) => {
  const body = request.body as Partial<StartListenerRequest>;
  if (!body.credentials || !Array.isArray(body.groupIds) || !body.webhookUrl || !body.webhookKey) {
    response.status(400).json({ error: "credentials, groupIds, webhookUrl and webhookKey are required" });
    return;
  }
  const accountId = request.params.accountId;
  const credentials = body.credentials;
  const result = await listenerLifecycle.run(accountId, async () => {
    zaloProviderTrafficGovernor.bindAccount(accountId, credentials);
    return zaloProviderTrafficGovernor.runWithCredentials(
      credentials,
      () => startListener({
        accountId,
        credentials,
        groupIds: body.groupIds!.map(String),
        webhookUrl: String(body.webhookUrl),
        webhookKey: String(body.webhookKey),
      }),
      "listener.start",
    );
  });
  response.json(result);
});

app.delete("/v1/listeners/:accountId", async (request, response) => {
  response.json(await listenerLifecycle.run(
    request.params.accountId,
    async () => stopListener(request.params.accountId),
  ));
});

app.get("/v1/listeners", (_request, response) => {
  response.json({ listeners: getListenerStatuses() });
});

app.post("/v1/npc-private-messages", async (request, response) => {
  const body = request.body as { accountId?: unknown; threadId?: unknown; message?: unknown; idempotencyKey?: unknown; imageSource?: unknown; imageCaption?: unknown };
  const { accountId, threadId, message, idempotencyKey } = body;
  const imageSource = body.imageSource ?? undefined;
  const imageCaption = body.imageCaption ?? undefined;
  if (typeof accountId !== "string" || typeof threadId !== "string" ||
      typeof message !== "string" || !message.trim() || message.length > 1800 ||
      typeof idempotencyKey !== "string" || !idempotencyKey || idempotencyKey.length > 128 ||
      (imageSource !== undefined && (typeof imageSource !== "string" || !imageSource || imageSource.length > 241000)) ||
      (imageCaption !== undefined && (typeof imageCaption !== "string" || !imageCaption.trim() || imageCaption.length > 1800 || !imageSource))) {
    response.status(400).json({ error: "Invalid NPC private message" });
    return;
  }
  if (!isNpcPrivateTarget(accountId, threadId)) {
    response.status(403).json({ error: "NPC private target not authorized" });
    return;
  }
  response.json(await outboundNpcPrivateIdempotency.run(
    { accountId, groupId: threadId, idempotencyKey },
    imageSource ? { message, imageSource, imageCaption } : { message },
    () => zaloProviderTrafficGovernor.runWithAccount(accountId,
      () => sendNpcPrivateMessage(accountId, threadId, message, imageSource, imageCaption), "message.send"),
  ));
});

app.post("/v1/npc-group-actions",async(request,response)=>{
  const action=normalizeNpcGroupAction(request.body);
  if(!action){response.status(400).json({error:"Invalid NPC action"});return;}
  response.json(await executeNpcGroupAction(action));
});

app.post("/v1/npc-group-typing",async(request,response)=>{
  const {accountId,groupId,actorId,messageId,deadlineUnixSeconds}=request.body??{};
  if(![accountId,groupId,actorId,messageId].every(v=>typeof v==="string"&&/^[1-9]\d{0,159}$/.test(v))||
     accountId===actorId||!Number.isSafeInteger(deadlineUnixSeconds)||deadlineUnixSeconds>Date.now()/1000+10){
    response.status(400).json({error:"Invalid NPC typing pulse"});return;
  }
  response.json(await sendNpcGroupTyping(accountId,groupId,actorId,messageId,deadlineUnixSeconds));
});

app.post("/v1/npc-group-rich-messages", async (request,response)=>{
  const rich=normalizeNpcRichReply(request.body);
  if (!rich) {response.status(400).json({error:"Invalid NPC rich reply"});return;}
  response.json(await outboundNpcRichIdempotency.run(
    {accountId:rich.accountId,groupId:rich.groupId,idempotencyKey:rich.idempotencyKey},rich,
    ()=>sendNpcRichGroupMessage(rich)));
});

app.post("/v1/npc-group-polls", async (request, response) => {
  const {accountId, groupId, actorId, deadlineUnixSeconds} = request.body ?? {};
  const poll = normalizeNpcPoll(request.body);
  if (![accountId, groupId, actorId].every(x => typeof x === "string" && /^[1-9]\d{0,159}$/.test(x)) || !poll ||
      !Number.isSafeInteger(deadlineUnixSeconds) || deadlineUnixSeconds > Date.now()/1000 + 1805) {
    response.status(400).json({error:"Invalid NPC poll input"});
    return;
  }
  response.json(await createNpcGroupPoll(accountId, groupId, actorId, poll, deadlineUnixSeconds));
});

app.post("/v1/group-messages", async (request, response) => {
  const body = request.body as Partial<SendGroupMessageRequest>;
  if (!body.accountId || !body.groupId || !body.message) {
    response.status(400).json({ error: "accountId, groupId and message are required" });
    return;
  }
  const accountId = String(body.accountId);
  const groupId = String(body.groupId);
  const idempotencyKey = body.idempotencyKey ? String(body.idempotencyKey) : null;
  const outbound = {
    accountId,
    groupId,
    message: String(body.message),
    mentions: Array.isArray(body.mentions) ? body.mentions : [],
    imageUrl: body.imageUrl ? String(body.imageUrl) : null,
    imageBase64: body.imageBase64 ? String(body.imageBase64) : null,
    imageContentType: body.imageContentType ? String(body.imageContentType) : null,
    imageFileName: body.imageFileName ? String(body.imageFileName) : null,
    idempotencyKey: null,
  };
  response.json(await outboundMessageIdempotency.run(
    { accountId, groupId, idempotencyKey },
    {
      message: outbound.message,
      mentions: outbound.mentions,
      imageUrl: outbound.imageUrl,
      imageBase64: outbound.imageBase64,
      imageContentType: outbound.imageContentType,
      imageFileName: outbound.imageFileName,
    },
    () => zaloProviderTrafficGovernor.runWithAccount(
      accountId,
      () => sendGroupMessage(outbound),
      "message.send",
    ),
  ));
});

app.post("/v1/group-videos", async (request, response) => {
  const body = request.body as Partial<SendGroupVideoRequest>;
  const normalized = normalizeGroupVideoRequest(body);
  if (!normalized.ok) {
    response.status(400).json({ error: normalized.error });
    return;
  }
  const { accountId, groupId, idempotencyKey, outbound } = normalized.value;
  response.json(await outboundVideoIdempotency.run(
    { accountId, groupId, idempotencyKey },
    {
      message: outbound.message,
      videoUrl: outbound.videoUrl,
      thumbnailUrl: outbound.thumbnailUrl,
      thumbnailBase64: outbound.thumbnailBase64,
      thumbnailContentType: outbound.thumbnailContentType,
      thumbnailFileName: outbound.thumbnailFileName,
      videoBase64: outbound.videoBase64,
      videoContentType: outbound.videoContentType,
      videoFileName: outbound.videoFileName,
      durationMs: outbound.durationMs,
      width: outbound.width,
      height: outbound.height,
    },
    () => zaloProviderTrafficGovernor.runWithAccount(
      accountId,
      () => sendGroupVideo(outbound),
      "video.send",
    ),
  ));
});

app.post("/v1/group-messages/undo", async (request, response) => {
  const accountId = String(request.body?.accountId ?? "").trim();
  const groupId = String(request.body?.groupId ?? "").trim();
  const messageId = String(request.body?.messageId ?? "").trim();
  const cliMsgId = String(request.body?.cliMsgId ?? "").trim() || null;
  if (!accountId || !groupId || !messageId) {
    response.status(400).json({ error: "accountId, groupId and messageId are required" });
    return;
  }
  response.json(await zaloProviderTrafficGovernor.runWithAccount(
    accountId,
    () => undoGroupMessage(accountId, groupId, messageId, cliMsgId),
    "message.undo",
  ));
});

app.post("/v1/group-stickers", async (request, response) => {
  const body = request.body as Partial<SendGroupStickerRequest>;
  if (!body.accountId || !body.groupId || !isStickerReaction(body.reaction)) {
    response.status(400).json({ error: "accountId, groupId and a supported reaction are required" });
    return;
  }
  const accountId = String(body.accountId);
  const groupId = String(body.groupId);
  const idempotencyKey = body.idempotencyKey ? String(body.idempotencyKey) : null;
  const credentials = credentialsFrom(request);
  zaloProviderTrafficGovernor.bindAccount(accountId, credentials);
  const outbound = {
    accountId,
    groupId,
    credentials,
    reaction: body.reaction,
    idempotencyKey: null,
  };
  response.json(await outboundStickerIdempotency.run(
    { accountId, groupId, idempotencyKey },
    { reaction: outbound.reaction },
    () => sendGroupSticker(outbound),
  ));
});

app.post("/v1/npc-private-stickers", async (request, response) => {
  const { accountId, threadId, reaction, idempotencyKey } = request.body ?? {};
  if (typeof accountId !== "string" || typeof threadId !== "string" ||
      !isStickerReaction(reaction) || typeof idempotencyKey !== "string" ||
      !idempotencyKey || idempotencyKey.length > 128) {
    response.status(400).json({ error: "Invalid NPC sticker request" });
    return;
  }
  if (!isNpcPrivateTarget(accountId, threadId)) {
    response.status(403).json({ error: "NPC private target not authorized" });
    return;
  }
  const credentials = credentialsFrom(request);
  zaloProviderTrafficGovernor.bindAccount(accountId, credentials);
  response.json(await outboundStickerIdempotency.run(
    { accountId, groupId: "npc-private:" + threadId, idempotencyKey },
    { reaction },
    () => sendGroupSticker({ accountId, groupId: threadId, credentials, reaction }, true),
  ));
});

app.use((error: unknown, request: Request, response: Response, _next: NextFunction) => {
  const descriptor = classifyBridgeError(error);
  response.setHeader("x-volley-bridge-error-source", descriptor.source);
  response.setHeader("x-volley-bridge-error-kind", descriptor.kind);
  response.setHeader("x-volley-bridge-retryable", String(descriptor.retryable));
  if (error instanceof BridgeHttpError && error.retryAfterSeconds !== null) {
    response.setHeader("Retry-After", String(Math.max(1, Math.ceil(error.retryAfterSeconds))));
  }
  console.error("[Zalo bridge] request failed", {
    method: request.method,
    path: request.path,
    requestId: response.getHeader("x-volley-bridge-request-id") ?? null,
    ...bridgeErrorLogFields(error, descriptor),
  });
  response.status(descriptor.status).json({
    error: descriptor.publicMessage,
    kind: descriptor.kind,
    retryable: descriptor.retryable,
  });
});

const stopApiKeepAlive = startApiKeepAlive(getActiveListenerWebhookUrls, apiKeepAliveConfiguration);
const server = app.listen(port, "0.0.0.0", () => {
  console.log(`Zalo bridge listening on port ${port}`);
});

let shutdownPromise: Promise<void> | null = null;

function closeHttpServer(): Promise<void> {
  return new Promise((resolve) => {
    server.close(() => resolve());
  });
}

function errorMessage(error: unknown): string {
  return error instanceof Error ? error.message : "unknown shutdown failure";
}

async function shutdown(signal: string): Promise<void> {
  if (shutdownPromise) return shutdownPromise;
  shutdownPromise = (async () => {
    console.info("[Zalo bridge] graceful shutdown started", {
      signal,
      activeListenerCount: getListenerStatuses().length,
      webhookDelivery: getWebhookDeliveryStats(),
    });

    stopApiKeepAlive();
    await closeHttpServer();

    const listeners = getListenerStatuses();
    const result = await quiesceListenersAndDrain({
      listeners,
      runListenerLifecycle: (accountId, action) => listenerLifecycle.run(accountId, action),
      stopListener,
      quiesce: () => new Promise<void>((resolve) => setTimeout(resolve, boardEventQuiesceMs)),
      drainWebhookDeliveries,
      drainBudgetMs: shutdownDrainMs,
    });

    console.info("[Zalo bridge] graceful shutdown completed", {
      drained: result.drained,
      drainBudgetMs: shutdownDrainMs,
      listenerStopFailures: result.listenerStopFailures.map((failure) => ({
        accountId: failure.accountId,
        error: errorMessage(failure.error),
      })),
      quiesceError: result.quiesceError ? errorMessage(result.quiesceError) : null,
      drainError: result.drainError ? errorMessage(result.drainError) : null,
      webhookDelivery: getWebhookDeliveryStats(),
    });

    if (result.listenerStopFailures.length > 0 || result.quiesceError || result.drainError) {
      throw new Error("Graceful shutdown completed with cleanup failures after webhook drain attempt");
    }
  })();
  return shutdownPromise;
}

function handleShutdownSignal(signal: string): void {
  void shutdown(signal).then(
    () => process.exit(0),
    (error) => {
      console.error("[Zalo bridge] graceful shutdown failed", {
        signal,
        error: errorMessage(error),
      });
      process.exit(1);
    },
  );
}

process.once("SIGTERM", () => handleShutdownSignal("SIGTERM"));
process.once("SIGINT", () => handleShutdownSignal("SIGINT"));
