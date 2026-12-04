using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using VolleyDraft.Api.Services;
using Xunit;

namespace VolleyDraft.Api.Tests;

public sealed class NpcDotHostProxyTests
{
    [Fact]
    public async Task OAuth_proxy_keeps_fixed_origin_and_does_not_follow_redirect()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NpcDot:HostEnabled"] = "true",
            ["NPC_DOT_PUBLIC_ORIGIN"] = "https://draft.example"
        }).Build();
        var context = new DefaultHttpContext();
        context.Request.Path = "/authorize";
        context.Request.QueryString = new QueryString("?client_id=dots-bridge");
        context.Request.Method = "GET";
        context.Request.Host = new HostString("untrusted.example");
        context.Request.Headers["Cookie"] = "dots_oauth_csrf=test";
        context.Request.Headers["x-zalo-bridge-key"] = "never-forward";
        context.Response.Body = new MemoryStream();
        var handler = new Handler(request =>
        {
            Assert.Equal("127.0.0.1", request.RequestUri!.Host);
            Assert.Equal(8765, request.RequestUri.Port);
            Assert.Equal("draft.example", request.Headers.Host);
            Assert.Equal("/authorize?client_id=dots-bridge", request.RequestUri.PathAndQuery);
            Assert.False(request.Headers.Contains("x-zalo-bridge-key"));
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://draft.example/consent?request_id=test");
            response.Headers.TryAddWithoutValidation("Set-Cookie", "dots_oauth_csrf=test; Secure; HttpOnly");
            return response;
        });
        await NpcDotHostProxy.ForwardAsync(context, config, new Factory(handler));
        Assert.Equal(302, context.Response.StatusCode);
        Assert.Equal("https://draft.example/consent?request_id=test", context.Response.Headers.Location.ToString());
        Assert.Contains("HttpOnly", context.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task Mcp_proxy_preserves_required_protocol_method_and_name_headers()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NpcDot:HostEnabled"] = "true",
            ["NPC_DOT_PUBLIC_ORIGIN"] = "https://draft.example"
        }).Build();
        var context = new DefaultHttpContext();
        const string body = """{"jsonrpc":"2.0","id":"test","method":"tools/call","params":{"name":"get_current_user","arguments":{}}}""";
        context.Request.Path = "/mcp";
        context.Request.Method = "POST";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Request.Headers["MCP-Protocol-Version"] = "2026-07-28";
        context.Request.Headers["Mcp-Method"] = "tools/call";
        context.Request.Headers["Mcp-Name"] = "get_current_user";
        context.Request.Headers["Authorization"] = "Bearer test-token";
        context.Request.Headers["Accept"] = "application/json, text/event-stream";
        context.Request.Headers["x-zalo-bridge-key"] = "never-forward";
        context.Response.Body = new MemoryStream();
        var handler = new Handler(request =>
        {
            Assert.Equal("/mcp", request.RequestUri!.AbsolutePath);
            Assert.Equal("2026-07-28", Assert.Single(request.Headers.GetValues("MCP-Protocol-Version")));
            Assert.Equal("tools/call", Assert.Single(request.Headers.GetValues("Mcp-Method")));
            Assert.Equal("get_current_user", Assert.Single(request.Headers.GetValues("Mcp-Name")));
            Assert.Equal("test-token", request.Headers.Authorization!.Parameter);
            Assert.False(request.Headers.Contains("x-zalo-bridge-key"));
            Assert.Equal(body, request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":"test","result":{"structuredContent":{"user_id":"owner"}}}""", Encoding.UTF8, "application/json")
            };
        });
        await NpcDotHostProxy.ForwardAsync(context, config, new Factory(handler));
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Contains("owner", Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    [Fact]
    public async Task Converted_group_host_does_not_expose_old_application_api()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["NpcDot:HostEnabled"]="true",
            ["NPC_DOT_PUBLIC_ORIGIN"]="https://draft.example"
        }).Build();
        var context = new DefaultHttpContext();
        context.Request.Path = "/npc-dot/app/subscriptions";
        context.Request.Method = "GET";
        context.Request.Headers["Authorization"]="Bearer old-app-client";
        await NpcDotHostProxy.ForwardAsync(context, config,
            new Factory(new Handler(_=>throw new Exception("must not proxy old app client"))));
        Assert.Equal(404,context.Response.StatusCode);
    }

    [Theory]
    [InlineData("send_prepared_video", "get_current_user", true, "NpcDotHostMedia")]
    [InlineData("prepare_media_clip", "", true, "NpcDotHostMedia")]
    [InlineData("inspect_media", "", true, "NpcDotHostMedia")]
    [InlineData("get_current_user", "send_prepared_video", true, "NpcDotHost")]
    [InlineData("send_prepared_video", "", false, "NpcDotHost")]
    public async Task Only_named_authenticated_media_calls_use_long_client(string tool, string header, bool auth, string expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["NpcDot:HostEnabled"]="true", ["NPC_DOT_PUBLIC_ORIGIN"]="https://draft.example"
        }).Build();
        var context = new DefaultHttpContext();
        context.Request.Path="/mcp";
        context.Request.Method="POST";
        context.Request.Body=new MemoryStream(Encoding.UTF8.GetBytes(
            "{\"jsonrpc\":\"2.0\",\"method\":\"tools/call\",\"params\":{\"name\":\""+tool+"\"}}"));
        context.Request.Headers["Mcp-Name"]=header;
        if(auth) context.Request.Headers["Authorization"]="Bearer test";
        context.Response.Body=new MemoryStream();
        var factory=new Factory(new Handler(_=>new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
        await NpcDotHostProxy.ForwardAsync(context,config,factory);
        Assert.Equal(expected,factory.LastClient);
        Assert.Equal(429,context.Response.StatusCode);
    }

    [Fact]
    public async Task Disabled_host_and_non_mcp_application_routes_are_not_forwarded()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/mcp";
        await NpcDotHostProxy.ForwardAsync(context, new ConfigurationBuilder().Build(),
            new Factory(new Handler(_ => throw new Exception("must not contact sidecar"))));
        Assert.Equal(404, context.Response.StatusCode);
        Assert.False(NpcDotHostProxy.IsRoute("/api/messages"));
        Assert.False(NpcDotHostProxy.IsRoute("/api/internal/zalo/events"));
        Assert.True(NpcDotHostProxy.IsRoute("/.well-known/oauth-protected-resource/mcp"));
        Assert.True(NpcDotHostProxy.IsRoute("/npc-dot/app/subscriptions"));
        Assert.False(NpcDotHostProxy.IsRoute("/npc-dot/app/consumers/secret"));
        Assert.False(NpcDotHostProxy.IsRoute("/npc-dot/app/messages/../../health"));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(send(request));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public string? LastClient { get; private set; }
        public HttpClient CreateClient(string name) { LastClient=name; return new(handler, false); }
    }
}
