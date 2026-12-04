import base64

import httpx
import pytest

from dots_bridge.errors import BridgeError
from dots_bridge.npc_photo import MAX_PHOTO_BYTES, MAX_CANDIDATE_BYTES, read_photo, read_candidate_photo


URL = "https://photo.talk.zdn.vn/example.png?token=test"
PNG = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a1X0AAAAASUVORK5CYII=")


@pytest.mark.asyncio
async def test_zalo_photo_download_retains_bytes_and_rejects_redirects_and_bad_mime():
    calls = []
    def handler(request):
        calls.append(str(request.url))
        return httpx.Response(200, content=PNG, headers={"Content-Type": "image/png"})
    assert await read_photo(URL, transport=httpx.MockTransport(handler)) == (PNG, "image/png")
    for bad in ("https://127.0.0.1/x", "https://photo.talk.zdn.vn.evil.test/x", "https://name@photo.talk.zdn.vn/x", "https://photo.talk.zdn.vn:444/x"):
        with pytest.raises(BridgeError):
            await read_photo(bad, transport=httpx.MockTransport(handler))
    assert calls == [URL]
    for response in (httpx.Response(302, headers={"Location": "https://127.0.0.1/x"}),
                     httpx.Response(200, content=b"not an image", headers={"Content-Type": "image/png"}),
                     httpx.Response(200, content=PNG, headers={"Content-Type": "text/html"}),
                     httpx.Response(200, content=PNG, headers={"Content-Type": "image/png", "Content-Length": str(MAX_PHOTO_BYTES+1)})):
        with pytest.raises(BridgeError):
            await read_photo(URL, transport=httpx.MockTransport(lambda _: response))


@pytest.mark.asyncio
async def test_photo_download_twenty_mib_boundary():
    assert MAX_PHOTO_BYTES == 20 * 1024 * 1024
    for size in (6 * 1024 * 1024, MAX_PHOTO_BYTES):
        data = PNG + bytes(size-len(PNG))
        assert await read_photo(URL, transport=httpx.MockTransport(
            lambda _: httpx.Response(200, content=data, headers={"Content-Type": "image/png"}))) == (data, "image/png")
    class OverLimit(httpx.AsyncByteStream):
        async def __aiter__(self):
            yield PNG
            yield bytes(MAX_PHOTO_BYTES)
    with pytest.raises(BridgeError, match="20 MiB"):
        await read_photo(URL, transport=httpx.MockTransport(lambda _: httpx.Response(
            200, stream=OverLimit(), headers={"Content-Type": "image/png"})))


@pytest.mark.asyncio
@pytest.mark.parametrize("header", ["application/octet-stream", "binary/octet-stream", "", "image/x-png"])
async def test_cdn_binary_or_alias_header_uses_verified_photo_signature(header):
    headers = {"Content-Type": header} if header else {}
    response = httpx.Response(200, content=PNG, headers=headers)
    assert await read_photo(URL, transport=httpx.MockTransport(lambda _: response)) == (PNG, "image/png")


@pytest.mark.asyncio
@pytest.mark.parametrize("header,body", [
    ("application/octet-stream", b"<html>not an image</html>"),
    ("image/jpeg", PNG),
    ("text/html", PNG),
    ("application/json", PNG),
])
async def test_binary_compatibility_does_not_bypass_format_checks(header, body):
    with pytest.raises(BridgeError):
        await read_photo(URL, transport=httpx.MockTransport(
            lambda _: httpx.Response(200, content=body, headers={"Content-Type": header})))


@pytest.mark.asyncio
@pytest.mark.parametrize("header", ["image/jpg", "image/pjpeg", "application/octet-stream"])
async def test_jpeg_alias_returns_canonical_mime(header):
    jpeg = b"\xff\xd8\xff\xe0test\xff\xd9"
    assert await read_photo(URL, transport=httpx.MockTransport(
        lambda _: httpx.Response(200, content=jpeg, headers={"Content-Type": header}))) == (jpeg, "image/jpeg")


@pytest.mark.asyncio
async def test_public_candidate_preview_returns_actual_pixels_with_bounded_origin_and_no_redirect():
    url = "https://upload.wikimedia.org/wikipedia/commons/example.png"
    seen=[]
    def handler(request):
        seen.append(str(request.url))
        return httpx.Response(200,content=PNG,headers={"Content-Type":"image/png"})
    assert await read_candidate_photo(url,transport=httpx.MockTransport(handler)) == (PNG,"image/png")
    for bad in ("https://127.0.0.1/a.png","https://localhost/a.png",
                "https://user@upload.wikimedia.org/a.png",
                "https://upload.wikimedia.org:444/a.png",URL):
        with pytest.raises(BridgeError):
            await read_candidate_photo(bad,transport=httpx.MockTransport(handler))
    assert seen == [url]
    for response in (httpx.Response(302,headers={"Location":"https://127.0.0.1/a.png"}),
        httpx.Response(200,content=PNG,headers={"Content-Type":"text/html"}),
        httpx.Response(200,content=PNG,headers={"Content-Length":str(MAX_CANDIDATE_BYTES+1)})):
        with pytest.raises(BridgeError):
            await read_candidate_photo(url,transport=httpx.MockTransport(lambda _:response))


@pytest.mark.asyncio
async def test_public_image_dns_pin_and_reject_mixed_addresses(monkeypatch):
    import asyncio
    from dots_bridge.npc_photo import public_image_target
    loop = asyncio.get_running_loop()
    async def resolve(host, port, **kwargs):
        assert host == "i.pinimg.com" and port == 443
        return [(2, 1, 6, "", ("8.8.8.8",443))]
    monkeypatch.setattr(loop,"getaddrinfo",resolve)
    target, headers, ext = await public_image_target("https://i.pinimg.com/a.jpg")
    assert str(target)=="https://8.8.8.8/a.jpg"
    assert headers=={"Host":"i.pinimg.com"} and ext=={"sni_hostname":"i.pinimg.com"}
    async def mixed(*args, **kwargs):
        return [(2,1,6,"",("8.8.8.8",443)),(2,1,6,"",("127.0.0.1",443))]
    monkeypatch.setattr(loop,"getaddrinfo",mixed)
    with pytest.raises(BridgeError,match="public addresses"):
        await public_image_target("https://i.pinimg.com/a.jpg")


@pytest.mark.asyncio
async def test_public_redirect_and_new_image_origin():
    seen=[]
    def handler(request):
        seen.append(str(request.url))
        if len(seen)==1:
            return httpx.Response(302,headers={"Location":"https://i.pinimg.com/a.png"})
        return httpx.Response(200,content=PNG,headers={"Content-Type":"image/png"})
    assert await read_candidate_photo("https://kenh14cdn.com/a.png",transport=httpx.MockTransport(handler))==(PNG,"image/png")
    assert seen==["https://kenh14cdn.com/a.png","https://i.pinimg.com/a.png"]
