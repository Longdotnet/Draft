using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;
using VolleyDraft.Api.Services;
using Xunit;

namespace VolleyDraft.Api.Tests;

public sealed class NpcDotRelayTests
{
    private static Dictionary<string, string?> Settings() => new()
    {
        ["NpcDot:Enabled"] = "true", ["NpcDot:AccountId"] = "bot", ["NpcDot:OwnerId"] = "owner",
        ["NpcDot:Personal:BaseUrl"] = "https://personal.example/",
        ["NpcDot:Personal:ApiKey"] = new string('p', 32),
        ["NpcDot:Personal:SubscriptionId"] = "sub_personal",
        ["NpcDot:GroupEnabled"] = "true", ["NpcDot:GroupIds"] = "allowed",
        ["NpcDot:Group:BaseUrl"] = "https://group.example/",
        ["NpcDot:Group:ApiKey"] = new string('g', 32), ["NpcDot:Group:SubscriptionId"] = "sub_group",
        ["Zalo:CredentialEncryptionKey"] = "test-only-key"
    };

    private static readonly NpcDotEvent Private = new("private", "bot", "owner", "owner", "message1", "Hello Dot");
    private static readonly NpcDotEvent Group = new("group", "bot", "allowed", "member", "message1", "Volleyball rules");

    [Fact]
    public void Routes_fail_closed_and_group_cannot_reuse_personal_dot()
    {
        var values = Settings();
        IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        Assert.Equal("npc-personal", NpcDotRouting.Resolve(Config(), Private)?.Channel);
        Assert.Null(NpcDotRouting.Resolve(Config(), Private with { SenderId = "stranger" }));
        Assert.Null(NpcDotRouting.Resolve(Config(), Private with { ThreadId = "stranger" }));
        Assert.Null(NpcDotRouting.Resolve(Config(), Private with { AccountId = "other" }));
        Assert.Equal("npc-group", NpcDotRouting.Resolve(Config(), Group)?.Channel);
        Assert.Null(NpcDotRouting.Resolve(Config(), Group with { ThreadId = "other" }));
        values["NpcDot:Group:ApiKey"] = values["NpcDot:Personal:ApiKey"];
        Assert.Null(NpcDotRouting.Resolve(Config(), Group));
        values["NpcDot:Group:ApiKey"] = new string('g', 32);
        values["NpcDot:Group:SubscriptionId"] = values["NpcDot:Personal:SubscriptionId"];
        Assert.Null(NpcDotRouting.Resolve(Config(), Group));
        values["NpcDot:Enabled"] = "false";
        Assert.Null(NpcDotRouting.Resolve(Config(), Private));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queue_is_durable_deduplicates_and_delivers_only_to_original_private_chat(bool includeImage)
    {
        var ct = CancellationToken.None;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(Settings()).Build();
        await using (var initial = new VolleyDraftDbContext(options))
        {
            await initial.Database.EnsureCreatedAsync(ct);
            initial.Users.Add(new User { Id = "admin", Email = "npc@example.test" });
            initial.ZaloConnections.Add(new ZaloConnection { AdminUserId = "admin", AccountZaloId = "bot" });
            await initial.SaveChangesAsync(ct);
        }
        var submits = 0;
        var sends = 0;
        var replyReady = false;
        var progressReady = false;
        var wake = new NpcDotWake();
        var sentTexts = new List<string>();
        var sentImages = new List<string>();
        const string imageUrl = "https://upload.wikimedia.org/example.png";
        const string incomingImageUrl = "https://photo.talk.zdn.vn/photo.jpg?token=test";
        var incoming = includeImage ? Private with { ImageUrl = incomingImageUrl } : Private;
        var remote = new DelegateHandler(async request =>
        {
            Assert.Equal("personal.example", request.RequestUri!.Host);
            Assert.Equal(new string('p', 32), request.Headers.Authorization?.Parameter);
            if (request.Method == HttpMethod.Post)
            {
                submits++;
                var payload = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>();
                Assert.Equal("Hello Dot", payload.GetProperty("text").GetString());
                Assert.Equal("npc-personal", payload.GetProperty("channel").GetString());
                var metadata = payload.GetProperty("metadata");
                Assert.Equal("zalo-private", metadata.GetProperty("source").GetString());
                if (includeImage) Assert.Equal(incomingImageUrl, metadata.GetProperty("image_url").GetString());
                else Assert.False(metadata.TryGetProperty("image_url", out _));
                Assert.Equal(64, payload.GetProperty("idempotency_key").GetString()!.Length);
                return Json(new { request_id = "req_1", channel = "npc-personal", subscription_id = "sub_personal" });
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal))
                return Json(new { messages = progressReady && request.RequestUri.Query.Contains("after=0")
                    ? new[] { new { sequence = 7, kind = "progress", request_id = "req_1", channel = "npc-personal", text = "Working" } }
                    : [] });
            return Json(new { request_id = "req_1", channel = "npc-personal", subscription_id = "sub_personal",
                reply_status = replyReady ? "replied" : "pending", delivery_status = "accepted", reply = replyReady ? (includeImage ? "PONG NPC\n![Example image](" + imageUrl + ")" : "PONG NPC") : null });
        });
        var transport = new DelegateHandler(async request =>
        {
            sends++;
            Assert.Equal("/v1/npc-private-messages", request.RequestUri!.AbsolutePath);
            var payload = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            Assert.Equal("owner", payload.GetProperty("threadId").GetString());
            var message = payload.GetProperty("message").GetString()!.TrimEnd();
            if (payload.TryGetProperty("imageSource", out var image) && image.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                sentImages.Add(image.GetString()!);
                Assert.Contains(imageUrl, message);
                message = payload.GetProperty("imageCaption").GetString()!;
            }
            sentTexts.Add(message);
            return Json(new { sent = true, mock = false, messageId = "zalo-receipt" });
        });
        using var http = new HttpClient(transport) { BaseAddress = new Uri("http://localhost:3000/") };
        var zalo = new ZaloBridgeClient(http);
        NpcDotRelay Relay(VolleyDraftDbContext db) => new(db, configuration, new ZaloCredentialProtector(configuration),
            new Factory(remote), zalo, new NpcDotSchema(), wake, NullLogger<NpcDotRelay>.Instance);
        await using (var ingress = new VolleyDraftDbContext(options))
        {
            var relay = Relay(ingress);
            Assert.True(await relay.EnqueueAsync(incoming, ct));
            Assert.True(await wake.WaitAsync(TimeSpan.Zero, ct));
            Assert.True(await relay.EnqueueAsync(incoming, ct));
            Assert.False(await wake.WaitAsync(TimeSpan.Zero, ct));
            Assert.False(await relay.EnqueueAsync(incoming with { Text = "different" }, ct));
            Assert.False(await relay.EnqueueAsync(incoming with { SenderId = "stranger" }, ct));
            Assert.False(await relay.EnqueueAsync(incoming with { ImageUrl = "https://127.0.0.1/image.png" }, ct));
            Assert.False(await relay.EnqueueAsync(Group with { ImageUrl = incomingImageUrl }, ct));
            var row = await ingress.NpcDotJobs.AsNoTracking().SingleAsync(ct);
            Assert.DoesNotContain("Hello Dot", row.TextCipher!);
            Assert.DoesNotContain(incomingImageUrl, row.TextCipher!);
        }
        // Reopen scopes as a service restart would do.
        await using (var worker = new VolleyDraftDbContext(options))
        {
            Assert.True(await Relay(worker).RunOneAsync(ct));
            Assert.True(await Relay(worker).RunOneAsync(ct)); // immediate pending check and acknowledgement
            Assert.Single(sentTexts);
            // The durable due time is in the future; a notification must bypass
            // that delay without changing the job identity or lease.
            var future = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60;
            await worker.NpcDotJobs.ExecuteUpdateAsync(s => s.SetProperty(x => x.NextAt, future), ct);
            Assert.False(await Relay(worker).RunOneAsync(ct));
            progressReady = true;
            wake.Signal(replyChanged: true);
            Assert.True(await Relay(worker).RunOneAsync(ct));
            Assert.Equal(2, sentTexts.Count);
            wake.Signal(replyChanged: true);
            Assert.True(await Relay(worker).RunOneAsync(ct));
            Assert.Equal(2, sentTexts.Count); // duplicate hint does not duplicate progress
        }
        await using (var worker = new VolleyDraftDbContext(options))
        {
            replyReady = true;
            wake.Signal(replyChanged: true);
            Assert.True(await Relay(worker).RunOneAsync(ct));
            Assert.True(await Relay(worker).RunOneAsync(ct));
            if (includeImage) Assert.True(await Relay(worker).RunOneAsync(ct));
            var row = await worker.NpcDotJobs.AsNoTracking().SingleAsync(ct);
            Assert.Equal("done", row.Status);
            Assert.Null(row.TextCipher);
            Assert.Null(row.ReplyCipher);
            Assert.False(await Relay(worker).RunOneAsync(ct));
        }
        Assert.Equal(1, submits);
        Assert.Equal(includeImage ? 4 : 3, sends);
        Assert.Equal(includeImage ? new[] { imageUrl } : Array.Empty<string>(), sentImages);
        var expected = new List<string> { "Mình đã nhận yêu cầu, đang xử lý nhé.", "Working", "PONG NPC" };
        if (includeImage) expected.Add("Example image");
        Assert.Equal(expected, sentTexts);
    }

