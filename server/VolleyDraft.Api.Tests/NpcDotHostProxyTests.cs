using System.Net;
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
        public HttpClient CreateClient(string name) => new(handler, false);
    }
}
