using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace VolleyDraft.Api.Services;

// A coalescing signal: no payload, no unbounded in-memory queue. The DB
// remains authoritative and the timed fallback covers process restarts.
public sealed class NpcDotWake
{
    private readonly SemaphoreSlim pulse = new(0, 1);
    private readonly SemaphoreSlim remotePulse = new(0, 1);
    private int refresh;

    public void Signal(bool replyChanged = false)
    {
        if (replyChanged) Interlocked.Exchange(ref refresh, 1);
        try { pulse.Release(); }
        catch (SemaphoreFullException) { }
        try { remotePulse.Release(); }
        catch (SemaphoreFullException) { }
    }

    public bool TakeRefresh() => Interlocked.Exchange(ref refresh, 0) != 0;
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => pulse.WaitAsync(timeout, ct);
    public Task<bool> WaitRemoteAsync(TimeSpan timeout, CancellationToken ct) => remotePulse.WaitAsync(timeout, ct);
}

// One authenticated long-poll to the local sidecar, never to an arbitrary
// external/group URL. No public proxy route for /api/changes is required.
public sealed class NpcDotChangeWorker(
    IConfiguration config, IHttpClientFactory clients, NpcDotWake wake,
    ILogger<NpcDotChangeWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!NpcDotRouting.Enabled(config) || !config.GetValue("NpcDot:HostEnabled", false) ||
            !config.GetValue("NpcDot:PerformanceV2", true)) return;
        var group = NpcDotRouting.EmbeddedGroupRoute(config);
        if (!Uri.TryCreate(NpcDotRouting.GroupOnly(config) ? group?.BaseUrl.AbsoluteUri :
                config["NpcDot:Personal:BaseUrl"], UriKind.Absolute, out var origin) ||
            origin.AbsoluteUri.TrimEnd('/') != "http://127.0.0.1:8765") return;
        var key = NpcDotRouting.GroupOnly(config) ? group?.ApiKey : config["NpcDot:Personal:ApiKey"];
        if (string.IsNullOrWhiteSpace(key)) return;
        var cursor = "";
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var client = clients.CreateClient("NpcDotBridge");
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    new Uri(origin, "/api/changes?after=" + Uri.EscapeDataString(cursor)));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                using var response = await client.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                var value = await response.Content.ReadFromJsonAsync<ChangeCursor>(cancellationToken: ct);
                var next = value?.Cursor;
                if (string.IsNullOrEmpty(next) || next.Length > 80)
                    throw new InvalidDataException("Invalid NPC change cursor");
                if (next != cursor)
                {
                    cursor = next;
                    wake.Signal(replyChanged: true);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception)
            {
                logger.LogDebug("NPC change notification unavailable; polling fallback remains active");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    private sealed record ChangeCursor(string Cursor);
}
