"""Bounded direct-media inspection and preparation; never fetch a playback page."""
import asyncio
import json
import math
import logging
import os
from pathlib import Path
import shutil
import tempfile
from urllib.parse import urljoin

import httpx

from .errors import BridgeError
from .media_discovery import public_media_url, MEDIA_USER_AGENT
from .npc_photo import public_image_target

MAX_BYTES = 20 * 1024 * 1024
MAX_DURATION = 600
VIDEO_BUDGET = 10 * 1024 * 1024
logger = logging.getLogger(__name__)
MIMES = {"image/gif": "gif", "video/mp4": "mov", "video/webm": "matroska"}
GENERIC = {"", "application/octet-stream", "binary/octet-stream"}
_slots = asyncio.Semaphore(2)


def media_type(data: bytes):
    if data[:6] in (b"GIF87a", b"GIF89a"):
        return "image/gif"
    if len(data) >= 16 and data[4:8] == b"ftyp":
        return "video/mp4"
    if data[:4] == b"\x1a\x45\xdf\xa3":
        return "video/webm"
    return None


async def fetch_media(url: str, *, transport=None):
    try:
        async with asyncio.timeout(25):
            async with httpx.AsyncClient(transport=transport, timeout=12, trust_env=False,
                                         follow_redirects=False, limits=httpx.Limits(max_keepalive_connections=0),
                                         headers={"User-Agent": MEDIA_USER_AGENT, "Accept-Encoding": "identity"}) as client:
                for hop in range(4):
                    if not public_media_url(url):
                        raise BridgeError("invalid_media_url", "Use a public direct media URL.", 422)
                    target, headers, extensions = (await public_image_target(url, allow_gif=True)
                        if transport is None else (url, {}, {}))
                    async with client.stream("GET", target, headers={**headers, "Accept": "video/mp4,video/webm,image/gif"},
                                             extensions=extensions) as r:
                        if r.status_code in (301,302,303,307,308) and hop < 3 and r.headers.get("location"):
                            url = urljoin(url, r.headers["location"])
                            continue
                        if r.status_code != 200:
                            raise BridgeError("media_unavailable", f"Media download failed (HTTP {r.status_code}).", 422)
                        if r.headers.get("content-encoding", "identity").lower() != "identity":
                            raise BridgeError("invalid_media", "Unexpected encoded media response.", 422)
                        mime = r.headers.get("content-type", "").split(";")[0].strip().lower()
                        size = r.headers.get("content-length", "")
                        if mime not in MIMES and mime not in GENERIC:
                            raise BridgeError("invalid_media", "Not a direct GIF/MP4/WebM asset.", 422)
                        if size.isdigit() and int(size) > MAX_BYTES:
                            raise BridgeError("media_too_large", "Media exceeds 20 MiB.", 422)
                        data = bytearray()
                        async for chunk in r.aiter_bytes():
                            if len(data) + len(chunk) > MAX_BYTES:
                                raise BridgeError("media_too_large", "Media exceeds 20 MiB.", 422)
                            data.extend(chunk)
                        actual = media_type(data)
                        if not actual or mime not in GENERIC and actual != mime:
                            raise BridgeError("invalid_media", "Media signature does not match content.", 422)
                        return bytes(data), actual
    except (httpx.HTTPError, TimeoutError):
        raise BridgeError("media_unavailable", "Could not download media.", 422) from None
    raise BridgeError("media_unavailable", "Redirect limit exceeded.", 422)


def binary(name):
    path = os.getenv("NPC_" + name.upper() + "_PATH") or shutil.which(name)
    if not path:
        raise BridgeError("media_processor_unavailable", f"{name} is not installed.", 503)
    return path


