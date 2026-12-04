import asyncio
import base64
import os
import shutil
from pathlib import Path

import httpx
import pytest

from dots_bridge.errors import BridgeError
from dots_bridge.media_discovery import search_media, public_media_url
from dots_bridge.media_processing import fetch_media, inspect_bytes, prepare_clip, VIDEO_BUDGET


@pytest.mark.asyncio
async def test_discovery_real_contracts_and_duration_preference():
    def handler(r):
        if r.url.host=="api.pexels.com":
            assert r.url.path=="/v1/videos/search"
            assert r.headers["Authorization"]=="pexels-test"
            def video(n,d):
                return {"url":f"https://www.pexels.com/video/{n}/","duration":d,"user":{"name":"Creator"},
                    "video_files":[{"file_type":"video/mp4","width":1080,"height":1920,"link":f"https://videos.pexels.com/{n}-hd.mp4"},
                                   {"file_type":"video/mp4","width":720,"height":1280,"link":f"https://videos.pexels.com/{n}.mp4"}]}
            return httpx.Response(200,json={"videos":[video(1,90),video(2,180),video(3,500)]})
        if r.url.host=="api.search.brave.com":
            assert r.headers["X-Subscription-Token"]=="brave-test"
            assert r.headers.get("Authorization") is None
            return httpx.Response(200,json={"results":[{"title":"Spike","url":"https://www.youtube.com/shorts/example","video":{"duration":"01:30"}}]})
        assert r.headers.get("Authorization") is None and "X-Subscription-Token" not in r.headers
        return httpx.Response(503)
    result=await search_media("volleyball spike","video",4,transport=httpx.MockTransport(handler),
                              pexels_key="pexels-test",brave_key="brave-test",giphy_key="",peertube_enabled=False)
    rows=result["candidates"]
    assert result["status"]=="ok" and len(rows)==4
    assert rows[0]["duration_seconds"]==90 and rows[0]["media_url"].endswith("/1.mp4")
    assert "media_url" not in rows[1] and rows[1]["source_page"].startswith("https://www.youtube.com/")
    assert rows[2]["duration_seconds"]==180
    assert rows[3]["duration_seconds"]==500
    assert result["attempts"][-1]["status"]=="unavailable"
    assert result["attempts"][-1]["http_status"]==503


