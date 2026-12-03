using System.Diagnostics;
using System.Text.RegularExpressions;

namespace VolleyDraft.Api.Services;

/// <summary>Supervises the existing MCP implementation inside the Draft service.
/// A failed or disabled sidecar must not stop the volleyball API.</summary>
public sealed class NpcDotHost(IConfiguration config, ILogger<NpcDotHost> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue("NpcDot:HostEnabled", false)) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var process = new Process
                {
                    StartInfo = new ProcessStartInfo("/opt/npc-dot/bin/python", "-m dots_bridge.cloud_host")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    }
                };
                process.StartInfo.Environment["NPC_DOT_PROFILE"] =
                    NpcDotRouting.GroupOnly(config) ? "group-inplace" : "personal";
                if (NpcDotRouting.GroupOnly(config) && config.GetValue("NpcDot:PollEnabled", true))
                    process.StartInfo.Environment["NPC_DOT_ACTION_KEY"] = NpcPollActionGate.Key;
                if (!process.Start()) throw new InvalidOperationException("NPC process unavailable");
                try { await process.WaitForExitAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    return;
                }
                logger.LogWarning("NPC MCP host exited with code {ExitCode}", process.ExitCode);
            }
            catch (Exception)
            {
                logger.LogWarning("NPC MCP host unavailable; Draft remains active");
            }
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
    }
}

public static class NpcDotHostProxy
{
    private static readonly HashSet<string> Paths = new(StringComparer.Ordinal)
    {
        "/mcp", "/mcp/", "/authorize", "/token", "/consent", "/revoke",
        "/.well-known/oauth-authorization-server",
        "/.well-known/oauth-protected-resource", "/.well-known/oauth-protected-resource/mcp",
        "/health/npc-dot", "/npc-dot/app/subscriptions", "/npc-dot/app/messages"
    };
    private static readonly HashSet<string> RequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Accept", "Content-Type", "Origin", "Cookie",
        "MCP-Protocol-Version", "Mcp-Session-Id", "Last-Event-ID",
        "Mcp-Method", "Mcp-Name",
        "Access-Control-Request-Method", "Access-Control-Request-Headers"
    };
    private static readonly HashSet<string> HopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Transfer-Encoding", "Upgrade", "Proxy-Authenticate",
        "Proxy-Authorization", "TE", "Trailer", "Server", "Date"
    };

    private static readonly Regex RequestStatus = new("^/npc-dot/app/messages/req_[a-f0-9]{32}$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    public static bool IsRoute(PathString path) => Paths.Contains(path.Value ?? "") ||
        RequestStatus.IsMatch(path.Value ?? "");

    public static async Task ForwardAsync(HttpContext context, IConfiguration config, IHttpClientFactory factory)
    {
        if (!config.GetValue("NpcDot:HostEnabled", false))
        {
            context.Response.StatusCode = 404;
            return;
        }
        if (context.Request.Method is not ("GET" or "POST" or "DELETE" or "OPTIONS" or "HEAD"))
        {
            context.Response.StatusCode = 405;
            return;
        }
        var requestPath = context.Request.Path.Value ?? "";
        if (requestPath.StartsWith("/npc-dot/app/", StringComparison.Ordinal))
        {
            // The converted host accepts application traffic only on loopback.
            // Existing personal API clients cannot read or inject group requests.
            if (NpcDotRouting.GroupOnly(config))
            {
                context.Response.StatusCode = 404;
                return;
            }
            var expected = requestPath == "/npc-dot/app/messages" ? "POST" : "GET";
            if (context.Request.Method != expected)
            {
                context.Response.StatusCode = 405;
                return;
            }
            // Application access is separately authenticated by the upstream
            // app API bearer key. Never forward browser cookies to it.
            if (!context.Request.Headers.ContainsKey("Authorization"))
            {
                context.Response.StatusCode = 401;
                return;
            }
        }
        if (!Uri.TryCreate(config["NPC_DOT_PUBLIC_ORIGIN"], UriKind.Absolute, out var origin) ||
            origin.Scheme != "https" || origin.AbsolutePath != "/" || origin.UserInfo.Length != 0 ||
            origin.Query.Length != 0 || origin.Fragment.Length != 0)
        {
            context.Response.StatusCode = 503;
            return;
        }
        const int max = 300 * 1024;
        if (context.Request.ContentLength > max)
        {
            context.Response.StatusCode = 413;
            return;
        }
        var ct = context.RequestAborted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            var path = requestPath == "/health/npc-dot" ? "/health" :
                requestPath.StartsWith("/npc-dot/app/", StringComparison.Ordinal)
                    ? "/api/" + requestPath["/npc-dot/app/".Length..] : requestPath;
            using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method),
                new Uri("http://127.0.0.1:8765" + path + context.Request.QueryString.Value));
            request.Headers.Host = origin.Authority;
            if (context.Request.Method == "POST")
            {
                using var data = new MemoryStream();
                var buffer = new byte[8192];
                int count;
                while ((count = await context.Request.Body.ReadAsync(buffer, deadline.Token)) > 0)
                {
                    if (data.Length + count > max) { context.Response.StatusCode = 413; return; }
                    await data.WriteAsync(buffer.AsMemory(0, count), deadline.Token);
                }
                request.Content = new ByteArrayContent(data.ToArray());
            }
            foreach (var header in context.Request.Headers)
            {
                if (!RequestHeaders.Contains(header.Key)) continue;
                if (requestPath.StartsWith("/npc-dot/app/", StringComparison.Ordinal) &&
                    string.Equals(header.Key, "Cookie", StringComparison.OrdinalIgnoreCase)) continue;
                if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                    request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
            using var client = factory.CreateClient("NpcDotHost");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers.Concat(response.Content.Headers))
            {
                if (!HopHeaders.Contains(header.Key))
                    context.Response.Headers[header.Key] = header.Value.ToArray();
            }
            await response.Content.CopyToAsync(context.Response.Body, deadline.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!context.Response.HasStarted) context.Response.StatusCode = 503;
            else context.Abort();
        }
    }
}
