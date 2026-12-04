# P2.D Adaptive Short Video Intelligence — local implementation

Baseline production: 0fd8260. Scope: GIF/video discovery, public direct media
inspection, preparation and native video delivery adapter. No additional
agent, subscription, permissions, database migration or YTSave integration.

## Actual contracts

- search_gifs/search_videos: provider adapters GIPHY, Brave Video, Pexels
  (official API keys required), plus Wikimedia Commons without a key.
  Video duration 10–90 s is a soft ranking preference; 180 s and longer
  candidates are not discarded solely for duration. Direct file candidates
  and playback pages remain distinct. Two direct candidates can be previewed
  in parallel with actual sampled frames (three each, 15 s preview timeout).
  Metadata ranking is not a demonstrated semantic reranker.
- inspect_media: direct GIF/MP4/WebM download <=20 MiB, measured duration
  <=600 s, 3–9 sampled frames; no transcript or continuous motion analysis.
  DNS/IP validation is reused from image pipeline, every redirect rechecked.
  Private Zalo CDN URLs excluded from this public discovery route.
- prepare_media_clip: MP4 defaults to the full file (end_ms omitted).
  Compatible H.264/yuv420p/AAC MP4 under 10 MiB passes through after decode;
  otherwise FFmpeg uses duration-based bitrate, no unnecessary upscale,
  H.264/AAC and measured duration/audio-track checks. GIF conversion has a
  separate 30 s / 180 KB budget; large GIFs may not fit. No automatic MP4 trim.
- send_prepared_video: request-bound SHA-256 reference (five-minute
  cache), exact prepared bytes and automatically generated thumbnail.
  Existing durable send_video action and provider receipt prevent duplicate
  execution; cache miss requires preparation again and does not override an
  uncertain or successful mutation receipt. Input and prepared caches each
  have a 32 MiB budget. References are not transferable to other requests.
- Python-to-.NET and .NET-to-Zalo bridge use bounded internal base64,
  not model-generated base64. Video transport cap 10 MiB raw, ~13.98 MB
  encoded; action JSON cap 14.3 million characters, bridge body parser 16 MiB.
  The old model-facing direct base64 schema remains 750,000 characters;
  other action limits remain unchanged. Direct legacy send_video/send_voice
  URL allowlists are unchanged. The new prepared route downloads public
  direct media using the DNS-pinned downloader instead.
- Docker runtime installs FFmpeg. No video transcoding service or additional
  external account created. Pexels/Brave/GIPHY keys must be configured
  securely on Draft API; never paste them into group chats.

Official provider references:
- https://www.pexels.com/api/documentation/
- https://api-dashboard.search.brave.com/api-reference/videos/video_search/get
- https://commons.wikimedia.org/wiki/Help:Search

YouTube Shorts/TikTok/Reels can be discovered as page links but this
implementation does not extract protected streams or promise downloadable
files from those platforms. Use authorized direct media renditions only.
If none is available, the request for native delivery has not succeeded.

## Measured local results

Baseline 0fd8260 source has no media discovery/inspection/preparation tools,
expects caller-supplied metadata, and caps inline media at 562,500 bytes.
The new route accepts 10 MiB and generates metadata itself. The previous
uncommitted 15-second clip implementation is not the production baseline.

Real codec fixtures (synthetic moving test patterns with sine audio):

| Input | Output bytes | Output duration ms | Processing | Audio track |
|---|---:|---:|---|---|
| 15 s MP4 | 300249 | 15000 | original | AAC |
| 90 s portrait MP4 | 1633486 | 90000 | original | AAC |
| 180 s MP4 | 3673833 | 180000 | original | AAC |
| 90 s portrait WebM | 3767382 | 90016 | transcoded | AAC |

Actual codec tests: 8/8 including GIF, fallback and invalid media fixtures.
The first GIF test failed because of unnecessary upscale; fixed and rerun.
These are low-resolution fixtures, not perceptual quality measurements.
Focused Python regression: 116/116. TypeScript: 28/28, typecheck PASS.
.NET group actions: 7/7, including simulated 5 MiB video request and
idempotent mutation receipts. TypeScript verifies 10 MiB payload acceptance
and rejects one byte above budget, without expanding voice/file budgets.
Provider mocks are not actual Zalo delivery.

