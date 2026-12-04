import test from "node:test";
import assert from "node:assert/strict";
import {bytesFrom,executeNpcActionWithApi, NpcOriginalCache, validateFileInput, type NpcAction, type NpcActionApi} from "../src/npcGroupActions.js";
import {NpcObservedHistory} from "../src/npcObservedHistory.js";
const request:NpcAction={accountId:"100",groupId:"200",actorId:"300",messageId:"400",action:"react",args:{reaction:"heart"},allowAdmin:true,deadlineUnixSeconds:Math.floor(Date.now()/1000)+180};
const raw={msgId:"400",cliMsgId:"401",uidFrom:"300",msgType:"webchat",ts:String(Date.now()),content:"test",ttl:0};
const cache=new NpcOriginalCache();cache.remember("100","200","300","400",raw);
const original=cache.get("100","200","300","400");
const run=<T>(f:()=>Promise<T>)=>f();
const poll={poll_id:123,question:"Test",allow_multi_choices:false,closed:false,options:[{option_id:1,content:"A",votes:2,voters:["private"],voted:true},{option_id:2,content:"B",votes:1}]};
test("native reaction and quote bound to exact original message",async()=>{
  assert.equal(cache.get("100","200","301","400"),undefined);
  const api={addReaction:async(icon,dest)=>{assert.equal(icon,"/-heart");assert.deepEqual(dest,{data:{msgId:"400",cliMsgId:"401"},threadId:"200",type:1});return {msgIds:[99]};},sendMessage:async(msg,group,type)=>{assert.equal(group,"200");assert.equal(type,1);assert.equal(msg.quote?.msgId,"400");return {message:{msgId:"88"}};}} satisfies Partial<NpcActionApi>;
  assert.equal((await executeNpcActionWithApi(api as unknown as NpcActionApi,request,original,3,run)).receiptId,"99");
  assert.equal((await executeNpcActionWithApi(api as unknown as NpcActionApi,request,undefined,3,run)).status,"rejected");
  assert.equal((await executeNpcActionWithApi(api as unknown as NpcActionApi,{...request,action:"quote_reply",args:{text:"OK"}},original,3,run)).receiptId,"88");
});
test("poll list/read/vote verifies group and admin and omits voter identity",async()=>{
  let voted=0;
  const api={getListBoard:async(_,group)=>{assert.equal(group,"200");return {items:[{boardType:3,data:poll}]};},getPollDetail:async(id)=>{assert.equal(id,123);return poll;},votePoll:async(id,opts)=>{assert.equal(id,123);assert.deepEqual(opts,[1]);voted++;return {options:poll.options};}} satisfies Partial<NpcActionApi>;
  const exec=(action:NpcAction["action"],args:Record<string,unknown>,allowAdmin=true)=>executeNpcActionWithApi(api as unknown as NpcActionApi,{...request,action,args,allowAdmin},original,3,run);
  const list=await exec("list_polls",{});assert.equal(list.status,"ok");assert.ok(!JSON.stringify(list).includes("private"));
  assert.equal((await exec("read_poll",{poll_id:"123"})).status,"ok");
  assert.equal((await exec("vote_poll",{poll_id:"124",option_ids:["1"]})).status,"rejected");
  assert.equal((await exec("vote_poll",{poll_id:"123",option_ids:["1"]},false)).status,"rejected");
  assert.equal((await exec("vote_poll",{poll_id:"123",option_ids:["1"]})).receiptId,"123");assert.equal(voted,1);
});
test("native reminder and file validates payload and requires receipt",async()=>{
  const api={createReminder:async(opts,group,type)=>{assert.equal(group,"200");assert.equal(type,1);assert.equal(opts.repeat,2);return {id:"77"};},sendMessage:async(msg)=>{assert.equal(msg.attachments?.[0]?.data.toString(),"hello");return {attachment:[{msgId:"66"}]};}} satisfies Partial<NpcActionApi>;
  const exec=(action:NpcAction["action"],args:Record<string,unknown>)=>executeNpcActionWithApi(api as unknown as NpcActionApi,{...request,action,args},original,3,run);
  assert.equal((await exec("create_reminder",{title:"Test",start_time:new Date(Date.now()+120000).toISOString().replace(/\.\d{3}Z$/,"Z"),repeat:"weekly"})).receiptId,"77");
  assert.equal((await exec("send_file",{filename:"test.txt",text:"hello"})).receiptId,"66");
  assert.equal(validateFileInput({filename:"../x.txt",text:"hello"}),null);
  assert.equal(validateFileInput({filename:"test.pdf",text:"hello"}),null);
});

