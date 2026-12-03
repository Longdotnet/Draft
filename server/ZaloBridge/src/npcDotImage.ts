import { imageSize } from "image-size";

// Only established public image origins may be fetched on behalf of a Dot.
// Do not use the generic configured-image downloader for model-provided URLs.
const imageHosts = new Set(["upload.wikimedia.org", "images.unsplash.com", "i.imgur.com", "raw.githubusercontent.com", "cdn.openai.com", "images.ctfassets.net"]);
const maxImageBytes = 5 * 1024 * 1024;
const inlinePattern = /^data:image\/(png|jpeg|webp);base64,([A-Za-z0-9+/]+={0,2})$/;

export async function loadNpcDotImage(source: string, fetcher: typeof fetch = fetch) {
  let data: Buffer;
  let contentType: string;
  const inline = inlinePattern.exec(source);
  if (inline?.[1] && inline[2]) {
    const encoded = inline[2];
    if (encoded.length > 240000 || encoded.length % 4 !== 0) throw new Error("Invalid NPC inline image size");
    data = Buffer.from(encoded, "base64");
    if (data.toString("base64") !== encoded) throw new Error("Invalid NPC inline image encoding");
    contentType = `image/${inline[1]}`;
  } else {
    if (source.length > 1500) throw new Error("Invalid NPC image URL size");
    const url = new URL(source);
    if (url.protocol !== "https:" || url.username || url.password || url.port || !imageHosts.has(url.hostname))
      throw new Error("NPC image origin not allowed");
    if (url.hostname === "images.ctfassets.net" && !url.pathname.startsWith("/kftzwdyauwt9/"))
      throw new Error("NPC image origin not allowed");
    const response = await fetcher(url, { redirect: "error", signal: AbortSignal.timeout(15000) });
    contentType = ((response.headers.get("content-type") ?? "").split(";")[0] ?? "").trim().toLowerCase();
    if (!response.ok || !response.body || !["image/png", "image/jpeg", "image/webp"].includes(contentType) ||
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
  if ((extension !== "png" && extension !== "jpg" && extension !== "webp") ||
      contentType !== (extension === "jpg" ? "image/jpeg" : `image/${extension}`))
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