Real Internet asset: MDN CC0 flower sample
https://interactive-examples.mdn.mozilla.net/media/cc0-videos/flower.mp4
(source https://interactive-examples.mdn.mozilla.net/pages/tabbed/video.html).
Downloaded 1,128,375 bytes in 2.412 s; three frames and 5,055 ms duration,
960x540, H.264/AAC measured by 8.26 s; original file prepared by 10.86 s.
This proves real public file processing, not relevant search or Zalo send.
No local Brave, GIPHY or Pexels API key. Initial Wikimedia requests returned
HTTP 403; the project-identifying User-Agent restored access during continuation.
Commons now uses an exact GIF MIME filter, conjunction for search terms, and
official whole-video WebM renditions when the original exceeds the input cap.
Production provider configuration is unverified (Render SSH publickey denied).

### Continuation: real keyless discovery

PeerTube/SepiaSearch is a second live video source. It rechecks public privacy,
downloadEnabled, CC BY/CC BY-SA licence, UUID and bounded whole-file MP4 at the
origin with DNS pinning. No HLS/torrent extraction. Credit the creator and source,
retain the licence and disclose changes. Provider relevance rank now precedes
duration preference. Preview fallback returns the exact verified rendition URL.
Vietnamese-to-English query refinement is a Dot instruction, not a measured
translation engine. API reference: https://docs.joinpeertube.org/api-rest-reference/

Real case: "volleyball spike" -> Volleyball: Angriffsschlag
https://diler.tube/videos/watch/37b57f14-98f5-4b9d-b291-d5884068467c
CC BY-SA 4.0, Rhön-Gymnasium Bad Neustadt an der Saale (source description).
Search 3.58 s, download 5.94 s, inspect 1.32 s, prepare 4.90 s; total 15.74 s.
MP4 9,694,962 bytes, 170,347 ms, 854x480, H.264/AAC, exact original bytes.
Visual review of sampled frames at 42.587, 80.442 and 118.297 seconds shows
approach/jump/hitting instruction. No audio transcript or native Zalo receipt.
Evidence: TestResults/P2D-tools/live-peer-tube/ (under VolleyDraft.Api.Tests).

Commons "Volleyball.ogv" official WebM rendition: 1,319,325 bytes input,
5,533,755 bytes MP4, 11,923 -> 11,922 ms, audio preserved, 12.24 s total.
Another 9-second source failed duration verification; no output was sent.

Paired live probe (12 queries x 2 strategies, retrieval only):
Commons-only 8/9 video, 2/3 GIF queries with direct candidates, video P95 2.344 s;
Commons+PeerTube 8/9 video, 2/3 GIF, video P95 3.890 s. Candidate presence is not
semantic accuracy. Evidence: TestResults/P2D-tools/discovery-probe.json.
Run benchmarks/video_discovery_probe.py --output <path> to reproduce.

Continuation tests: 111 passed, 1 failed in broader Python regression.
The failing multigroup legacy activation test returns SQLite storage_error;
the exact baseline 0fd8260 archive reproduces the failure, so no ACL/store
logic was changed. Final focused non-codec run: 27 passed, 5 deselected
(codec tests had passed in the broader run). Git diff check passes.

## Benchmark and acceptance

benchmarks/video_p2.py generates 1,500 parameterized acceptance cases
in the agreed category distribution. Fixture-required cases need actual
licensed test clips, failure injection and known expected results before
running. Reuse the same evidence-backed manifest for baseline/candidate.
The scorer requires independent review, evidence, native provider receipt
where claimed, duration/audio/orientation, recovery and latency. Empty
observations cannot pass. It separately gates 50 warm-cache cases (P95 <=5 s)
and cold delivery (P95 <=30 s), with explicit cache-hit evidence.
Do not send 1,500 messages to the live user group.
Run a controlled subset in Hoi Bot; use isolated automation fixtures for
high-volume tests. Review quality on actual video playback, not thumbnails
alone. Do not count a page URL as a native playable result.

Local reproduction:
```powershell
$env:PYTHONPATH=(Join-Path (Get-Location) 'server\NpcDotBridge\src')
# FFmpeg/FFprobe on PATH or set NPC_FFMPEG_PATH and NPC_FFPROBE_PATH
$python='C:\Project\dots-bridge-poc\.venv\Scripts\python.exe'
& $python -m pytest -q server/NpcDotBridge/tests/test_media_intelligence.py
& $python server/NpcDotBridge/benchmarks/video_p2.py --mode manifest --output video_manifest.json
& $python server/NpcDotBridge/benchmarks/video_p2.py --mode score --observations video_observations.jsonl
```

Remaining: live search provider keys/availability, semantic relevance,
scene detection/ASR/OCR, perceptual video quality, high-resolution and
concurrency tests, real native delivery of 90/180-second clips, and
end-to-end P95. Voice and document intelligence are separate stages.
No deployment or production changes performed in this implementation.
