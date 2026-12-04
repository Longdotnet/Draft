"""Public GIF/video discovery. Search metadata is not proof of media content."""
import asyncio
import os
import math
import re
import html
import json
from urllib.parse import urlsplit

import httpx

from .npc_photo import valid_public_image_url, public_image_target
from .errors import BridgeError

MEDIA_USER_AGENT = "NPC-MediaDiscovery/1.1 (https://github.com/Longdotnet/Draft)"
PEERTUBE_LICENSES = {1, 2}  # CC BY / CC BY-SA, with required source credit


def public_media_url(value: object) -> bool:
    if not valid_public_image_url(value, allow_gif=True):
        return False
    host = urlsplit(value).hostname or ""
    return not any(host == suffix or host.endswith("." + suffix) for suffix in
                   ("zdn.vn", "zadn.vn", "zalo.me", "dlmd.me", "dlfl.me", "dlfl.vn"))


def _text(value, limit=300):
    return value[:limit] if isinstance(value, str) else ""


def _plain(value, limit=500):
    return html.unescape(re.sub(r"<[^>]*>", " ", _text(value, 4000))).strip()[:limit]


def _commons(payload, kind):
    out = []
    pages = payload.get("query", {}).get("pages", [])
    for page in sorted(pages, key=lambda p: p.get("index", 999)):
        info = (page.get("imageinfo") or [{}])[0]
        mime = info.get("mime")
        url = info.get("url")
        source = info.get("descriptionurl")
        if not public_media_url(url) or not public_media_url(source):
            continue
        meta = info.get("extmetadata") or {}
        # Wikimedia's artist/credit fields may contain HTML. Preserve the
        # canonical source page instead of presenting that markup as trusted.
        license_name = _text((meta.get("LicenseShortName") or {}).get("value"), 100)
        if not license_name:
            continue
        duration = info.get("duration")
        duration = duration if type(duration) in (int, float) and math.isfinite(duration) and duration > 0 else None
        size = info.get("size")
        variants = []
        if kind == "video":
            if duration and duration > 600:
                continue
            if mime in {"video/mp4", "video/webm"} and type(size) is int and 0 < size <= 20*1024*1024:
                variants.append({"url": url, "mime": mime, "width": info.get("width"), "height": info.get("height"), "bytes": size})
            # Official whole-video renditions can fit even when the source is
            # hundreds of MB or an unsupported Ogg container. Do not cut it.
            for d in (page.get("videoinfo") or [{}])[0].get("derivatives", []):
                w, h, bitrate = d.get("width"), d.get("height"), d.get("bandwidth")
                if not isinstance(d.get("type"), str) or d["type"].split(";")[0] != "video/webm":
                    continue
                if not public_media_url(d.get("src")) or urlsplit(d["src"]).hostname != "upload.wikimedia.org":
                    continue
                if not duration or any(type(x) is not int or x <= 0 for x in (w, h, bitrate)) or max(w, h) > 4096:
                    continue
                estimate = math.ceil(bitrate * duration / 8)
                if estimate > 18*1024*1024:
                    continue
                variants.append({"url": d["src"], "mime": "video/webm", "width": w, "height": h,
                                 "estimated_bytes": estimate})
            if not variants:
                continue
            # Prefer an original when it fits; otherwise a useful rendition.
            if variants[0]["url"] != url:
                variants.sort(key=lambda v: abs(min(v["width"], v["height"])-720))
            url, mime = variants[0]["url"], variants[0]["mime"]
            size = variants[0].get("bytes")
        elif mime != "image/gif" or type(size) is not int or not 0 < size <= 20*1024*1024:
            continue
        description = _plain((meta.get("ImageDescription") or {}).get("value"))
        out.append({"provider": "commons", "title": _text(page.get("title")), "description": description,
                    "source_page": source, "media_url": url, "mime": mime,
                    "license": license_name, "rights_note": "Check source page and attribution before reuse.",
                    "creator": _plain((meta.get("Artist") or {}).get("value"), 150),
                    "bytes": size, "duration_seconds": duration, "variants": variants[:4]})
    return out


def _brave(payload):
    out = []
    for row in payload.get("results", []):
        url = row.get("url")
        if not public_media_url(url):
            continue
        video = row.get("video") or {}
        out.append({"provider": "brave", "title": _text(row.get("title")),
                    "source_page": url, "description": _text(row.get("description"), 500),
                    "duration_hint": _text(video.get("duration"), 60),
                    "rights_note": "Page link only; no media download or transcript verified."})
    return out


def _giphy(payload):
    out = []
    for row in payload.get("data", []):
        media = (row.get("images") or {}).get("fixed_width") or {}
        url, page = media.get("url"), row.get("url")
        if not public_media_url(url) or not public_media_url(page):
            continue
        out.append({"provider": "giphy", "title": _text(row.get("title")),
                    "media_url": url, "source_page": page, "mime": "image/gif",
                    "rights_note": "Powered by GIPHY; check source and applicable usage terms."})
    return out


