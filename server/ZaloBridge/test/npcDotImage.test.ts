import assert from "node:assert/strict";
import test from "node:test";
import { loadNpcDotImage, npcDotImageFallback, isPublicImageAddress } from "../src/npcDotImage.js";
import { sendNpcPrivateMessageWithApi } from "../src/zaloGateway.js";

const png = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a1X0AAAAASUVORK5CYII=", "base64");
const publicUrl = "https://upload.wikimedia.org/example.png";

test("NPC private image accepts inline PNG bytes without network access", async () => {
  const result = await loadNpcDotImage(`data:image/png;base64,${png.toString("base64")}`, async () => {
    throw new Error("Unexpected network request");
  });
  assert.deepEqual(result.data, png);
  assert.equal(result.filename, "npc-image.png");
  assert.equal(result.metadata.totalSize, png.length);
  assert.equal(result.metadata.width, 1);
  assert.equal(result.metadata.height, 1);
  await assert.rejects(loadNpcDotImage(`data:image/jpeg;base64,${png.toString("base64")}`), /does not match/);
});

test("NPC public image download validates origin, redirect policy, MIME and bounded stream", async () => {
  let calls = 0;
  const mockFetch: typeof fetch = async (url, options) => {
    calls++;
    assert.equal(String(url), publicUrl);
    assert.equal(options?.redirect, "error");
    return new Response(new Uint8Array(png), { headers: { "content-type": "image/png" } });
  };
  assert.deepEqual((await loadNpcDotImage(publicUrl, mockFetch)).data, png);
  for (const url of ["https://127.0.0.1/image.png", "https://localhost/image.png", "https://user@upload.wikimedia.org/image.png", "http://upload.wikimedia.org/image.png", "https://upload.wikimedia.org:1234/image.png"]) {
    await assert.rejects(loadNpcDotImage(url, mockFetch), /origin not allowed/);
  }
  assert.equal(calls, 1);
  assert.deepEqual((await loadNpcDotImage(publicUrl,async()=>new Response(new Uint8Array(png),{headers:{"content-type":"application/octet-stream"}}))).data,png);
  await assert.rejects(loadNpcDotImage(publicUrl,async()=>new Response("<html>bad</html>",{headers:{"content-type":"application/octet-stream"}})),/does not match/);
  await assert.rejects(loadNpcDotImage(publicUrl, async () => new Response("not an image", { headers: { "content-type": "image/png" } })), /does not match/);
  await assert.rejects(loadNpcDotImage(publicUrl, async () => new Response(new Uint8Array(20 * 1024 * 1024 + 1), { headers: { "content-type": "image/png" } })), /size limit/);
  const large = Buffer.concat([png,Buffer.alloc(6*1024*1024)]);
  assert.equal((await loadNpcDotImage(publicUrl,async()=>new Response(new Uint8Array(large),{headers:{"content-type":"image/png"}}))).metadata.totalSize,large.length);
  assert.equal(npcDotImageFallback("Caption", publicUrl), `Caption\nKhông thể gửi ảnh đính kèm. Nguồn: ${publicUrl}`);
  assert.doesNotMatch(npcDotImageFallback("Caption", "data:image/png;base64,abc"), /base64/);
});

test("Public image CDN and unrelated publishers are allowed, internal addresses are not", async () => {
  const openaiUrl = "https://images.ctfassets.net/kftzwdyauwt9/example.png";
  const fetcher: typeof fetch = async (url) => {
    assert.equal(String(url), openaiUrl);
    return new Response(new Uint8Array(png), { headers: { "content-type": "image/png" } });
  };
  assert.deepEqual((await loadNpcDotImage(openaiUrl, fetcher)).data, png);
  for(const url of ["https://images.ctfassets.net/other/example.png","https://i.pinimg.com/example.png","https://kenh14cdn.com/example.png"]){
    assert.deepEqual((await loadNpcDotImage(url,async()=>new Response(new Uint8Array(png),{headers:{"content-type":"image/png"}}))).data,png);
  }
  for(const ip of ["127.0.0.1","10.0.0.1","169.254.169.254","100.64.0.1","::1","::ffff:8.8.8.8","fc00::1","2001:db8::1","2002:7f00:1::1"]) assert.equal(isPublicImageAddress(ip),false,ip);
  for(const ip of ["8.8.8.8","1.1.1.1","2606:4700:4700::1111"]) assert.equal(isPublicImageAddress(ip),true,ip);
  await assert.rejects(loadNpcDotImage("https://example.com/a.png",async()=>new Response(null,{status:302,headers:{Location:"https://127.0.0.1/a.png"}})),/origin not allowed/);
});

test("private provider send uses an actual attachment, verifies its receipt and falls back before sending", async () => {
  const inline = `data:image/png;base64,${png.toString("base64")}`;
  let sends = 0;
  const api: Parameters<typeof sendNpcPrivateMessageWithApi>[0] = {
    async sendMessage(message, threadId, type) {
      sends++;
      assert.equal(threadId, "owner");
      assert.equal(type, 0); // SDK ThreadType.User
      if (sends <= 2) {
        assert.equal(message.msg, "Caption");
        assert.equal(message.attachments?.length, 1);
        const attachment = message.attachments?.[0];
        assert.ok(attachment && typeof attachment !== "string");
        assert.deepEqual(attachment.data, png);
        return sends === 1 ? { attachment: [{ msgId: "photo-receipt" }] } : { message: { msgId: "text-only" } };
      }
      assert.equal(message.attachments, undefined);
      assert.equal(message.msg, "Caption\nhttps://untrusted.example/image.png");
      return { message: { msgId: "fallback-receipt" } };
    },
  };
  assert.deepEqual(await sendNpcPrivateMessageWithApi(api, "owner", "Fallback", inline, "Caption"),
    { sent: true, mock: false, messageId: "photo-receipt", imageDelivered: true });
  assert.equal((await sendNpcPrivateMessageWithApi(api, "owner", "Fallback", inline, "Caption")).messageId, null);
  assert.deepEqual(await sendNpcPrivateMessageWithApi(api, "owner", "Caption\nhttps://untrusted.example/image.png", "https://untrusted.example/image.png", "Caption"),
    { sent: true, mock: false, messageId: "fallback-receipt", imageDelivered: false });
  assert.equal(sends, 3);
});
