import base64

import httpx
import pytest

from dots_bridge.errors import BridgeError
from dots_bridge.npc_photo import read_photo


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
                     httpx.Response(200, content=PNG, headers={"Content-Type": "image/png", "Content-Length": "5242881"})):
        with pytest.raises(BridgeError):
            await read_photo(URL, transport=httpx.MockTransport(lambda _: response))
