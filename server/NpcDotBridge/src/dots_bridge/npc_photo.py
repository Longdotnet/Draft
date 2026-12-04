"""Read a photo from the original authorized Zalo message, not an arbitrary URL."""
import asyncio
import ipaddress
import logging
import re
import socket
from urllib.parse import urljoin, urlsplit

import httpx

from .errors import BridgeError

MAX_PHOTO_BYTES = 20 * 1024 * 1024
MAX_CANDIDATE_BYTES = 4 * 1024 * 1024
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
    if not isinstance(value, str) or len(value) > 1500 or re.search(r"[\s()\\\x00-\x1f\x7f]", value):
        return False
    try:
        url = urlsplit(value)
        host = (url.hostname or "").encode("idna").decode("ascii")
        if not re.fullmatch(r"(?:[a-zA-Z0-9-]+\.)+[a-zA-Z][a-zA-Z0-9-]*", host):
            return False
        return bool(url.scheme == "https" and url.username is None and url.password is None
                    and url.port in (None, 443) and not url.fragment
                    and not valid_photo_url(value)
                    and (allow_gif or host not in NPC_GIF_HOSTS))
    except (ValueError, UnicodeError):
        return False


async def read_photo(url: str, *, transport=None) -> tuple[bytes, str]:
    if not valid_photo_url(url):
        raise BridgeError("invalid_photo", "Unsupported Zalo photo origin.", 422)
    return await _read_image(url, transport=transport, max_bytes=MAX_PHOTO_BYTES)


async def read_candidate_photo(url: str, *, transport=None) -> tuple[bytes, str]:
    """Read public static images, with DNS pinning on every redirect."""
    if not valid_public_image_url(url):
        raise BridgeError("invalid_image", "Invalid public image URL for preview.", 422)
    return await _read_image(url, transport=transport, max_bytes=MAX_CANDIDATE_BYTES, public=True)


async def public_image_target(url: str, *, allow_gif: bool = False) -> tuple[httpx.URL, dict, dict]:
    if not valid_public_image_url(url, allow_gif=allow_gif):
        raise BridgeError("invalid_image", "Invalid public image URL.", 422)
    original = httpx.URL(url)
    host = original.raw_host.decode("ascii")
    try:
        answers = await asyncio.get_running_loop().getaddrinfo(host, 443, type=socket.SOCK_STREAM)
        ips = list(dict.fromkeys(item[4][0] for item in answers))
        if not ips or any(not is_public_image_address(ip) for ip in ips):
            raise ValueError("nonpublic address")
    except (OSError, ValueError):
        raise BridgeError("invalid_image", "Image host must resolve only to public addresses.", 422) from None
    return original.copy_with(host=ips[0]), {"Host": original.netloc.decode("ascii")}, {"sni_hostname": host}


def is_public_image_address(value: str) -> bool:
    ip = ipaddress.ip_address(value)
    if not ip.is_global or ip.is_multicast or ip.is_reserved:
        return False
    if ip.version == 6:
        return ip in ipaddress.ip_network("2000::/3") and not any(ip in ipaddress.ip_network(net)
            for net in ("2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20"))
    return not any(ip in ipaddress.ip_network(net) for net in ("192.0.0.0/24", "192.88.99.0/24"))


async def _read_image(url: str, *, transport=None, max_bytes: int, public: bool = False) -> tuple[bytes, str]:
    size_label = f"{max_bytes // (1024 * 1024)} MiB"
    try:
        async with asyncio.timeout(35):
            async with httpx.AsyncClient(transport=transport, timeout=20, follow_redirects=False, trust_env=False,
                                         limits=httpx.Limits(max_keepalive_connections=0)) as client:
                for hop in range(4):
                    if public and not valid_public_image_url(url):
                        raise BridgeError("invalid_image", "Invalid public image redirect.", 422)
                    target, headers, extensions = (await public_image_target(url)
                        if public and transport is None else (url, {}, {}))
                    async with client.stream("GET", target, headers={**headers, "Accept": "image/png,image/jpeg,image/webp"}, extensions=extensions) as response:
                        if public and response.status_code in (301, 302, 303, 307, 308) and hop < 3 and response.headers.get("location"):
                            url = urljoin(url, response.headers["location"])
                            continue
                        data, mime = await _read_response(response, max_bytes, size_label)
                        break
    except (httpx.HTTPError, TimeoutError):
        raise BridgeError("photo_unavailable", "Could not download the photo.", 422) from None
    actual_mime = detect_photo_mime(data)
    if actual_mime is None or (mime in PHOTO_MIME_ALIASES and PHOTO_MIME_ALIASES[mime] != actual_mime):
        logger.warning("NPC photo rejected reason=signature_mismatch bytes=%d", len(data))
        raise BridgeError("invalid_photo", "Photo content does not match the declared format.", 422)
    logger.info("NPC photo read mime=%s generic_header=%s bytes=%d",
                actual_mime, mime in GENERIC_BINARY_TYPES, len(data))
    return bytes(data), actual_mime


async def _read_response(response: httpx.Response, max_bytes: int, size_label: str) -> tuple[bytearray, str]:
    if response.status_code != 200:
        raise BridgeError("photo_unavailable", "The photo is unavailable or expired.", 422)
    mime = response.headers.get("content-type", "").split(";")[0].strip().lower()
    length = response.headers.get("content-length", "")
    if length.isdigit() and int(length) > max_bytes:
        raise BridgeError("invalid_photo", f"Photo exceeds {size_label} (CDN Content-Length).", 422)
    if mime not in PHOTO_MIME_ALIASES and mime not in GENERIC_BINARY_TYPES:
        raise BridgeError("invalid_photo", "CDN returned an unsupported photo content type.", 422)
    data = bytearray()
    async for chunk in response.aiter_bytes():
        if len(data) + len(chunk) > max_bytes:
            raise BridgeError("invalid_photo", f"Photo exceeds {size_label}.", 422)
        data.extend(chunk)
    return data, mime
