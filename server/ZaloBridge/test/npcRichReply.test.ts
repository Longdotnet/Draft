import test from "node:test";
import assert from "node:assert/strict";
import {buildNpcMentions,normalizeNpcRichReply} from "../src/npcRichReply.js";
import {sendNpcRichGroupMessageWithApi} from "../src/zaloGateway.js";
import {loadNpcDotImage} from "../src/npcDotImage.js";

const members=[{zaloUserId:"101",displayName:"Thanh Long 🏐",zaloName:"Thanh Long",avatarUrl:null},
  {zaloUserId:"102",displayName:"Pin",zaloName:null,avatarUrl:null},
  {zaloUserId:"103",displayName:"Bott",zaloName:null,avatarUrl:null}];

test("native mentions resolve current names and UTF-16 spans, never model-supplied UID",()=>{
  const plan=buildNpcMentions(["Long","Pin"],"chơi bóng nhé",members,"101","103",true,false)!;
  assert.ok(plan);
  assert.deepEqual(plan.mentions.map(m=>m.uid),["101","102"]);
  assert.deepEqual(plan.mentions.map(m=>plan.message.slice(m.pos,m.pos+m.len)),["@Thanh Long 🏐","@Pin"]);
  assert.equal(buildNpcMentions(["101"],"hello",members,"101","103",true,false),null);
  assert.equal(buildNpcMentions(["Bott"],"hello",members,"101","103",true,false),null);
  assert.equal(buildNpcMentions(["Pin"],"hello",members,"101","103",false,false),null);
  assert.equal(buildNpcMentions(["Long"],"hello",[...members,{...members[0]!,zaloUserId:"104",displayName:"Nguyễn Long",zaloName:null}],"101","103",true,false),null);
  assert.equal(buildNpcMentions(["@self"],"hello",members,"101","103",false,false)?.mentions[0]?.uid,"101");
  assert.equal(buildNpcMentions(["@all"],"hello",members,"101","103",true,false),null);
  assert.deepEqual(buildNpcMentions(["@all"],"hello",members,"101","103",false,true),{message:"@all hello",mentions:[{uid:"-1",pos:0,len:4}]});
  assert.equal(buildNpcMentions(["Pin","@all"],"hello",members,"101","103",true,true),null);
});

test("rich endpoint validates original request scope, size and mutually exclusive actions",()=>{
  const valid={accountId:"103",groupId:"999",actorId:"101",message:"hi",idempotencyKey:"npc-dot:"+"a".repeat(64)+":0",
    allowAll:false,deadlineUnixSeconds:Math.floor(Date.now()/1000)+180,mentionNames:["Pin"]};
  assert.ok(normalizeNpcRichReply(valid));
  for(const invalid of [{...valid,groupId:"other"},{...valid,actorId:"103"},{...valid,mentionNames:[]},
    {...valid,imageSource:"https://example.test/photo.png"},{...valid,allowAll:"true"},{...valid,idempotencyKey:"arbitrary"}])
    assert.equal(normalizeNpcRichReply(invalid),null);
});

test("group send uses SDK native mention/attachment fields and verifies matching receipts",async()=>{
  const plan=buildNpcMentions(["Pin"],"hello",members,"101","103",true,false)!;
  const attachment=await loadNpcDotImage("data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a1X0AAAAASUVORK5CYII=");
  let calls=0;
  const api:Parameters<typeof sendNpcRichGroupMessageWithApi>[0]={async sendMessage(content,group,type){
    calls++;assert.equal(group,"999");assert.equal(type,1);
    if(calls===1){assert.equal(content.msg,plan.message);assert.deepEqual(content.mentions,plan.mentions);return {message:{msgId:"11"}};}
    assert.deepEqual(content.attachments,[attachment]);
    return calls===2 ? {attachment:[{msgId:"12"}]} : {message:{msgId:"13"}};
  }};
  assert.deepEqual(await sendNpcRichGroupMessageWithApi(api,"999",plan.message,plan.mentions,undefined,false,true),{sent:true,mock:false,messageId:"11",mentionDelivered:true});
  assert.deepEqual(await sendNpcRichGroupMessageWithApi(api,"999","ảnh",undefined,attachment,true,false),{sent:true,mock:false,messageId:"12",imageDelivered:true});
  assert.deepEqual(await sendNpcRichGroupMessageWithApi(api,"999","ảnh",undefined,attachment,true,false),{sent:true,mock:false,messageId:null,imageDelivered:false});
});

test("group GIF keeps original GIF bytes and dimensions for SDK native gif path",async()=>{
  const source="data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==";
  await assert.rejects(loadNpcDotImage(source),/GIF not allowed/);
  const gif=await loadNpcDotImage(source,fetch,true);
  assert.equal(gif.filename,"npc-image.gif");
  assert.equal(gif.metadata.width,1);assert.equal(gif.metadata.height,1);
  const result=await sendNpcRichGroupMessageWithApi({async sendMessage(content,group,type){
    assert.equal(group,"999");assert.equal(type,1);assert.deepEqual(content.attachments,[gif]);
    return {attachment:[{msgId:"15"}]};
  }},"999","GIF",undefined,gif,true,false);
  assert.equal(result.imageDelivered,true);
});