test("video and voice use provider upload receipts rather than invented media URLs",async()=>{
  const base64=Buffer.from("000000186674797069736f6d00000000","hex").toString("base64");
  const thumbnail="data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a1X0AAAAASUVORK5CYII=";
  const uploads:string[]=[];
  const api={
    uploadAttachment:async(source,group,type)=>{assert.equal(group,"200");assert.equal(type,1);uploads.push(source.filename);
      return source.filename.endsWith(".mp4")?[{fileType:"video",fileUrl:"https://file.dlfl.vn/test.mp4"}]:
        source.filename.endsWith(".m4a")?[{fileType:"others",fileUrl:"https://f146-zvc.dlmd.me/test.m4a"}]:
        [{fileType:"image",normalUrl:"https://dlfl.me.evil.example/test.png",thumbUrl:"https://photo.zdn.vn/test.png"}];},
    sendVoice:async(opts)=>{assert.equal(opts.voiceUrl,"https://f146-zvc.dlmd.me/test.m4a");return {msgId:"88"};},
    sendVideo:async(opts)=>{assert.equal(opts.videoUrl,"https://file.dlfl.vn/test.mp4");assert.equal(opts.thumbnailUrl,"https://photo.zdn.vn/test.png");return {msgId:"89"};}
  } satisfies Partial<NpcActionApi>;
  const exec=(action:NpcAction["action"],args:Record<string,unknown>)=>executeNpcActionWithApi(api as unknown as NpcActionApi,{...request,action,args},original,3,run);
  assert.equal((await exec("send_video",{base64,thumbnail,duration_ms:1000,width:16,height:16})).receiptId,"89");
  assert.equal((await exec("send_voice",{base64})).receiptId,"88");
  assert.equal((await exec("send_voice",{url:"https://127.0.0.1/a.m4a"})).status,"rejected");
  assert.equal(uploads.length,3);
});

test("prepared video payload supports 10 MiB without expanding voice/file budgets",async()=>{
  for(const size of [562500,562501,1024*1024,5*1024*1024,10*1024*1024]){
    const data=Buffer.alloc(size,0x55);
    const encoded=data.toString("base64");
    assert.deepEqual(await bytesFrom({base64:encoded},"video/mp4"),data);
    if(size>562500)await assert.rejects(bytesFrom({base64:encoded},"audio/mp4"),/media_source_invalid/);
  }
  await assert.rejects(bytesFrom({base64:Buffer.alloc(10*1024*1024+1).toString("base64")},"video/mp4"),/media_source_invalid/);
});

test("media upload receipt rejects lookalikes, credentials, plain HTTP and missing URL before native send",async()=>{
  const base64=Buffer.from("000000186674797069736f6d00000000","hex").toString("base64");
  let calls=0;
  for(const url of [undefined,"https://video.dlmd.me.evil.example/a","https://dlfl.vn.evil.example/a","https://u:p@video.dlmd.me/a","http://video.dlmd.me/a","https://video.dlmd.me:444/a"]){
    const api={uploadAttachment:async()=>[{fileType:"others",fileUrl:url}],sendVoice:async()=>{calls++;return {msgId:"88"};}} satisfies Partial<NpcActionApi>;
    const result=await executeNpcActionWithApi(api as unknown as NpcActionApi,{...request,action:"send_voice",args:{base64}},original,3,run);
    assert.equal(result.reason,"provider_upload_url_unavailable");
  }
  assert.equal(calls,0);
});

test("media download accepts binary CDN header without changing URL case, rejects HTML and oversize",async()=>{
  const url="https://raw.githubusercontent.com/Test/Media/main/Test.mp4";
  const bytes=Buffer.from("000000186674797069736f6d00000000","hex");
  assert.deepEqual(await bytesFrom({url},"video/mp4",async(u,o)=>{
    assert.equal(String(u),url);assert.equal(o?.redirect,"error");
    return new Response(new Uint8Array(bytes),{headers:{"content-type":"application/octet-stream"}});
  }),bytes);
  await assert.rejects(bytesFrom({url},"video/mp4",async()=>new Response("html",{headers:{"content-type":"text/html"}})),/media_content_type_unsupported/);
  await assert.rejects(bytesFrom({url},"video/mp4",async()=>new Response(new Uint8Array(bytes),{headers:{"content-length":"20971521"}})),/media_size_limit/);
});

