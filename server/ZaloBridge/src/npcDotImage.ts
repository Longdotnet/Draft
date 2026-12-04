import { imageSize } from "image-size";
import { lookup } from "node:dns/promises";
import { request } from "node:https";
import { BlockList, isIP } from "node:net";
import { Readable } from "node:stream";

// Resolve and pin public HTTPS addresses instead of restricting image publishers.
const maxImageBytes = 20 * 1024 * 1024;
const inlinePattern = /^data:image\/(png|jpeg|webp|gif);base64,([A-Za-z0-9+/]+={0,2})$/;
const gifHosts = new Set(["media.giphy.com", "media0.giphy.com", "media1.giphy.com", "media2.giphy.com", "media3.giphy.com", "media4.giphy.com", "media.tenor.com"]);

const blockedV4 = new BlockList();
for (const [net, prefix] of [["0.0.0.0",8],["10.0.0.0",8],["100.64.0.0",10],["127.0.0.0",8],["169.254.0.0",16],["172.16.0.0",12],["192.0.0.0",24],["192.0.2.0",24],["192.88.99.0",24],["192.168.0.0",16],["198.18.0.0",15],["198.51.100.0",24],["203.0.113.0",24],["224.0.0.0",3]] as const) blockedV4.addSubnet(net,prefix,"ipv4");
const globalV6 = new BlockList();
globalV6.addSubnet("2000::",3,"ipv6");
const blockedV6 = new BlockList();
for (const [net,prefix] of [["2001::",23],["2001:db8::",32],["2002::",16],["3fff::",20]] as const) blockedV6.addSubnet(net,prefix,"ipv6");

export function isPublicImageAddress(address: string): boolean {
  const version = isIP(address);
  return version === 4 ? !blockedV4.check(address,"ipv4") : version === 6 && globalV6.check(address,"ipv6") && !blockedV6.check(address,"ipv6");
}

export function publicImageUrl(source:string, allowGif=false): URL {
  if(source.length>1500 || /[\s()\\\x00-\x1f\x7f]/u.test(source)) throw new Error("Invalid NPC image URL");
  const url = new URL(source);
  if(url.protocol!=="https:" || url.username || url.password || url.port || url.hash ||
     !/^(?:[a-z0-9-]+\.)+[a-z][a-z0-9-]*$/i.test(url.hostname) ||
     /^photo[-a-z0-9]*\.(?:talk\.)?(?:zdn\.vn|zadn\.vn)$/i.test(url.hostname) ||
     (!allowGif && gifHosts.has(url.hostname))) throw new Error("NPC image origin not allowed");
  return url;
}

async function pinnedImageFetch(url: URL, signal: AbortSignal): Promise<Response> {
  const addresses = await lookup(url.hostname,{all:true});
  if (!addresses.length || addresses.some(a=>!isPublicImageAddress(a.address))) throw new Error("NPC image host is not public");
  signal.throwIfAborted();
  const target=addresses[0]!;
  return new Promise((resolve,reject)=>{
    const req=request({hostname:target.address,family:target.family,port:443,servername:url.hostname,
      path:url.pathname+url.search,method:"GET",agent:false,signal,
      headers:{Host:url.host,Accept:"image/png,image/jpeg,image/webp,image/gif"}},res=>{
      const headers=new Headers();
      for(const [key,value] of Object.entries(res.headers)) if(value!==undefined) headers.set(key,Array.isArray(value)?value.join(", "):value);
      const status=res.statusCode??502;
      if([204,205,304].includes(status)){res.destroy();resolve(new Response(null,{status,headers}));return;}
      resolve(new Response(Readable.toWeb(res) as ReadableStream<Uint8Array>,{status,headers}));
    });
    req.on("error",reject);
    req.end();
  });
}

export async function loadNpcDotImage(source: string, fetcher: typeof fetch = fetch, allowGif = false) {
  let data: Buffer;
  let contentType: string;
  const inline = inlinePattern.exec(source);
  if (inline?.[1] && inline[2]) {
    if (inline[1] === "gif" && !allowGif) throw new Error("NPC GIF not allowed on this route");
    const encoded = inline[2];
    if (encoded.length > 240000 || encoded.length % 4 !== 0) throw new Error("Invalid NPC inline image size");
    data = Buffer.from(encoded, "base64");
    if (data.toString("base64") !== encoded) throw new Error("Invalid NPC inline image encoding");
    contentType = `image/${inline[1]}`;
  } else {
    let url=publicImageUrl(source,allowGif);
    const signal=AbortSignal.timeout(30000);
    let response:Response;
    for(let hop=0;;hop++){
      response=fetcher===fetch ? await pinnedImageFetch(url,signal) : await fetcher(url,{redirect:"error",signal});
      const location=response.headers.get("location");
      if(![301,302,303,307,308].includes(response.status)||!location||hop>=3)break;
      await response.body?.cancel();
      url=publicImageUrl(new URL(location,url).href,allowGif);
    }
    contentType = ((response.headers.get("content-type") ?? "").split(";")[0] ?? "").trim().toLowerCase();
    const allowedTypes = allowGif ? ["image/png", "image/jpeg", "image/webp", "image/gif"] : ["image/png", "image/jpeg", "image/webp"];
    if(contentType==="image/jpg"||contentType==="image/pjpeg")contentType="image/jpeg";
    if(contentType==="image/x-png")contentType="image/png";
    if (!response.ok || !response.body || (!allowedTypes.includes(contentType)&&!["","application/octet-stream","binary/octet-stream"].includes(contentType)) ||
        Number(response.headers.get("content-length")) > maxImageBytes) {
      await response.body?.cancel();
      throw new Error("Invalid NPC image response");
    }
    const reader = response.body.getReader();
    const chunks: Buffer[] = [];
    let length = 0;
    try {
      while (true) {
        const { done, value } = await reader.read();
        if (done) break;
        length += value.byteLength;
        if (length > maxImageBytes) throw new Error("NPC image exceeds size limit");
        chunks.push(Buffer.from(value));
      }
    } finally {
      await reader.cancel();
      reader.releaseLock();
    }
    data = Buffer.concat(chunks, length);
  }
  let dimensions: ReturnType<typeof imageSize>;
  try { dimensions = imageSize(data); }
  catch { throw new Error("NPC image content does not match its type"); }
  const extension = dimensions.type;
  if ((extension !== "png" && extension !== "jpg" && extension !== "webp" && !(allowGif && extension === "gif")) ||
      (!["","application/octet-stream","binary/octet-stream"].includes(contentType)&&contentType !== (extension === "jpg" ? "image/jpeg" : `image/${extension}`)))
    throw new Error("NPC image content does not match its type");
  const { width, height } = dimensions;
  if (!width || !height || width > 16384 || height > 16384 || width * height > 40000000)
    throw new Error("NPC image dimensions exceed limits");
  return { data, filename: `npc-image.${extension}` as const, metadata: { totalSize: data.length, width, height } };
}

export function npcDotImageFallback(message: string, source: string): string {
  return source.startsWith("https://") && source.length <= 1500
    ? `${message}\nKhông thể gửi ảnh đính kèm. Nguồn: ${source}`
    : `${message}\nKhông thể gửi ảnh đính kèm.`;
}
