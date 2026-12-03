import test from "node:test";
import assert from "node:assert/strict";
import { isNpcPrivateTarget, npcDotSettings, selectNpcDotEvent } from "../src/npcDotRouting.js";

const config = npcDotSettings({
  NPC_DOT_ENABLED: "true", NPC_DOT_ACCOUNT_ID: "bot-account",
  NPC_DOT_OWNER_ID: "owner", NPC_DOT_GROUP_ENABLED: "true", NPC_DOT_GROUP_IDS: "allowed",
});
const dm = {
  accountId: "bot-account", botId: "bot", threadId: "owner", senderId: "owner",
  messageId: "1", content: "Research this", isSelf: false, kind: "private" as const, trackedGroup: false,
};
test("owner private messages only and no self loops", () => {
  assert.equal(selectNpcDotEvent(dm, config)?.scope, "private");
  for (const changes of [
    { senderId: "stranger" }, { threadId: "stranger" }, { accountId: "different" },
    { isSelf: true }, { senderId: "bot" }, { content: { attachment: true } },
    { content: "" }, { messageId: "" },
  ]) assert.equal(selectNpcDotEvent({ ...dm, ...changes }, config), null);
  assert.equal(isNpcPrivateTarget("bot-account", "owner", config), true);
  assert.equal(isNpcPrivateTarget("bot-account", "stranger", config), false);
});
test("groups explicitly opt in, scoped to the configured tracked group", () => {
  const group = { ...dm, kind: "group" as const, threadId: "allowed", senderId: "member",
    trackedGroup: true, content: "/dot Search volleyball rules" };
  assert.deepEqual(selectNpcDotEvent(group, config), {
    scope: "group", accountId: "bot-account", threadId: "allowed", senderId: "member",
    messageId: "1", text: "Search volleyball rules",
  });
  for (const changes of [
    { content: "NPC chot slot" }, { content: "normal chat /dot question" },
    { threadId: "unknown" }, { trackedGroup: false }, { isSelf: true },
  ]) assert.equal(selectNpcDotEvent({ ...group, ...changes }, config), null);
  assert.equal(selectNpcDotEvent(group, { ...config, groupEnabled: false }), null);
  assert.equal(selectNpcDotEvent(dm, { ...config, enabled: false }), null);
});