def _pexels(payload):
    out=[]
    for row in payload.get("videos", []):
        page=row.get("url")
        duration=row.get("duration")
        if not public_media_url(page) or type(duration) not in (int,float) or not math.isfinite(duration) or not 0<duration<=600:
            continue
        variants=[]
        for v in row.get("video_files",[]):
            if v.get("file_type")!="video/mp4" or not public_media_url(v.get("link")):
                continue
            w,h=v.get("width"),v.get("height")
            if type(w) is not int or type(h) is not int or not 0<w<=4096 or not 0<h<=4096:
                continue
            size=v.get("file_size")
            if type(size) is int and size>20*1024*1024:
                continue
            variants.append({"url":v["link"],"width":w,"height":h,"bytes":size if type(size) is int else None})
        if not variants:
            continue
        # Prefer a useful 480–720p rendition instead of a 4K download.
        variants.sort(key=lambda v:(abs(min(v["width"],v["height"])-720),max(v["width"],v["height"])))
        user=row.get("user") or {}
        out.append({"provider":"pexels","source_page":page,"media_url":variants[0]["url"],
                    "mime":"video/mp4","duration_seconds":duration,"variants":variants[:4],
                    "creator":_text(user.get("name"),100),
                    "rights_note":"Pexels source; verify applicable license and attribution before redistribution."})
    return out


async def _peertube(client, payload, limit, transport):
    """Resolve only public, licensed, explicitly downloadable whole files.

    SepiaSearch is an index of independent instances. Treat every returned
    origin as untrusted, pin public DNS on detail reads, and recheck rights
    on the instance itself. Do not resolve HLS, torrents or restricted files.
    """
    async def resolve(row):
        if not isinstance(row, dict) or row.get("nsfw") is not False:
            return None
        page = row.get("url")
        licence = row.get("licence") or {}
        if not public_media_url(page) or type(licence.get("id")) is not int or licence["id"] not in PEERTUBE_LICENSES:
            return None
        origin = urlsplit(page)
        match = re.fullmatch(r"/videos/watch/([a-fA-F0-9-]{36})/?", origin.path)
        if not match:
            return None
        video_id = match.group(1)
        detail_url = f"https://{origin.netloc}/api/v1/videos/{video_id}"
        try:
            async with asyncio.timeout(4):
                target, headers, extensions = (await public_image_target(detail_url, allow_gif=True)
                    if transport is None else (detail_url, {}, {}))
                async with client.stream("GET", target, headers={**headers, "Accept": "application/json", "Accept-Encoding": "identity"}, extensions=extensions) as response:
                    response.raise_for_status()
                    raw = bytearray()
                    async for chunk in response.aiter_bytes():
                        if len(raw) + len(chunk) > 512*1024:
                            return None
                        raw.extend(chunk)
                detail = json.loads(raw)
        except (httpx.HTTPError, TimeoutError, ValueError, TypeError, BridgeError):
            return None
        if not isinstance(detail, dict):
            return None
        rights = detail.get("licence") or {}
        duration = detail.get("duration")
        if (detail.get("uuid") != video_id or detail.get("nsfw") is not False
            or (detail.get("privacy") or {}).get("id") != 1 or detail.get("downloadEnabled") is not True
            or type(rights.get("id")) is not int or rights.get("id") not in PEERTUBE_LICENSES or rights.get("id") != licence.get("id")
            or type(duration) not in (int, float) or not math.isfinite(duration) or not 0 < duration <= 600):
            return None
        variants = []
        for item in detail.get("files", []):
            url = item.get("fileDownloadUrl")
            w, h, size = item.get("width"), item.get("height"), item.get("size")
            if (item.get("hasVideo") is False or not public_media_url(url)
                or urlsplit(url).hostname != origin.hostname
                or not urlsplit(url).path.lower().endswith(".mp4")
                or any(type(x) is not int or x <= 0 for x in (w, h, size))
                or max(w,h) > 4096 or size > 20*1024*1024):
                continue
            variants.append({"url":url,"width":w,"height":h,"bytes":size,"mime":"video/mp4"})
        if not variants:
            return None
        variants.sort(key=lambda v:(v["bytes"] > 10*1024*1024, abs(min(v["width"],v["height"])-720)))
        selected = variants[0]
        account = detail.get("account") or {}
        return {"provider":"peertube", "title":_text(detail.get("name")),
                "description":_text(detail.get("description"),500), "source_page":page,
                "media_url":selected["url"], "mime":"video/mp4", "bytes":selected["bytes"],
                "duration_seconds":duration, "variants":variants[:4],
                "license":_text(rights.get("label"),100), "creator":_text(account.get("displayName"),100),
                "rights_note":"Credit the creator and source, retain licence and indicate modifications; check the source attribution."}

    rows = payload.get("data", [])
    if not isinstance(rows, list):
        return []
    results = await asyncio.gather(*(resolve(row) for row in rows[:min(limit, 4)]), return_exceptions=True)
    return [r for r in results if isinstance(r, dict)]


def _duration_hint(row):
    value=row.get("duration_seconds",row.get("duration_hint"))
    if type(value) in (int,float) and math.isfinite(value) and value>0:
        return value
    if isinstance(value,str):
        parts=value.split(":")
        if 2<=len(parts)<=3 and all(p.isdigit() for p in parts):
            seconds=0
            for p in parts:
                seconds=seconds*60+int(p)
            return seconds or None
    return None


