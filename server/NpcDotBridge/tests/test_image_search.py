import httpx
import pytest

from dots_bridge.image_search import search_public_images, inspect_search_previews
from dots_bridge.errors import BridgeError


@pytest.mark.asyncio
async def test_brave_search_preserves_source_diversity_and_query():
    def handler(request):
        assert request.url.host == "api.search.brave.com"
        assert request.url.params["q"] == "adult woman casual street portrait"
        assert request.url.params["safesearch"] == "strict"
        assert request.headers["X-Subscription-Token"] == "test-key"
        def row(host, path):
            return {"title":"portrait", "url":f"https://{host}/article", "properties":{"url":f"https://{host}/{path}"}}
        return httpx.Response(200,json={"results":[row("images.unsplash.com","a.jpg"),row("images.unsplash.com","b.jpg"),
            row("i.pinimg.com","a.jpg"),row("kenh14cdn.com","a.jpg"),row("i.pinimg.com","a.jpg"),row("127.0.0.1","a.jpg")]})
    result=await search_public_images("adult woman casual street portrait",3,brave_key="test-key",transport=httpx.MockTransport(handler))
    assert result["status"]=="ok"
    assert [r["domain"] for r in result["candidates"]]==["images.unsplash.com","i.pinimg.com","kenh14cdn.com"]


@pytest.mark.asyncio
async def test_provider_error_falls_back_to_openverse_without_leaking_key():
    hosts=[]
    def handler(request):
        hosts.append(request.url.host)
        if request.url.host=="api.search.brave.com":
            return httpx.Response(429)
        assert "X-Subscription-Token" not in request.headers
        assert request.url.params["mature"]=="false"
        return httpx.Response(200,json={"results":[{"title":"volleyball","url":"https://live.staticflickr.com/a.jpg",
            "foreign_landing_url":"https://www.flickr.com/example","license":"by","creator":"Photographer"},
            {"url":"https://example.com/mature.jpg","mature":True}]})
    result=await search_public_images("volleyball",brave_key="test-key",transport=httpx.MockTransport(handler))
    assert hosts==["api.search.brave.com","api.openverse.org","api.openverse.org"]
    assert len(result["candidates"])==1 and result["candidates"][0]["license"]=="by"
    assert result["attempts"][0]["status"]=="unavailable"


@pytest.mark.asyncio
async def test_no_key_and_unavailable_provider_have_explicit_result():
    result=await search_public_images("cat",brave_key="",transport=httpx.MockTransport(lambda req:httpx.Response(503)))
    assert result=={"status":"empty_or_unavailable","candidates":[],"attempts":[{"provider":"openverse","status":"unavailable"}]}


@pytest.mark.asyncio
async def test_batch_previews_use_verified_url_and_recover_from_broken_thumbnail():
    candidates=[{"image_url":"https://a.example/one.jpg","preview_url":"https://proxy.example/one.jpg"},
                {"image_url":"https://b.example/two.jpg","preview_url":"https://proxy.example/two.jpg"},
                {"image_url":"https://c.example/three.jpg"}]
    async def inspect(url):
        if url.endswith("two.jpg") and "proxy" in url or url.endswith("three.jpg"):
            raise BridgeError("photo_unavailable","not found",422)
        return b"image", "image/jpeg"
    previews=await inspect_search_previews(candidates,inspect)
    assert [(p["candidate_index"],p["verified_image_url"]) for p in previews]==[(0,"https://proxy.example/one.jpg"),(1,"https://b.example/two.jpg")]


@pytest.mark.asyncio
async def test_openverse_complementary_query_keeps_both_sources():
    def handler(request):
        host="upload.wikimedia.org" if request.url.params.get("excluded_source")=="flickr" else "live.staticflickr.com"
        return httpx.Response(200,json={"results":[{"url":f"https://{host}/a.jpg","title":"volleyball"}]})
    result=await search_public_images("volleyball",brave_key="",transport=httpx.MockTransport(handler))
    assert [r["domain"] for r in result["candidates"]]==["live.staticflickr.com","upload.wikimedia.org"]