    [Fact]
    public async Task Wake_coalesces_and_preserves_reply_hint()
    {
        var wake = new NpcDotWake();
        wake.Signal();
        wake.Signal(replyChanged: true);
        Assert.True(await wake.WaitAsync(TimeSpan.Zero, CancellationToken.None));
        Assert.False(await wake.WaitAsync(TimeSpan.Zero, CancellationToken.None));
        Assert.True(wake.TakeRefresh());
        Assert.False(wake.TakeRefresh());
    }

    [Fact]
    public void Chunking_keeps_surrogate_pairs_and_zalo_length_limit()
    {
        var text = new string('a', 1799) + "😀" + new string('b', 2000);
        var parts = NpcDotRelay.SplitReply(text);
        Assert.Equal(text, string.Concat(parts));
        Assert.All(parts, part => Assert.InRange(part.Length, 1, 1800));
    }

    [Fact]
    public void Private_reply_keeps_image_parts_separate_and_limits_attachments()
    {
        const string url = "https://upload.wikimedia.org/example.png";
        const string inline = "data:image/png;base64,aGVsbG8=";
        var parts = NpcDotRelay.SplitPrivateReply($"Hello\n![First]({url})\n![Second]({inline})\n![Third]({url})\n![Fourth]({inline})\nBye");
        Assert.Equal(new[] { url, inline, url }, parts.Where(p => p.ImageSource != null).Select(p => p.ImageSource));
        Assert.Contains(parts, p => p.Text == "Hello\n");
        Assert.Contains(parts, p => p.Text == "First" && p.ImageSource == url);
        Assert.DoesNotContain(parts, p => p.Text.Contains("base64"));
        Assert.Equal("\nBye", parts.Last().Text);
        Assert.Equal(NpcDotRelay.SplitReply("ordinary text"), NpcDotRelay.SplitPrivateReply("ordinary text").Select(p => p.Text));
    }

    [Fact]
    public void Explicit_image_reply_can_carry_a_compressed_file_beyond_the_old_text_limit()
    {
        var source = "data:image/png;base64," + new string('A', 240000);
        var parts = NpcDotRelay.SplitPrivateReply($"![Actual image]({source})");
        var part = Assert.Single(parts);
        Assert.Equal(source, part.ImageSource);
        Assert.Equal("Actual image", part.Text);
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    private sealed class DelegateHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