test("reminder reads normalize provider data and distinguish empty from malformed",async()=>{
  let boardCalls=0;
  const api={getListReminder:async()=>[{id:"777",params:JSON.stringify({title:"Meeting"}),startTime:Date.now()+60000,repeat:1,creatorId:"secret"}],
    getListBoard:async()=>{boardCalls++;return {items:[]};}};
  const exec=()=>executeNpcActionWithApi(api as unknown as NpcActionApi,{...request,action:"list_reminders",args:{}},original,3,run);
  const result=await exec();
  assert.equal(result.status,"ok");
  assert.equal((result.data as any).reminders[0].title,"Meeting");
  assert.ok(!JSON.stringify(result).includes("secret"));
  assert.equal(boardCalls,0);
  api.getListReminder=async()=>[];
  assert.equal((await exec()).status,"ok");
  assert.equal(boardCalls,0);
});

test("failed reminder endpoint falls back to timed notes in the same group only",async()=>{
  const api={getListReminder:async()=>{throw new SyntaxError("invalid payload");},
    getListBoard:async(_:unknown,g:string)=>{assert.equal(g,"200");return {items:[
      {boardType:1,data:{id:"12",type:0,startTime:-1,params:{title:"plain note"}}},
      {boardType:1,data:{id:"13",type:0,startTime:Date.now()+60000,repeat:0,params:{title:"Reminder"}}},
      {boardType:3,data:{id:"14",type:0,startTime:Date.now(),params:{title:"poll"}}}
    ]};}};
  const result=await executeNpcActionWithApi(api as unknown as NpcActionApi,{...request,action:"list_reminders",args:{}},original,3,run);
  assert.equal(result.status,"ok");
  assert.equal((result.data as any).source,"zalo_group_board");
  assert.equal((result.data as any).complete,false);
  assert.deepEqual((result.data as any).reminders.map((r:any)=>r.title),["Reminder"]);
});

test("history empty or unavailable is not reported as successful empty history",async()=>{
  const api={getGroupChatHistory:async()=>({groupMsgs:[]})};
  const r={...request,action:"group_history" as const,args:{hours:1,limit:10}};
  assert.equal((await executeNpcActionWithApi(api as unknown as NpcActionApi,r,original,3,run)).reason,"history_unavailable");
  const populated={getGroupChatHistory:async()=>({groupMsgs:[{data:{ts:Math.floor(Date.now()/1000),content:"test https://example.com/secret",dName:"Member"}}]})};
  const result=await executeNpcActionWithApi(populated as unknown as NpcActionApi,r,original,3,run);
  assert.equal(result.status,"ok");
  assert.equal((result.data as any).messages[0].text,"test [link]");
  assert.equal((await executeNpcActionWithApi(populated as unknown as NpcActionApi,{...r,allowAdmin:false},original,3,run)).status,"rejected");
});

test("observed history retains accepted turns and opt-in group text without cross-group leakage",()=>{
  let now=Date.now();
  const history=new NpcObservedHistory(()=>now);
  const msg={msgId:"9",ts:now,content:"real text https://example.com",dName:"123456789"};
  history.observe("200",msg,false);
  assert.equal(history.read("200",1,50).length,0);
  history.observe("200",msg,false,true);
  history.observe("200",msg,false,true);
  assert.deepEqual(history.read("200",1,50).map(x=>[x.sender,x.text]),[["Member","real text [link]"]]);
  history.enable("200");
  history.observe("200",{...msg,msgId:"10",content:"ordinary group text"},false);
  history.observe("201",{...msg,msgId:"11",content:"unrelated"},false);
  assert.equal(history.read("200",1,50).length,2);
  assert.equal(history.read("201",1,50).length,0);
  now+=25*3600_000;
  assert.equal(history.read("200",24,50).length,0);
});

test("scheduled text is internal, admin-bound and requires a provider receipt",async()=>{
  let calls=0;
  const api={sendMessage:async(m:{msg:string},g:string,t:number)=>{
    calls++;assert.equal(m.msg,"Scheduled test");assert.equal(g,"200");assert.equal(t,1);
    return {message:{msgId:"12345"}};
  }};
  const r={...request,action:"scheduled_text" as const,args:{text:"Scheduled test"},
    messageId:"schedule:"+"a".repeat(64)+":123456"};
  assert.equal((await executeNpcActionWithApi(api as unknown as NpcActionApi,{...r,allowAdmin:false},undefined,3,run)).status,"rejected");
  assert.equal((await executeNpcActionWithApi(api as unknown as NpcActionApi,{...r,messageId:"123"},undefined,3,run)).status,"rejected");
  assert.equal(calls,0);
  const result=await executeNpcActionWithApi(api as unknown as NpcActionApi,r,undefined,3,run);
  assert.equal(result.receiptId,"12345");
  assert.equal(calls,1);
});
