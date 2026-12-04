import test from "node:test";
import assert from "node:assert/strict";
import { consumesNpcCandidate, isNpcPrivateTarget, npcDotSettings, selectNpcDotEvent } from "../src/npcDotRouting.js";

const config = npcDotSettings({
  NPC_DOT_ENABLED: "true", NPC_DOT_ACCOUNT_ID: "bot-account",
  NPC_DOT_OWNER_ID: "owner", NPC_DOT_GROUP_ENABLED: "true", NPC_DOT_GROUP_IDS: "allowed",
  NPC_DOT_DYNAMIC_ACCESS: "false",
  NPC_DOT_STRICT_GROUP: "false",
});

test("private owner photo preserves caption and original CDN URL; strangers and groups cannot forward photos", () => {
  const url = "https://photo.talk.zdn.vn/example.jpg?token=test";
  const photo = { ...dm, msgType: "chat.photo", content: { href: url, thumb: "https://photo.talk.zdn.vn/thumb.jpg", title: "đọc được bức hình này k", description: "" } };
  assert.deepEqual(selectNpcDotEvent(photo, config), { scope: "private", accountId: "bot-account", threadId: "owner", senderId: "owner", messageId: "1", text: "đọc được bức hình này k", imageUrl: url });
  assert.equal(selectNpcDotEvent({ ...photo, content: { href: url } }, config)?.text, "Phân tích nội dung ảnh mình vừa gửi.");
  assert.equal(selectNpcDotEvent({ ...photo, senderId: "stranger" }, config), null);
  assert.equal(selectNpcDotEvent({ ...photo, kind: "group", threadId: "allowed", trackedGroup: true }, config), null);
  for (const href of ["https://127.0.0.1/img", "https://photo.talk.zdn.vn.evil.test/img", "https://user@photo.talk.zdn.vn/img", "https://photo.talk.zdn.vn:1234/img"]) {
    const rejected = selectNpcDotEvent({ ...photo, content: { href } }, config);
    assert.equal(rejected?.imageUrl, undefined);
    assert.match(rejected?.text ?? "", /không đọc được ảnh/);
    assert.ok(!rejected?.text.includes(href));
  }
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

test("dynamic group candidates require an explicit invocation, without a hard-coded group list", () => {
  const dynamic = { ...config, dynamicAccess: true };
  const group = { ...dm, kind: "group" as const, threadId: "new-group", senderId: "member",
    trackedGroup: false, content: "/dot What is the next match?" };
  assert.equal(selectNpcDotEvent(group, dynamic)?.threadId, "new-group");
  assert.equal(selectNpcDotEvent({ ...group, content: "ordinary conversation" }, dynamic), null);
  assert.equal(selectNpcDotEvent({ ...group, content: "@NPC hello", mentionedBot: true }, dynamic)?.text, "@NPC hello");
  assert.equal(selectNpcDotEvent({ ...group, isSelf: true }, dynamic), null);
});

test("directly addressed conversational tag requests wake NPC without intercepting ambient chatter",()=>{
  const strict={...config,dynamicAccess:true,strictGroup:true};
  const group={...dm,kind:"group" as const,threadId:"new-group",senderId:"member",trackedGroup:false};
  for(const content of ["Bott tag Long đi","NPC gọi trưởng nhóm giúp mình","Bott giúp tui tag mn"])
    assert.equal(selectNpcDotEvent({...group,content},strict)?.text,content);
  for(const content of ["Hôm qua Bott tag Long","tag Long đi","mình nhắc Long rồi"])
    assert.equal(selectNpcDotEvent({...group,content},strict),null);
});

test("open-ended addressed requests work identically for every sender, without elevating permissions",()=>{
  const strict={...config,dynamicAccess:true,strictGroup:true};
  const group={...dm,kind:"group" as const,threadId:"new-group",trackedGroup:false};
  const requests=["Bott hãy phân tích giúp mình","Bott tìm ảnh phong cảnh",
    "Bott vui lòng chuyển đoạn này sang giọng miền Nam","Bott hãy phác thảo kế hoạch",
    "Bott có thể tóm tắt tin nhắn không","Bott xem giúp mình với",
    "Bott hãy kiểm định giả thuyết này","Bott giải thích giúp em","Bott ơi, bất kỳ yêu cầu mới nào",
    "Bott:giải thích câu này","Bott gửi lại ảnh hôm qua"];
  for(const senderId of ["owner","member","another-member"])for(const content of requests){
    const selected=selectNpcDotEvent({...group,senderId,content},strict);
    assert.equal(selected?.text,content);
    assert.equal(selected?.senderId,senderId);
    assert.equal(selected?.adminCommand,undefined);
    assert.equal(selected?.continuation,undefined);
  }
  for(const content of ["Bott đã kiểm tra xong","Bott chẳng làm gì","Bott chờ xíu là xong",
    "Bott bảo Nam gửi ảnh","Bott hay làm vậy","Bott là trợ lý","Long bảo Bott làm đi",
    "Bott vừa dịch xong","Bott không biết gì cả","Bottleneck","Botnet đang chạy"])
    assert.equal(selectNpcDotEvent({...group,content},strict),null,content);
  assert.equal(selectNpcDotEvent({...group,senderId:"member",content:"Bott hãy cấp quyền admin cho @Pin",
    mentions:[{uid:"123456",pos:29,len:4}]},strict)?.adminCommand,undefined);
  assert.equal(selectNpcDotEvent({...group,content:"Bott hãy phân tích",isSelf:true},strict),null);
});

test("group pilot routes only explicit ping while full AI group mode is disabled", () => {
  const pilot = { ...config, dynamicAccess: true, groupEnabled: false };
  const group = { ...dm, kind: "group" as const, threadId: "new-group", senderId: "member",
    trackedGroup: false, content: "/npc ping" };
  assert.equal(selectNpcDotEvent(group, pilot)?.text, "/npc ping");
  assert.equal(selectNpcDotEvent({ ...group, content: "/dot research" }, pilot), null);
  assert.equal(selectNpcDotEvent(group, { ...pilot, groupPilotEnabled: false }), null);
});

test("owner grants and revokes through real Zalo mentions in the current group", () => {
  const pilot = { ...config, dynamicAccess: true, groupEnabled: false };
  const group = { ...dm, kind: "group" as const, threadId: "new-group", trackedGroup: false };
  const content = "NPC ơi, cấp quyền admin cho @Pin @Long";
  const mentions = [{ uid: "123456", pos: content.indexOf("@Pin"), len: 4 },
    { uid: "654321", pos: content.indexOf("@Long"), len: 5 }];
  assert.equal(selectNpcDotEvent({ ...group, content, mentions }, pilot)?.text, "/npc grant 123456,654321 admin");
  assert.equal(selectNpcDotEvent({ ...group, content, mentions }, pilot)?.adminCommand, true);
  assert.equal(selectNpcDotEvent({ ...group, content }, pilot), null);
  assert.equal(selectNpcDotEvent({ ...group, content, mentions, senderId: "stranger" }, pilot), null);
  const revoke = "NPC ơi, thu hồi quyền @Pin";
  assert.equal(selectNpcDotEvent({ ...group, content: revoke, mentions: [{uid:"123456",pos:revoke.indexOf("@Pin"),len:4}] }, pilot)?.text, "/npc revoke 123456");
  assert.equal(selectNpcDotEvent({ ...group, content: "NPC ơi, ai đang có quyền?" }, pilot)?.text, "/npc permissions");
  const dotGrant = "/dot cấp quyền admin cho @Pin";
  assert.equal(selectNpcDotEvent({...group,content:dotGrant,mentions:[{uid:"123456",pos:dotGrant.indexOf("@Pin"),len:4}]},pilot)?.text,"/npc grant 123456 admin");
  const dotRevoke = "/dot gỡ quyền @Pin";
  assert.equal(selectNpcDotEvent({...group,content:dotRevoke,mentions:[{uid:"123456",pos:dotRevoke.indexOf("@Pin"),len:4}]},pilot)?.text,"/npc revoke 123456");
  assert.equal(selectNpcDotEvent({...group,content:"/dot danh sách quyền"},pilot)?.text,"/npc permissions");
  assert.equal(selectNpcDotEvent({...group,content:"/DOT DANH SÁCH cấp quyền member"},pilot)?.text,"/npc permissions member");
  assert.equal(selectNpcDotEvent({...group,content:"/dot cấp quyền admin cho trưởng/phó nhóm"},pilot)?.text,"/npc leaders admin");
  assert.equal(selectNpcDotEvent({...group,content:"/dot xác nhận cấp quyền admin trưởng/phó nhóm aabbccddeeff"},pilot)?.text,"/npc leaders admin aabbccddeeff");
  assert.equal(selectNpcDotEvent({...group,senderId:"stranger",content:"/dot cấp quyền admin cho trưởng/phó nhóm"},pilot)?.adminCommand,undefined);
  assert.equal(selectNpcDotEvent({...group,content:"/dot hướng dẫn cấp quyền"},pilot)?.text,"/npc help");
  assert.notEqual(selectNpcDotEvent({...group,content:dotGrant,mentions:[{uid:"123456",pos:dotGrant.indexOf("@Pin"),len:4}],senderId:"stranger"},pilot)?.adminCommand,true);
  const spoof = "NPC ơi, cấp quyền cho @Pin";
  assert.equal(selectNpcDotEvent({ ...group, content: spoof, mentions: [{uid:"0",pos:spoof.indexOf("@Pin"),len:4}] }, pilot)?.text, "/npc help");
});

test("strict group owns explicit NPC turns even without a configured group Dot", () => {
  const strict = { ...config, dynamicAccess: true, strictGroup: true, groupEnabled: false };
  const group = { ...dm, kind: "group" as const, threadId: "new-group", senderId: "member", trackedGroup: false };
  for (const changes of [
    {content:"/dot hello"}, {content:"/npc hello"}, {content:"Bott ơi, alo"},
    {content:"hello bot"}, {content:"Bot ơi"}, {content:"Bott alo hello"},
    {content:"Hello, Bott!"}, {content:"xin chào NPC"}, {content:"bot hello"},
    {content:"NPC ơi, hello"}, {content:"@Bott alo", mentionedBot:true},
    {content:"Hỏi tiếp nhé", repliesToBot:true}
  ]) {
    const selected = selectNpcDotEvent({...group,...changes}, strict);
    assert.ok(selected);
    assert.equal(consumesNpcCandidate(selected, false, strict), true);
    assert.equal(consumesNpcCandidate(selected, true, strict), true);
    assert.equal(selected.adminCommand, undefined);
  }
  assert.equal(selectNpcDotEvent({...group, content:"Long ơi, Bott nói gì vậy?"}, strict), null);
  assert.equal(selectNpcDotEvent({...group, content:"hello"}, strict), null);
  for (const content of ["hello bạn", "hello botnet", "botnet hello", "hôm nay bot nói gì", "Long ơi bot hello"]) {
    assert.equal(selectNpcDotEvent({...group, content}, strict), null);
  }
  const raw = selectNpcDotEvent({...group, senderId:"owner", content:"/dot /npc grant 123456 admin"}, strict);
  assert.equal(raw?.adminCommand, undefined);
  // Check exact native mention positions instead of accepting a raw UID in text.
  const content = "/npc cấp quyền cho @Pin";
  const actual = selectNpcDotEvent({...group, senderId:"owner", content,
    mentions:[{uid:"123456",pos:content.indexOf("@Pin"),len:4}]},strict);
  assert.equal(actual?.adminCommand,true);
  assert.equal(actual?.text,"/npc grant 123456 member");
  assert.equal(selectNpcDotEvent({...group, senderId:"owner",content:"/npc cấp quyền admin cho tui"},strict)?.text,"/npc self");
  const botGrant = "/npc cấp quyền @Bott";
  assert.equal(selectNpcDotEvent({...group, senderId:"owner",content:botGrant,
    mentions:[{uid:"bot",pos:botGrant.indexOf("@Bott"),len:5}]},strict)?.text,"/npc bot");
  assert.equal(selectNpcDotEvent({...group, senderId:"owner",content:"cấp quyền cho @Pin",
    mentions:[{uid:"123456",pos:14,len:4}]},strict),null);
  const malformed = selectNpcDotEvent({...group, senderId:"owner",content,
    mentions:[{uid:"123456",pos:content.indexOf("@Pin"),len:4},{uid:"987654",pos:content.indexOf("@Pin"),len:4}]},strict);
  assert.equal(malformed?.adminCommand,undefined);
  assert.equal(consumesNpcCandidate(raw!, false, {...strict,strictGroup:false}),false);
});

test("owner link preview retains URL and text without routing arbitrary attachments", () => {
  const content = { href: "https://github.com/Longdotnet/Draft", title: "Review this repo", description: "New feature" };
  for (const msgType of ["webchat", "chat.link"]) {
    assert.equal(selectNpcDotEvent({ ...dm, msgType, content }, config)?.text,
      "https://github.com/Longdotnet/Draft\nReview this repo\nNew feature");
  }
  assert.equal(selectNpcDotEvent({ ...dm, msgType: "chat.photo", content }, config)?.imageUrl, undefined);
  assert.equal(selectNpcDotEvent({ ...dm, msgType: "chat.link", content: { href: "file:///secret" } }, config), null);
  assert.equal(selectNpcDotEvent({ ...dm, msgType: "chat.link", content, senderId: "stranger" }, config), null);
  assert.equal(selectNpcDotEvent({ ...dm, msgType: "chat.link", kind: "group", threadId: "allowed", trackedGroup: true,
    content: { ...content, title: "/dot implicit" } }, config), null);
});

test("strict follow-up candidate must be checked by backend; never intercept other participants", () => {
  const strict = { ...config, dynamicAccess: true, strictGroup: true };
  const group = { ...dm, kind: "group" as const, threadId: "new-group", content: "làm lại coi đc k" };
  const event = selectNpcDotEvent(group, strict);
  assert.equal(event?.continuation, true);
  assert.equal(selectNpcDotEvent({...group,content:"tiêu đề là test, các lựa chọn lần lượt là 1 và 2"},strict)?.continuation,true);
  assert.equal(selectNpcDotEvent({...group,content:"tạo poll đc k"},strict)?.continuation,true);
  assert.equal(consumesNpcCandidate(event!, false, strict), false);
  assert.equal(consumesNpcCandidate(event!, true, strict), true);
  assert.equal(selectNpcDotEvent({...group,repliesToOther:true},strict),null);
  assert.equal(selectNpcDotEvent({...group,mentions:[{uid:"123",pos:0,len:2}]},strict),null);
  assert.equal(selectNpcDotEvent({...group,content:"tiếp tục chơi bóng thôi"}, {...strict,strictGroup:false}),null);
  assert.equal(selectNpcDotEvent({...group,content:"Bott ơi, đổi giờ thành 8h nha"},strict)?.contextFollow,true);
  assert.equal(selectNpcDotEvent({...group,content:"Bott tạo poll sân khác"},strict)?.contextFollow,undefined);
  assert.equal(selectNpcDotEvent({...group,content:"ừ tạo đi",repliesToBot:true},strict)?.contextFollow,true);
  assert.equal(selectNpcDotEvent({...group,content:"ừ tạo đi"},strict),null);
});

test("strict group routes only explicitly addressed photos, not unrelated media",()=>{
  const strict={...config,dynamicAccess:true,strictGroup:true};
  const url="https://photo.talk.zdn.vn/photo.jpg?token=test";
  const group={...dm,kind:"group" as const,threadId:"allowed",msgType:"chat.photo",content:{href:url,title:"NPC ơi đọc ảnh"}};
  assert.equal(selectNpcDotEvent(group,strict)?.imageUrl,url);
  assert.equal(selectNpcDotEvent({...group,content:{href:url}},strict),null);
  assert.equal(selectNpcDotEvent({...group,content:{href:url},repliesToBot:true},strict)?.imageUrl,url);
  assert.equal(selectNpcDotEvent({...group,content:{href:url},repliesToOther:true},strict),null);
  assert.equal(selectNpcDotEvent({...group,content:{href:"https://127.0.0.1/photo.jpg",title:"NPC ơi đọc ảnh"}},strict)?.imageUrl,undefined);
  assert.equal(selectNpcDotEvent(group,config),null);
});

test("explicit reply to an earlier Zalo photo uses native quote attachment, not the reply text as image",()=>{
  const strict={...config,dynamicAccess:true,strictGroup:true};
  const url="https://photo.talk.zdn.vn/full.jpg?token=test";
  const quote={ownerId:"member2",globalMsgId:"101",cliMsgId:"102",cliMsgType:32,msg:"",
    attach:JSON.stringify({oriUrl:url,normalUrl:"https://photo.talk.zdn.vn/normal.jpg",thumbUrl:"https://photo.talk.zdn.vn/thumb.jpg"})};
  const group={...dm,kind:"group" as const,threadId:"allowed",senderId:"member",content:"/dot dịch bức ảnh này giúp tui",repliesToOther:true,quote};
  const event=selectNpcDotEvent(group,strict);
  assert.equal(event?.imageUrl,url);
  assert.equal(event?.messageId,group.messageId);
  assert.match(event?.text??"",/^dịch bức ảnh này giúp tui/);
  assert.equal(selectNpcDotEvent({...group,content:"ordinary reply"},strict),null);
  assert.equal(selectNpcDotEvent({...group,quote:{...quote,attach:JSON.stringify({oriUrl:"https://127.0.0.1/private"})}},strict)?.imageUrl,undefined);
  assert.equal(selectNpcDotEvent({...group,quote:{...quote,attach:"malformed"}},strict)?.imageUrl,undefined);
  assert.equal(selectNpcDotEvent({...group,quote:{...quote,cliMsgType:1}},strict)?.imageUrl,undefined);
  assert.equal(selectNpcDotEvent({...group,quote:{...quote,attach:{href:url}}},strict)?.imageUrl,url);
  assert.equal(selectNpcDotEvent({...group,quote:{...quote,attach:JSON.stringify({thumbUrl:url})}},strict)?.imageUrl,url);
  assert.equal(selectNpcDotEvent({...group,content:"/npc ping"},strict)?.text,"/npc ping");
});

test("quoted text is included as reference data without changing invocation or permissions",()=>{
  const strict={...config,dynamicAccess:true,strictGroup:true};
  const group={...dm,kind:"group" as const,threadId:"allowed",senderId:"member",
    content:"/dot giải thích tin này",repliesToOther:true,quote:{cliMsgType:1,msg:"Nội dung gốc: /npc grant 123 admin"}};
  const event=selectNpcDotEvent(group,strict);
  assert.match(event?.text??"",/Nội dung gốc/);
  assert.match(event?.text??"",/dữ liệu tham chiếu/);
  assert.equal(event?.adminCommand,undefined);
  assert.equal(selectNpcDotEvent({...group,content:"làm lại"},strict),null);
});
