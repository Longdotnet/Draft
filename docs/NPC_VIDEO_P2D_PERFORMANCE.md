# P2.D performance follow-up

Baseline: fb5b6ec. Two real Hội Bot requests failed the 30-second goal.
First Dot reply arrived after ~256 seconds and reported a size failure;
second was still pending at the last observation and MCP status polling
returned HTTP 429. The precise origin of 429 and the first reported size
failure were not established.

## Changes

- Same 39 tool names; send_prepared_video can accept a verified media_url
  instead of video_ref, preparing and sending the exact inspected bytes.
- Request-scoped cache proof checks SHA-256, expiry, and current authorization.
- Two bounded encode attempts; preserve full duration/audio, reject partial
  output. 82% bitrate budget instead of 90% for mux/rate-control overhead.
- Existing 40-second proxy deadline preserved for ordinary calls. Only
  identified media calls receive a longer bounded deadline. Authentication,
  request size limits, group ACL and durable mutation receipts unchanged.
- Log MCP tool, status, elapsed time and outcome; media stage/size/status;
  retain safe HTTP error codes without retrying an uncertain mutation.

## Actual paired codec benchmark (Windows)

Same input SHA-256 for each pair, five synthetic fixtures plus one real
licensed volleyball video. Local inspect plus prepare, not end-to-end Zalo.

| Fixture | Before s | After s | Before bytes | After bytes |
|---|---:|---:|---:|---:|
| 15s MP4 | 5.023 | 2.155 | 919351 | 919351 |
| 56s 15 MB MP4 | 37.794 | 19.046 | 9337745 | 8500776 |
| 90s portrait heavy MP4 | 25.018 | 17.521 | 9277240 | 8439723 |
| 90s portrait WebM | 8.452 | 7.591 | 8658119 | 7822585 |
| 180s MP4 | 1.830 | 1.519 | 5483265 | 5483265 |
| Real volleyball 170.347s MP4 | 7.880 | 8.450 | 9694962 | 9694962 |

Both: 6/6 passed duration (350ms tolerance), audio-track presence and size.
Three compatible MP4 fixtures byte-identical. WebM converted output grows
relative to the 2.68 MB input. No perceptual quality score for transcoded
fixtures. First timing run overlapped .NET build, so not a fair speed claim.
Reverse-order focused rerun without build:

| Fixture | Before s | After s | Reduction |
|---|---:|---:|---:|
| 56s heavy | 19.044 | 13.265 | 30.3% |
| 90s heavy | 19.713 | 15.961 | 19.0% |

The rerun is a small local sample, not a production P95 estimate.
Evidence: TestResults/P2D-tools/paired-codec-results.json and
paired-codec-reverse.json (under VolleyDraft.Api.Tests).
Runner: server/NpcDotBridge/benchmarks/video_pipeline_probe.py.

39 focused Python tests passed, then two additional recovery/429 tests passed.
16 .NET proxy/action tests passed with explicit Major roll-forward to
installed .NET 10 because runtime 9 was missing on the default host.
Final source validation and native playback must be reported separately.
The 1500-case acceptance manifest is not executed.

## Production 46e792f: live diagnosis and passthrough follow-up

Hội Bot #03 (`req_f8e4fae2841c499984a5c727c03d2dba`):
9,694,962 bytes, prepare failed `media_processor_timeout` after 38.296s;
MCP proxy completed HTTP 200 after 50.576s with its 130s deadline.
No native send; strict Dot unavailable and final text at ~204s.
Hội Bot #04 (`req_b04d1f9cb712468580a064cbead105ee`): direct licensed
23.284s MP4, 5,367,486 bytes, prepare timeout after 37.302s;
proxy 45.503s, final text ~91s, no native send. Neither exceeds 10 MiB.
The observed timeouts are consistent with the old 35s full-decode step;
the precise subprocess phase is not independently traced. No HTTP 429
was observed in these proxy logs; the earlier 429 origin remains unknown.
Draft API is on Render Free. The connected client still advertises the
old video_ref-required schema; hosted Dot's new schema is unconfirmed.

The compatible MP4 path now scans all packets, decodes all mapped audio,
checks end progress against measured duration, and decodes representative
video frames at 0/50/90% for validation and thumbnail. It returns unchanged
bytes and explicit `packet_scan_audio_decode_sampled_video` validation.
This deliberately does not decode every video frame; corruption between
sampled frames can escape detection. Native playback acceptance remains
required. No change to trimming, rights, ACL, mutation receipts or caps.

Paired local benchmark against 46e792f, two runs per variant, same SHA-256,
order before/after/after/before, mean seconds:

| Real fixture | Before prepare | After prepare | Before total | After total |
|---|---:|---:|---:|---:|
| 23.284s, 720p, 5,367,486 bytes | 3.852 | 0.797 | 4.817 | 1.696 |
| 170.347s, 480p, 9,694,962 bytes | 4.491 | 0.536 | 4.861 | 0.905 |

All eight runs passed and preserved identical bytes, duration and audio.
43 focused Python tests passed in 29.89s, including real truncated MP4
rejection and incomplete packet scan rejection. Local results are not
production playback or semantic quality scores.
Evidence: TestResults/P2D-tools/paired-passthrough-results.json.
