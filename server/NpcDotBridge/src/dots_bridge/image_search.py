"""Public image discovery. Search metadata is untrusted until pixels are inspected."""
import asyncio
import os
from urllib.parse import urlsplit

import httpx

from .npc_photo import valid_public_image_url


def _candidates(rows: list, provider: str, limit: int) -> list[dict]:
    result = []
    seen = set()
    for row in rows:
        if not isinstance(row, dict):
            continue
        if provider == "brave":
            props = row.get("properties") or {}
            thumb = row.get("thumbnail") or {}
            if not isinstance(props, dict) or not isinstance(thumb, dict):
                continue
            source, preview, page = props.get("url"), thumb.get("src"), row.get("url")
        else:
            if row.get("mature") is True:
                continue
            source, preview, page = row.get("url"), row.get("thumbnail"), row.get("foreign_landing_url")
        if not valid_public_image_url(source) or source in seen:
            continue
        seen.add(source)
        candidate = {"image_url": source, "domain": urlsplit(source).hostname,
                     "title": str(row.get("title") or "")[:250], "provider": provider}
        if valid_public_image_url(preview):
            candidate["preview_url"] = preview
        if isinstance(page, str) and page.startswith("https://") and len(page) <= 1500:
            candidate["source_page"] = page
        if provider == "openverse":
            for key in ("license", "creator", "attribution"):
                if isinstance(row.get(key), str):
                    candidate[key] = row[key][:500]
        result.append(candidate)
    # Keep search-engine relevance, but give different domains a chance before repeats.
    distinct, repeats, domains = [], [], set()
    for candidate in result:
        domain = candidate["domain"]
        (repeats if domain in domains else distinct).append(candidate)
        domains.add(domain)
    return (distinct + repeats)[:limit]


async def search_public_images(query: str, limit: int = 8, *, transport=None,
                               brave_key: str | None = None) -> dict:
    query = query.strip()
    if not query or len(query) > 300 or any(ord(c) < 32 for c in query) or not 1 <= limit <= 12:
        return {"status": "invalid_query", "candidates": []}
    key = brave_key if brave_key is not None else os.environ.get("BRAVE_SEARCH_API_KEY", "")
    attempts = []
    async with httpx.AsyncClient(transport=transport, timeout=6, trust_env=False, follow_redirects=False,
                                 headers={"User-Agent": "NPC-ImageSearch/1.0"}) as client:
        for provider in (["brave", "openverse"] if key else ["openverse"]):
            try:
                async with asyncio.timeout(7):
                    if provider == "brave":
                        url = "https://api.search.brave.com/res/v1/images/search"
                        params = {"q": query, "count": max(20, limit), "safesearch": "strict"}
                        headers = {"X-Subscription-Token": key}
                    else:
                        url = "https://api.openverse.org/v1/images/"
                        params = {"q": query, "page_size": max(20, limit), "mature": "false"}
                        headers = {}
                    async def fetch_rows(search_params):
                        response = await client.get(url, params=search_params, headers=headers)
                        response.raise_for_status()
                        rows = response.json().get("results", [])
                        if not isinstance(rows, list):
                            raise ValueError("invalid results")
                        return rows

                    if provider == "openverse":
                        # The ordinary query can be dominated by Flickr. A complementary
                        # query keeps Flickr available while discovering other archives.
                        primary, alternate = await asyncio.gather(asyncio.wait_for(fetch_rows(params),timeout=5.5),
                            asyncio.wait_for(fetch_rows({**params,"excluded_source":"flickr"}),timeout=3),return_exceptions=True)
                        if isinstance(primary, BaseException) and isinstance(alternate, BaseException):
                            raise ValueError("image sources unavailable")
                        rows = ([] if isinstance(primary, BaseException) else primary) + ([] if isinstance(alternate, BaseException) else alternate)
                    else:
                        rows = await fetch_rows(params)
                    candidates = _candidates(rows, provider, limit)
                    attempts.append({"provider": provider, "status": "ok", "count": len(candidates)})
                    if candidates:
                        return {"status": "ok", "candidates": candidates, "attempts": attempts}
            except (httpx.HTTPError, TimeoutError, ValueError, AttributeError):
                attempts.append({"provider": provider, "status": "unavailable"})
    return {"status": "empty_or_unavailable", "candidates": [], "attempts": attempts}


async def inspect_search_previews(candidates: list[dict], inspect, count: int = 3) -> list[dict]:
    """Return actual pixels for the top candidates in parallel, with exact send URLs.

    Provider thumbnails can be sent if the user does not require full resolution.
    Limit tool payload size and do not silently substitute a different picture.
    """
    async def one(index, candidate):
        urls = dict.fromkeys(u for u in (candidate.get("preview_url"), candidate.get("image_url"))
                             if valid_public_image_url(u))
        for url in urls:
            try:
                data, mime = await asyncio.wait_for(inspect(url), timeout=5)
                if len(data) <= 512 * 1024:
                    return {"candidate_index": index, "verified_image_url": url,
                            "content_type": mime, "bytes": len(data), "data": data}
            except (TimeoutError, BridgeError):
                continue
        return None

    from .errors import BridgeError
    results = await asyncio.gather(*(one(i, candidate) for i, candidate in enumerate(candidates[:count])))
    return [row for row in results if row is not None]
