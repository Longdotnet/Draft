"""Read a photo from the original authorized Zalo message, not an arbitrary URL."""
import asyncio
import logging
import re
from urllib.parse import urlsplit

import httpx

from .errors import BridgeError

MAX_PHOTO_BYTES = 20 * 1024 * 1024
MAX_CANDIDATE_BYTES = 4 * 1024 * 1024
NPC_IMAGE_HOSTS = {"upload.wikimedia.org", "images.unsplash.com", "i.imgur.com", "raw.githubusercontent.com", "cdn.openai.com", "images.ctfassets.net"}
NPC_GIF_HOSTS = {"media.giphy.com", "media0.giphy.com", "media1.giphy.com", "media2.giphy.com", "media3.giphy.com", "media4.giphy.com", "media.tenor.com"}
logger = logging.getLogger(__name__)
PHOTO_MIME_ALIASES = {
    "image/png": "image/png",
    "image/x-png": "image/png",
    "image/jpeg": "image/jpeg",
    "image/jpg": "image/jpeg",
    "image/pjpeg": "image/jpeg",
    "image/webp": "image/webp",
}
GENERIC_BINARY_TYPES = {"", "application/octet-stream", "binary/octet-stream"}


def detect_photo_mime(data: bytes | bytearray) -> str | None:
    if data.startswith(b"\x89PNG\r\n\x1a\n"):
        return "image/png"
    if data.startswith(b"\xff\xd8\xff"):
        return "image/jpeg"
    if data[:4] == b"RIFF" and data[8:12] == b"WEBP":
        return "image/webp"
    return None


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


def valid_public_image_url(value: object, *, allow_gif: bool = False) -> bool:
    if not isinstance(value, str) or len(value) > 1500 or re.search(r"[\s()\\]", value):
        return False
    try:
        url = urlsplit(value)
        return bool(url.scheme == "https" and not url.username and not url.password
                    and url.port in (None, 443)
                    and (url.hostname in NPC_IMAGE_HOSTS or allow_gif and url.hostname in NPC_GIF_HOSTS)
                    and (url.hostname != "images.ctfassets.net" or url.path.startswith("/kftzwdyauwt9/")))
    except ValueError:
        return False


async def read_photo(url: str, *, transport=None) -> tuple[bytes, str]:
    if not valid_photo_url(url):
        raise BridgeError("invalid_photo", "Unsupported Zalo photo origin.", 422)
    return await _read_image(url, transport=transport, max_bytes=MAX_PHOTO_BYTES)


async def read_candidate_photo(url: str, *, transport=None) -> tuple[bytes, str]:
    """Read only approved public static-image origins; no arbitrary sites or redirects."""
    if not valid_public_image_url(url):
        raise BridgeError("invalid_image", "Unsupported public image origin for preview.", 422)
    return await _read_image(url, transport=transport, max_bytes=MAX_CANDIDATE_BYTES)


async def _read_image(url: str, *, transport=None, max_bytes: int) -> tuple[bytes, str]:
    size_label = f"{max_bytes // (1024 * 1024)} MiB"
    try:
        async with asyncio.timeout(35):
            async with httpx.AsyncClient(transport=transport, timeout=20, follow_redirects=False, trust_env=False) as client:
                async with client.stream("GET", url, headers={"Accept": "image/png,image/jpeg,image/webp"}) as response:
                    if response.status_code != 200:
                        raise BridgeError("photo_unavailable", "The photo is unavailable or expired.", 422)
                    mime = response.headers.get("content-type", "").split(";")[0].strip().lower()
                    length = response.headers.get("content-length", "")
                    if length.isdigit() and int(length) > max_bytes:
                        logger.warning("NPC photo rejected reason=content_length_over_limit")
                        raise BridgeError("invalid_photo", f"Photo exceeds {size_label} (CDN Content-Length).", 422)
                    if mime not in PHOTO_MIME_ALIASES and mime not in GENERIC_BINARY_TYPES:
                        logger.warning("NPC photo rejected reason=unsupported_content_type mime=%s",
                                       mime if re.fullmatch(r"[a-z0-9.+-]{1,40}/[a-z0-9.+-]{1,60}", mime)
                                       else "unrecognized")
                        raise BridgeError("invalid_photo", "CDN returned an unsupported photo content type.", 422)
                    data = bytearray()
                    async for chunk in response.aiter_bytes():
                        if len(data) + len(chunk) > max_bytes:
                            raise BridgeError("invalid_photo", f"Photo exceeds {size_label}.", 422)
                        data.extend(chunk)
    except (httpx.HTTPError, TimeoutError):
        raise BridgeError("photo_unavailable", "Could not download the photo.", 422) from None
    actual_mime = detect_photo_mime(data)
    if actual_mime is None or (mime in PHOTO_MIME_ALIASES and PHOTO_MIME_ALIASES[mime] != actual_mime):
        logger.warning("NPC photo rejected reason=signature_mismatch bytes=%d", len(data))
        raise BridgeError("invalid_photo", "Photo content does not match the declared format.", 422)
    logger.info("NPC photo read mime=%s generic_header=%s bytes=%d",
                actual_mime, mime in GENERIC_BINARY_TYPES, len(data))
    return bytes(data), actual_mime
