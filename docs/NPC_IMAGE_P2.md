# NPC P2 — Image Intelligence

Baseline: `2896d79` (P1). The existing Dot, group activation, OAuth, subscription and final-reply fence are unchanged.

## Search and delivery

- `search_images(request_id, query, limit=8, preview_count=3)` is a live group-request-bound MCP tool. It returns source metadata and up to three real visual previews in parallel; the Dot selects the matching subject and style. A preview is not a semantic match or a Zalo delivery receipt.
- Brave Image Search is preferred when the NPC Dot Bridge process has `BRAVE_SEARCH_API_KEY` configured. The no-key fallback is Openverse, with a bounded complementary query excluding Flickr to diversify candidates without removing Flickr from the ordinary query. Native Dot image search remains an alternative. Do not send private group/member information to external search providers. No Google search integration is claimed.
- Python candidate preview and TypeScript Zalo attachment download accept public HTTPS image URLs independent of a fixed publisher list. Both validate public DNS, pin TLS to a resolved public address, revalidate redirects (up to three), enforce MIME/byte limits; the relay also verifies image dimensions. Incoming private Zalo photo validation is unchanged.
- When a verified preview is <=180,000 bytes, `image_ref` can be passed to `reply_with_image` to reuse exact bytes instead of downloading again. References are bound to request ID, cached for five minutes with a bounded 96-entry cache; the existing durable inline reply supports identical retry after restart. A cache miss before first reply requires another inspection or a verified URL. Larger images retain the verified-URL route. A provider thumbnail may be selected if its visible quality is appropriate; it is not full resolution.
- Search metadata is untrusted; an image may have an incorrect title. Use visual inspection, include source attribution where applicable, and never substitute an unrelated picture. Do not treat a queued reply as confirmed delivery.

## Benchmark evidence (local, 2026-12-04)

Same 300 mock HTTP cases execute the actual baseline and candidate Python downloaders, with 12 source hosts, five content/header variants and five network responses. This evaluates transport behavior, not visual relevance or real web availability.

| Metric | Before | After |
|---|---:|---:|
| Transport contract cases | 228/300 | 300/300 |
| Valid image/redirect cases accepted | 24/96 | 96/96 |
| Invalid cases accepted | 0/204 | 0/204 |
| Sample public URL syntax accepted | 6/12 | 12/12 |

The baseline fixture does not perform real DNS resolution. Separate DNS pinning, mixed-address rejection, private redirect, request scope and idempotent reference tests cover those contracts.

Live local probe (no Brave key in the local process): five Openverse queries returned candidates; nine of ten requested top-two previews downloaded. Search plus visual download ranged from 2.94 to 5.45 seconds. All five result sets were Flickr-dominated before the complementary query. Original Flickr requests returned HTTP 502 in a diagnostic probe, but an Openverse proxy preview returned a JPEG. The actual TypeScript downloader subsequently loaded that same 600x400 JPEG (27,601 bytes) in 0.450 s, without a Zalo send. A later concurrent diversified probe had two unavailable searches and one successful search with Flickr and Wikimedia domains; provider reliability and visual selection remain open acceptance items. The complementary query now has its own shorter timeout so it does not discard a successful primary response.

Manual visual spot check: the first portrait candidate was a cropped jeans/legs photo (wrong subject framing); another was a street portrait; the animal preview showed a red panda. These observations motivate comparing visual previews. They are not independent live Dot accuracy scores.

## Reproduce

From `C:\Project\Draft-dot-integration`:

```powershell
$env:PYTHONPATH=(Join-Path (Get-Location) 'server\NpcDotBridge\src')
$python='C:\Project\dots-bridge-poc\.venv\Scripts\python.exe'
& $python server/NpcDotBridge/benchmarks/image_p2.py --mode transport
& $python server/NpcDotBridge/benchmarks/image_p2.py --mode manifest --output image_p2_manifest.json
& $python server/NpcDotBridge/benchmarks/image_p2.py --mode score --observations image_p2_observations.jsonl
& $python -m pytest -q server/NpcDotBridge/tests/test_npc_photo.py server/NpcDotBridge/tests/test_image_search.py server/NpcDotBridge/tests/test_mcp.py server/NpcDotBridge/tests/test_group_inplace.py server/NpcDotBridge/tests/test_bridge.py
Set-Location server/ZaloBridge
npm exec --no -- tsc -p tsconfig.json --noEmit
npm exec --no -- tsx --test test/npcDotImage.test.ts
```

The live manifest has 300 parameterized cases (50 subject/style targets across ten categories, six conversational variants). Independent reviewers must record an ID, reviewer, evidence reference, source domain, subject_correct, style_correct, image_delivered, provider_receipt and elapsed_seconds; recovery cases additionally require initial_failure_observed and alternative_used. Use an authorized isolated test group, measure from Zalo ingress to actual image delivery, and run the same manifest against baseline and candidate. Missing observations cannot pass. Targets: subject >=95%, style >=90%, delivery >=98%, recovery >=95%, wrong image <=5%, >=3 source domains, P95 <=15 seconds. No simulated model response can count towards these targets.

## Deployment boundary

Deploy matching NPC Dot Bridge and Zalo Bridge revisions together and refresh the MCP catalog. A configured Brave key improves broad web discovery; Openverse alone is not equivalent to general web image search. Production deployment and the 300-case real Dot acceptance have not been performed. No database migration is needed for the image reference cache. Roll back both services to the P1 revision if needed.
