"""Read a photo from the original authorized Zalo message, not an arbitrary URL."""
import asyncio
import re
from urllib.parse import urlsplit

import httpx

from .errors import BridgeError

MAX_PHOTO_BYTES = 20 * 1024 * 1024


def valid_photo_url(value: object) -> bool:
    if not isinstance(value, str) or len(value) > 4096 or re.search(r"[\s\\]", value):
        return False
    try:
        url = urlsplit(value)
        return bool(url.scheme == "https" and not url.username and not url.password
                    and url.port in (None, 443) and re.fullmatch(
                        r"photo[-a-z0-9]*\.(?:talk\.)?(?:zdn\.vn|zadn\.vn)", url.hostname or ""))
    except ValueError:
        return False


async def read_photo(url: str, *, transport=None) -> tuple[bytes, str]:
    if not valid_photo_url(url):
        raise BridgeError("invalid_photo", "Unsupported Zalo photo origin.", 422)
    try:
        async with asyncio.timeout(35):
            async with httpx.AsyncClient(transport=transport, timeout=20, follow_redirects=False, trust_env=False) as client:
                async with client.stream("GET", url, headers={"Accept": "image/png,image/jpeg,image/webp"}) as response:
                    if response.status_code != 200:
                        raise BridgeError("photo_unavailable", "The Zalo photo is unavailable or expired.", 422)
                    mime = response.headers.get("content-type", "").split(";")[0].strip().lower()
                    length = response.headers.get("content-length", "")
                    if mime not in {"image/png", "image/jpeg", "image/webp"} or (length.isdigit() and int(length) > MAX_PHOTO_BYTES):
                        raise BridgeError("invalid_photo", "Photo format or size is not supported (maximum 20 MiB).", 422)
                    data = bytearray()
                    async for chunk in response.aiter_bytes():
                        if len(data) + len(chunk) > MAX_PHOTO_BYTES:
                            raise BridgeError("invalid_photo", "Photo exceeds 20 MiB.", 422)
                        data.extend(chunk)
    except (httpx.HTTPError, TimeoutError):
        raise BridgeError("photo_unavailable", "Could not download the Zalo photo.", 422) from None
    valid = ((mime == "image/png" and data.startswith(b"\x89PNG\r\n\x1a\n")) or
             (mime == "image/jpeg" and data.startswith(b"\xff\xd8\xff")) or
             (mime == "image/webp" and data[:4] == b"RIFF" and data[8:12] == b"WEBP"))
    if not valid:
        raise BridgeError("invalid_photo", "Photo content does not match the declared format.", 422)
    return bytes(data), mime