async def run(name, args, timeout=12):
    # Only fixed argument lists, isolated temporary files and local protocols.
    # Never pass model-supplied arguments, file paths, URLs or shell commands.
    try:
        process = await asyncio.create_subprocess_exec(binary(name), *args,
            stdin=asyncio.subprocess.DEVNULL, stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.DEVNULL)
    except OSError:
        raise BridgeError("media_processor_unavailable", f"{name} could not start.", 503) from None
    try:
        output, _ = await asyncio.wait_for(process.communicate(), timeout)
    except (TimeoutError, asyncio.CancelledError):
        if process.returncode is None:
            process.kill()
            await process.wait()
        raise
    if process.returncode != 0 or len(output) > 512 * 1024:
        raise BridgeError("media_decode_failed", "Media cannot be decoded.", 422)
    return output


def input_args(path, mime):
    return ["-protocol_whitelist", "file,pipe", "-max_alloc", "67108864", "-f", MIMES[mime], "-i", str(path)]


async def probe(path, mime):
    raw = await run("ffprobe", ["-v", "error", *input_args(path,mime),
        "-show_entries", "stream=codec_type,codec_name,width,height,duration,pix_fmt:format=duration",
        "-of", "json"])
    try:
        info = json.loads(raw)
        streams = info["streams"]
        video = next(s for s in streams if s["codec_type"] == "video")
        w, h = int(video["width"]), int(video["height"])
        duration = float(info.get("format", {}).get("duration") or video.get("duration") or 0)
        if not 0 < w <= 4096 or not 0 < h <= 4096 or w*h > 8_388_608 or not math.isfinite(duration) or not 0 < duration <= MAX_DURATION:
            raise ValueError("bounds")
        return {"width": w, "height": h, "duration_ms": round(duration*1000),
                "has_audio": any(s.get("codec_type") == "audio" for s in streams),
                "codec": video.get("codec_name"), "pixel_format":video.get("pix_fmt"),
                "audio_codecs":[s.get("codec_name") for s in streams if s.get("codec_type")=="audio"], "mime": mime}
    except (ValueError, TypeError, KeyError, StopIteration, OverflowError):
        raise BridgeError("media_metadata_invalid", "Invalid dimensions or duration (maximum 10 minutes).", 422) from None


async def frame(path, mime, seconds):
    return await run("ffmpeg", ["-v","error","-nostdin","-ss",f"{seconds:.3f}",
        "-threads","1",*input_args(path,mime),"-map","0:v:0","-an","-sn","-dn",
        "-frames:v","1","-filter_threads","1","-vf","scale=480:480:force_original_aspect_ratio=decrease",
        "-c:v","mjpeg","-q:v","5","-f","image2pipe","pipe:1"])


async def validate_original_mp4(path, meta):
    # Scan the complete container/video packet stream and decode all audio.
    # Decode representative video frames, rather than decoding every frame
    # before uploading a compatible, byte-identical file on a small host.
    progress = await run("ffmpeg", ["-v","error","-xerror","-nostdin","-threads","1",
        *input_args(path,"video/mp4"),"-map","0:v:0","-map","0:a?","-c:v","copy",
        "-c:a","pcm_s16le","-progress","pipe:1","-nostats","-f","null","-"],timeout=25)
    fields = dict(line.split("=",1) for line in progress.decode("ascii",errors="replace").splitlines() if "=" in line)
    try:
        end_ms = int(fields.get("out_time_us") or fields.get("out_time_ms") or "0") / 1000
        if fields.get("progress") != "end" or end_ms < meta["duration_ms"] - 350 or int(fields.get("frame","0")) <= 0:
            raise ValueError("incomplete scan")
    except (ValueError, TypeError):
        raise BridgeError("media_clip_incomplete","Original video packet scan was incomplete.",422) from None
    thumb = None
    for seconds in (0, meta["duration_ms"]*.5/1000, meta["duration_ms"]*.9/1000):
        pixels = await frame(path,"video/mp4",seconds)
        if not pixels.startswith(b"\xff\xd8\xff") or len(pixels)>180000:
            raise BridgeError("media_decode_failed","Could not decode a representative video frame.",422)
        if thumb is None:
            thumb = pixels
    return thumb