def _rank_band(row):
    duration=_duration_hint(row)
    # Only a soft preference; unknown duration isn't a rejection. Search rank
    # remains stable within bands; Dot still decides relevance from pixels.
    if duration is None or 10<=duration<=90:
        return 0
    if duration<=180:
        return 1
    return 2


async def search_media(query: str, kind: str, limit: int = 8, *, transport=None,
                       brave_key=None, giphy_key=None, pexels_key=None, peertube_enabled=True) -> dict:
    query = query.strip()
    if kind not in ("gif", "video") or not query or len(query) > 300 or any(ord(c) < 32 for c in query) or not 1 <= limit <= 12:
        return {"status": "invalid_query", "candidates": [], "attempts": []}
    brave_key = os.getenv("BRAVE_SEARCH_API_KEY", "") if brave_key is None else brave_key
    giphy_key = os.getenv("GIPHY_API_KEY", "") if giphy_key is None else giphy_key
    pexels_key = os.getenv("PEXELS_API_KEY", "") if pexels_key is None else pexels_key
    terms = re.findall(r"[^\W_]+", query.casefold(), flags=re.UNICODE)
    commons_query = " AND ".join(terms)
    if not commons_query:
        return {"status": "invalid_query", "candidates": [], "attempts": []}
    commons_filter = 'filemime:"image/gif"' if kind == "gif" else "filetype:video"
    commons_params = {"action": "query", "generator": "search", "gsrsearch": commons_query + " " + commons_filter,
                      "gsrnamespace": 6, "gsrlimit": limit, "prop": "imageinfo",
                      "iiprop": "url|mime|size|extmetadata", "format": "json", "formatversion": 2}
    if kind == "video":
        commons_params.update(prop="imageinfo|videoinfo", viprop="derivatives")
    sources = [("commons", "https://commons.wikimedia.org/w/api.php", commons_params,
                {}, lambda payload: _commons(payload, kind))]
    if kind == "video" and peertube_enabled:
        sources.insert(0, ("peertube", "https://sepiasearch.org/api/v1/search/videos",
                           {"search":query,"count":limit,"nsfw":"false","durationMax":600,
                            "licenceOneOf":[1,2]}, {}, None))
    if kind == "video" and brave_key:
        sources.insert(0, ("brave", "https://api.search.brave.com/res/v1/videos/search",
                           {"q": query, "count": limit, "safesearch": "strict"},
                           {"X-Subscription-Token": brave_key}, _brave))
    if kind == "video" and pexels_key:
        sources.insert(0, ("pexels","https://api.pexels.com/v1/videos/search",
                          {"query":query,"per_page":limit},{"Authorization":pexels_key},_pexels))
    if kind == "gif" and giphy_key:
        sources.insert(0, ("giphy", "https://api.giphy.com/v1/gifs/search",
                           {"q": query, "limit": limit, "api_key": giphy_key, "rating": "g"},
                           {}, _giphy))
    async with httpx.AsyncClient(transport=transport, timeout=6, follow_redirects=False,
                                 trust_env=False, headers={"User-Agent": MEDIA_USER_AGENT}) as client:
        async def fetch(spec):
            provider, url, params, headers, parse = spec
            try:
                async with asyncio.timeout(7):
                    r = await client.get(url, params=params, headers=headers)
                    r.raise_for_status()
                    rows = (await _peertube(client,r.json(),limit,transport)
                            if provider == "peertube" else parse(r.json()))
                    return {"provider": provider, "status": "ok", "count": len(rows)}, rows
            except httpx.HTTPStatusError as exc:
                return {"provider": provider, "status": "unavailable", "http_status": exc.response.status_code}, []
            except (httpx.HTTPError, TimeoutError, ValueError, TypeError, AttributeError, KeyError):
                return {"provider": provider, "status": "unavailable"}, []
        found = await asyncio.gather(*(fetch(spec) for spec in sources))
    # Interleave sources without changing rank within each source.
    seen, candidates = set(), []
    for i in range(limit):
        for _, rows in found:
            if i >= len(rows):
                continue
            row = rows[i]
            key = row.get("media_url", row["source_page"])
            if key not in seen:
                candidates.append({**row, "provider_rank": i+1})
                seen.add(key)
    if kind=="video":
        # Relevance order from each provider dominates duration. A shorter
        # fourth result must not displace a more relevant first result.
        candidates.sort(key=lambda row: (row["provider_rank"], _rank_band(row)))
    # Keep a slot for a direct candidate when both page-only and direct
    # results exist. Never turn a page into a download URL.
    chosen=candidates[:limit]
    if kind=="video" and not any("media_url" in r for r in chosen):
        direct=next((r for r in candidates if "media_url" in r),None)
        if direct is not None:
            chosen[-1:]=[direct]
    return {"status": "ok" if chosen else "empty_or_unavailable",
            "candidates": chosen, "attempts": [attempt for attempt, _ in found]}