@pytest.mark.asyncio
async def test_commons_requires_terms_and_selects_bounded_full_rendition():
    def handler(r):
        assert r.url.params["gsrsearch"] == 'volleyball AND spike filetype:video'
        assert r.url.params["viprop"] == "derivatives"
        assert "github.com/Longdotnet/Draft" in r.headers["User-Agent"]
        def page(title, size, duration, derivatives):
            return {"title":title,"imageinfo":[{"mime":"video/webm","size":size,"duration":duration,
                "url":"https://upload.wikimedia.org/original.webm","descriptionurl":"https://commons.wikimedia.org/wiki/File:Sport.webm",
                "extmetadata":{"LicenseShortName":{"value":"CC0"}}}],"videoinfo":[{"derivatives":derivatives}]}
        def derivative(height, bitrate, host="upload.wikimedia.org"):
            return {"src":f"https://{host}/{height}.webm","type":"video/webm; codecs=vp9,opus",
                    "width":height*16//9,"height":height,"bandwidth":bitrate}
        return httpx.Response(200,json={"query":{"pages":[
            page("Sport",60000000,90,[derivative(720,900000),derivative(1080,3000000),derivative(480,500000),derivative(720,100,"example.org")]),
            page("Too large",60000000,180,[derivative(720,3000000)]),
            page("Too long",1000000,601,[])
        ]}})
    result=await search_media("volleyball spike","video",transport=httpx.MockTransport(handler),
                              brave_key="",giphy_key="",pexels_key="",peertube_enabled=False)
    assert len(result["candidates"])==1
    candidate=result["candidates"][0]
    assert candidate["media_url"]=="https://upload.wikimedia.org/720.webm"
    assert candidate["duration_seconds"]==90
    assert len(candidate["variants"])==2


@pytest.mark.asyncio
async def test_commons_gif_uses_exact_mime_filter():
    def handler(r):
        assert r.url.params["gsrsearch"] == 'cat filemime:"image/gif"'
        return httpx.Response(200,json={"query":{"pages":[{"title":"Cat","imageinfo":[{
            "mime":"image/gif","size":10000,"url":"https://upload.wikimedia.org/cat.gif",
            "descriptionurl":"https://commons.wikimedia.org/wiki/File:Cat.gif",
            "extmetadata":{"LicenseShortName":{"value":"CC0"}}}]}]}})
    result=await search_media("cat","gif",transport=httpx.MockTransport(handler),
                              brave_key="",giphy_key="",pexels_key="")
    assert result["candidates"][0]["mime"]=="image/gif"


@pytest.mark.asyncio
async def test_peertube_rechecks_rights_download_and_size():
    ids=[f"00000000-0000-0000-0000-{i:012d}" for i in range(1,5)]
    def handler(r):
        if r.url.host=="sepiasearch.org":
            assert r.url.params.get_list("licenceOneOf")==["1","2"]
            return httpx.Response(200,json={"data":[
                {"url":f"https://videos.example.org/videos/watch/{uid}","nsfw":False,"licence":{"id":2}}
                for uid in ids]})
        if r.url.host=="videos.example.org":
            assert "Authorization" not in r.headers
            uid=r.url.path.rsplit("/",1)[-1]
            i=ids.index(uid)
            return httpx.Response(200,json={"uuid":uid,"name":"Volleyball training","duration":170,
                "nsfw":False,"privacy":{"id":1},"downloadEnabled":i!=1,
                "licence":{"id":2 if i!=2 else 3,"label":"CC BY-SA 4.0"},
                "files":[{"fileDownloadUrl":"https://videos.example.org/download/large.mp4",
                          "width":1280,"height":720,"size":25000000},
                         {"fileDownloadUrl":"https://videos.example.org/download/full.mp4",
                          "width":854,"height":480,"size":9700000 if i!=3 else 25000000}]})
        return httpx.Response(503)
    result=await search_media("volleyball spike","video",transport=httpx.MockTransport(handler),
                              brave_key="",giphy_key="",pexels_key="")
    assert len(result["candidates"])==1
    assert result["candidates"][0]["media_url"].endswith("/full.mp4")
    assert result["candidates"][0]["duration_seconds"]==170


@pytest.mark.asyncio
async def test_gif_and_no_key_failure_are_explicit():
    def handler(r):
        if r.url.host=="api.giphy.com":
            assert r.url.params["rating"]=="g"
            return httpx.Response(200,json={"data":[{"title":"Cat","url":"https://giphy.com/gifs/cat",
                "images":{"fixed_width":{"url":"https://media.giphy.com/media/test/giphy.gif"}}}]})
        return httpx.Response(503)
    r=await search_media("cat reaction","gif",transport=httpx.MockTransport(handler),giphy_key="test",brave_key="",pexels_key="")
    assert r["candidates"][0]["mime"]=="image/gif"
    r=await search_media("cat reaction","gif",transport=httpx.MockTransport(handler),giphy_key="",brave_key="",pexels_key="")
    assert r["status"]=="empty_or_unavailable" and r["candidates"]==[]


@pytest.mark.asyncio
async def test_download_never_uses_private_redirect_or_playback_html():
    for url in ("https://127.0.0.1/a.mp4","https://localhost/a.mp4","https://file.dlfl.vn/a.mp4","https://user:pass@example.com/a.mp4"):
        assert not public_media_url(url)
    with pytest.raises(BridgeError):
        await fetch_media("https://example.com/video.mp4",transport=httpx.MockTransport(lambda _:httpx.Response(302,headers={"Location":"https://127.0.0.1/private"})))
    with pytest.raises(BridgeError):
        await fetch_media("https://www.youtube.com/shorts/test",transport=httpx.MockTransport(lambda _:httpx.Response(200,headers={"Content-Type":"text/html"},content=b"<html/>")))
    with pytest.raises(BridgeError):
        await fetch_media("https://example.com/video.mp4",transport=httpx.MockTransport(lambda _:httpx.Response(200,headers={"Content-Type":"video/mp4"},content=b"not mp4")))


def has_binaries():
    return all(os.getenv("NPC_"+name.upper()+"_PATH") or shutil.which(name) for name in ("ffmpeg","ffprobe"))


@pytest.mark.asyncio
async def test_budget_recovery_reencodes_full_duration_before_delivery(monkeypatch):
    from dots_bridge import media_processing as media
    source=b"\x1a\x45\xdf\xa3"+b"source"
    out=b"\x00\x00\x00\x18ftypmp42"+b"encoded"
    rates=[]
    info={"width":480,"height":270,"duration_ms":56000,"has_audio":True,
          "codec":"h264","pixel_format":"yuv420p","audio_codecs":["aac"],"mime":"video/mp4"}
    async def probe(path,mime):
        if mime=="video/webm":
            return {**info,"mime":mime,"codec":"vp9","audio_codecs":["opus"]}
        return {**info,"duration_ms":30000 if len(rates)==1 else 56000}
    async def run(name,args,timeout=12):
        assert name=="ffmpeg" and args[args.index("-t")+1]=="56.000"
        rates.append(int(args[args.index("-b:v")+1][:-1]))
        Path(args[-1]).write_bytes(out)
        return b""
    async def frame(*args):
        return b"\xff\xd8\xfftest"
    monkeypatch.setattr(media,"probe",probe)
    monkeypatch.setattr(media,"run",run)
    monkeypatch.setattr(media,"frame",frame)
    raw,meta,_=await media.prepare_clip(source,"video/webm",0,None,"mp4")
    assert raw==out and meta["duration_ms"]==56000 and meta["has_audio"]
    assert len(rates)==2 and rates[1]<rates[0]


@pytest.mark.asyncio
async def test_group_action_http_rate_limit_remains_uncertain_without_replay(monkeypatch):
    from dots_bridge import group_action
    calls=[]
    def handler(request):
        calls.append(request.method)
        return httpx.Response(429,headers={"Retry-After":"30"})
    original=httpx.AsyncClient
    monkeypatch.setattr(group_action.httpx,"AsyncClient",
        lambda **kwargs: original(transport=httpx.MockTransport(handler),**kwargs))
    result=await group_action.local_group_action(8765,"A"*64)("req_"+"a"*32,"send_video",{})
    assert result=={"status":"uncertain","reason":"action_http_429"}
    assert calls==["POST"]


@pytest.mark.skipif(not has_binaries(),reason="FFmpeg and FFprobe are required for real codec tests")
@pytest.mark.asyncio
@pytest.mark.parametrize("duration,shape,kind",[(15,"160x90","mp4"),(90,"90x160","mp4"),(180,"160x90","mp4"),(90,"90x160","webm")])
async def test_full_video_preserves_audio_and_duration(tmp_path,duration,shape,kind):
    from dots_bridge.media_processing import binary
    path=tmp_path/("source."+kind)
    args=["-v","error","-f","lavfi","-i",f"testsrc2=size={shape}:rate=12","-f","lavfi","-i","sine=frequency=440:sample_rate=44100",
          "-t",str(duration),"-threads","1"]
    args+=["-c:v","libx264","-pix_fmt","yuv420p","-c:a","aac"] if kind=="mp4" else ["-c:v","libvpx","-b:v","100k","-c:a","libvorbis"]
    proc=await asyncio.create_subprocess_exec(binary("ffmpeg"),*args,str(path),stdout=asyncio.subprocess.DEVNULL,stderr=asyncio.subprocess.PIPE)
    _,err=await proc.communicate()
    assert proc.returncode==0,err.decode(errors="replace")
    source=path.read_bytes()
    mime="video/"+kind
    inspected=await inspect_bytes(source,mime)
    assert inspected["has_audio"] and len(inspected["frames"])>=3
    raw,meta,thumb=await prepare_clip(source,mime,0,None,"mp4")
    assert abs(meta["duration_ms"]-duration*1000)<=350
    assert meta["has_audio"] and meta["audio_codecs"]==["aac"]
    assert len(raw)<=VIDEO_BUDGET and thumb.startswith(b"\xff\xd8\xff")
    assert (meta["width"]<meta["height"])==("90x160"==shape)
    assert meta["processing"]==("original" if kind=="mp4" else "transcoded")
    if kind=="mp4":
        assert raw==source
        assert meta["validation"]=="packet_scan_audio_decode_sampled_video"
    print("VIDEO",duration,kind,meta["processing"],len(source),len(raw),meta["duration_ms"],meta["has_audio"])


@pytest.mark.asyncio
async def test_original_mp4_requires_complete_packet_scan(monkeypatch,tmp_path):
    from dots_bridge import media_processing as media
    async def run(*args,**kwargs):
        return b"frame=100\nout_time_us=5000000\nprogress=end\n"
    monkeypatch.setattr(media,"run",run)
    with pytest.raises(BridgeError) as exc:
        await media.validate_original_mp4(tmp_path/"source.mp4",{"duration_ms":90000})
    assert exc.value.code=="media_clip_incomplete"


@pytest.mark.skipif(not has_binaries(),reason="FFmpeg and FFprobe are required")
@pytest.mark.asyncio
async def test_original_mp4_rejects_truncated_packet_stream(tmp_path):
    from dots_bridge.media_processing import binary
    path=tmp_path/"source.mp4"
    p=await asyncio.create_subprocess_exec(binary("ffmpeg"),"-v","error","-f","lavfi","-i",
        "testsrc2=size=160x90:rate=12","-f","lavfi","-i","sine=frequency=440:sample_rate=44100",
        "-t","5","-threads","1","-c:v","libx264","-pix_fmt","yuv420p","-c:a","aac",
        "-movflags","+faststart",str(path),stderr=asyncio.subprocess.PIPE)
    _,err=await p.communicate()
    assert p.returncode==0,err
    source=path.read_bytes()
    with pytest.raises(BridgeError):
        await prepare_clip(source[:len(source)*3//4],"video/mp4",0,None,"mp4")


@pytest.mark.skipif(not has_binaries(),reason="FFmpeg and FFprobe are required")
@pytest.mark.asyncio
async def test_gif_clip_uses_real_frames(tmp_path):
    from dots_bridge.media_processing import binary
    path=tmp_path/"source.gif"
    p=await asyncio.create_subprocess_exec(binary("ffmpeg"),"-v","error","-f","lavfi","-i","testsrc2=size=64x64:rate=6","-t","2",str(path),stderr=asyncio.subprocess.PIPE)
    _,err=await p.communicate()
    assert p.returncode==0,err
    data=path.read_bytes()
    result=await inspect_bytes(data,"image/gif")
    assert len(result["frames"])>=3 and result["duration_ms"]>1000
    raw,meta,thumb=await prepare_clip(data,"image/gif",0,None,"gif")
    assert raw.startswith(b"GIF") and len(raw)<=180000 and meta["has_audio"] is False