async def inspect_bytes(data, mime, max_frames=9):
    if len(data) > MAX_BYTES or media_type(data) != mime:
        raise BridgeError("invalid_media","Invalid media bytes.",422)
    try:
        async with asyncio.timeout(35):
            async with _slots:
                with tempfile.TemporaryDirectory(prefix="npc-media-") as tmp:
                    path = Path(tmp)/"input"
                    path.write_bytes(data)
                    meta = await probe(path,mime)
                    duration = meta["duration_ms"]/1000
                    frames = []
                    count=min(max_frames,max(3,math.ceil(duration/15)))
                    for i in range(count):
                        seconds=duration*(i+.25)/count
                        pixels = await frame(path,mime,seconds)
                        if pixels.startswith(b"\xff\xd8\xff") and len(pixels) <= 180000:
                            frames.append({"timestamp_ms": round(seconds*1000), "data": pixels})
                    if not frames:
                        raise BridgeError("media_decode_failed","No decodable video frames.",422)
                    return {**meta, "frames": frames, "coverage": "sampled_frames_only",
                            "audio_transcribed": False}
    except TimeoutError:
        raise BridgeError("media_processor_timeout","Media inspection timed out.",422) from None


async def prepare_clip(data, mime, start_ms, end_ms, output):
    if len(data)>MAX_BYTES or media_type(data)!=mime or output not in ("gif","mp4") or not 0<=start_ms<MAX_DURATION*1000 or (end_ms is not None and not start_ms<end_ms<=MAX_DURATION*1000):
        raise BridgeError("invalid_media_clip","Invalid media range.",422)
    try:
        async with asyncio.timeout(100):
            async with _slots:
                with tempfile.TemporaryDirectory(prefix="npc-clip-") as tmp:
                    src=Path(tmp)/"input"
                    dest=Path(tmp)/("clip."+output)
                    src.write_bytes(data)
                    meta=await probe(src,mime)
                    end_ms=meta["duration_ms"] if end_ms is None else end_ms
                    if end_ms>meta["duration_ms"]:
                        raise BridgeError("invalid_media_clip","Clip exceeds media duration.",422)
                    if end_ms<=start_ms:
                        raise BridgeError("invalid_media_clip","Empty media range.",422)
                    duration=(end_ms-start_ms)/1000
                    if output=="gif" and duration>30:
                        raise BridgeError("invalid_media_clip","Select up to 30 seconds for GIF, or use MP4 for the full video.",422)
                    full=start_ms==0 and end_ms==meta["duration_ms"]
                    if output=="gif" and full and mime=="image/gif" and len(data)<=180000:
                        await run("ffmpeg",["-v","error","-xerror","-nostdin","-threads","1",*input_args(src,mime),"-map","0:v:0","-f","null","-"],timeout=35)
                        thumb=await frame(src,mime,0)
                        if not thumb.startswith(b"\xff\xd8\xff") or len(thumb)>180000:
                            raise BridgeError("media_decode_failed","Could not create thumbnail.",422)
                        return data,{**meta,"processing":"original"},thumb
                    if output=="mp4" and full and mime=="video/mp4" and len(data)<=VIDEO_BUDGET and meta["codec"]=="h264" and meta["pixel_format"]=="yuv420p" and all(c=="aac" for c in meta["audio_codecs"]):
                        thumb=await validate_original_mp4(src,meta)
                        return data,{**meta,"processing":"original","validation":"packet_scan_audio_decode_sampled_video"},thumb
                    args=["-v","error","-nostdin","-ss",f"{start_ms/1000:.3f}","-threads","1",
                          *input_args(src,mime),"-t",f"{duration:.3f}","-map","0:v:0",
                          "-sn","-dn","-filter_threads","1"]
                    if output=="gif":
                        factor=min(1,200/max(meta["width"],meta["height"]))
                        w=max(1,int(meta["width"]*factor))
                        h=max(1,int(meta["height"]*factor))
                        args+=["-an","-vf",f"fps=6,scale={w}:{h}","-loop","0","-fs","180001"]
                    else:
                        audio=96 if meta["has_audio"] else 0
                        # Reserve container overhead and rate-control variance.
                        kbps=min(3500,int(VIDEO_BUDGET*8*.82/duration/1000)-audio)
                        if kbps<140:
                            raise BridgeError("media_budget_insufficient","Full video cannot fit the delivery budget at acceptable quality.",422)
                        short_edge=720 if kbps>=1400 else 480 if kbps>=650 else 360
                        factor=min(1,short_edge/min(meta["width"],meta["height"]),1280/max(meta["width"],meta["height"]))
                        w=max(2,int(meta["width"]*factor)//2*2)
                        h=max(2,int(meta["height"]*factor)//2*2)
                        args+=["-map","0:a:0?","-c:a","aac","-b:a","96k","-vf",f"scale={w}:{h}",
                               "-c:v","libx264","-preset","veryfast","-threads","1","-pix_fmt","yuv420p"]
                        # A size cap is only a resource fence, never a successful
                        # truncation. If the whole encode does not fit, retry once
                        # from the original bytes with a smaller rate.
                        for attempt in range(2):
                            if kbps<140:
                                raise BridgeError("media_budget_insufficient","Full video cannot fit at acceptable quality.",422)
                            await run("ffmpeg",[*args,"-b:v",f"{kbps}k","-maxrate",f"{kbps}k",
                                "-bufsize",f"{2*kbps}k","-movflags","+faststart",
                                "-fs",str(VIDEO_BUDGET+512*1024),"-y",str(dest)],timeout=70 if attempt==0 else 35)
                            size=dest.stat().st_size
                            try:
                                verified=await probe(dest,"video/mp4")
                            except BridgeError:
                                # An interrupted mux near the output fence may
                                # not have a readable header. Retry only this
                                # bounded size-related failure.
                                if size<VIDEO_BUDGET-256*1024:
                                    raise
                                verified={}
                            if size<=VIDEO_BUDGET and abs(verified.get("duration_ms",0)-(end_ms-start_ms))<=350 and verified.get("has_audio")==meta["has_audio"]:
                                break
                            logger.info("NPC video encode budget retry attempt=%d bytes=%d duration_ms=%d expected_ms=%d",
                                        attempt+1,size,verified.get("duration_ms",0),end_ms-start_ms)
                            if attempt:
                                raise BridgeError("media_budget_insufficient","Full video did not fit; try another authorized rendition without trimming.",422)
                            kbps=int(kbps*min(.72,.82*VIDEO_BUDGET/max(size,1)))
                        # Full video validated above; common post-check still
                        # verifies format, duration, audio and thumbnail.
                    if output=="gif":
                        await run("ffmpeg",[*args,str(dest)],timeout=70)
                    limit=180000 if output=="gif" else VIDEO_BUDGET
                    raw=dest.read_bytes()
                    actual=media_type(raw)
                    if actual!=("image/gif" if output=="gif" else "video/mp4") or len(raw)>limit:
                        raise BridgeError("media_too_large","Prepared media exceeds the delivery budget; try another rendition.",422)
                    verified=await probe(dest,actual)
                    if abs(verified["duration_ms"]-(end_ms-start_ms))>350 or output=="mp4" and verified["has_audio"]!=meta["has_audio"]:
                        raise BridgeError("media_clip_incomplete","Encoded clip duration is incomplete.",422)
                    thumb=await frame(dest,actual,0)
                    if not thumb.startswith(b"\xff\xd8\xff") or len(thumb)>180000:
                        raise BridgeError("media_decode_failed","Could not create thumbnail.",422)
                    return raw,{**verified,"processing":"transcoded"},thumb
    except TimeoutError:
        raise BridgeError("media_processor_timeout","Clip preparation timed out.",422) from None
