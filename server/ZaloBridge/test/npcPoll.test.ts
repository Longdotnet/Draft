import test from "node:test";
import assert from "node:assert/strict";
import { normalizeNpcPoll, createNpcPollWithApi, npcPollMemberIds } from "../src/npcPoll.js";

const input = {question:"Vote sân tuần này",options:["T2 18h30-21h30","T4 18h30-21h30","T6 18h30-21h30"],allowMultiChoices:true};
test("membership accepts exact provider UIDs including versioned directory", () => {
  const ids = npcPollMemberIds({memberIds:["100_0"],memVerList:["200_0","300","bad200","200_1"],currentMems:[{id:"400"}],adminIds:["500"]});
  assert.deepEqual([...ids].sort(),["100","200","300","400","500"]);
  assert.equal(ids.has("20"),false);
});
test("native poll validates and sends exactly the specified choices to provider", async () => {
  assert.deepEqual(normalizeNpcPoll(input),input);
  let calls=0;
  const result=await createNpcPollWithApi({createPoll:async(options,groupId)=>{
    calls++;
    assert.equal(groupId,"123");
    assert.deepEqual(options,{...input,expiredTime:0,allowAddNewOption:false,hideVotePreview:false,isAnonymous:false});
    return {poll_id:12345};
  }},"123",input);
  assert.equal(calls,1);
  assert.deepEqual(result,{created:true,mock:false,pollId:"12345"});
});
test("invalid poll or missing receipt is never treated as success",async()=>{
  for(const invalid of [{...input,options:["a"," A "]},{...input,options:["a"]},
    {...input,question:" "},{...input,allowMultiChoices:"true"}]){
    assert.equal(normalizeNpcPoll(invalid),null);
  }
  assert.equal(normalizeNpcPoll({...input,options:["a","b\nc"]}),null);
  for(const result of [{},{poll_id:0},{poll_id:"fake"},{poll_id:9007199254740992}]){
    await assert.rejects(createNpcPollWithApi({createPoll:async()=>result},"123",input),/receipt missing/);
  }
});
