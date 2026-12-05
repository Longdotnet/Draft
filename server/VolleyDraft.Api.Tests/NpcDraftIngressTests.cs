using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VolleyDraft.Api.Contracts;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;
using VolleyDraft.Api.Services;
using Xunit;

namespace VolleyDraft.Api.Tests;

public sealed class NpcDraftIngressTests
{
    private static ZaloIncomingMessageEvent Original(string text, string message = "m1", string sender = "actor", string group = "group") =>
        new("bot", "bot", group, message, sender, "Test actor", text,
            text.StartsWith("@Bott ") ? [new ZaloBridgeMention("bot", 0, 5)] : [],
            text.StartsWith("@Bott "), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private static NpcDotEvent Turn(ZaloIncomingMessageEvent original) =>
        new("group", original.AccountId, original.GroupId, original.SenderId, original.MessageId, original.Content, Original: original);

    [Theory]
    [InlineData("@Bott thu tiền 22k/người ngày 01/12", "settlement")]
    [InlineData("@Bott xác minh DEMO12", "settlement")]
    [InlineData("Bott ơi, thu tiền 22k/người", "settlement")]
    [InlineData("@Bott danh sách đóng tiền", "settlement")]
    [InlineData("@Bott tổng kết tiền", "settlement")]
    [InlineData("@Bott tạo website 12/12", "auto-entry")]
    [InlineData("@Bott 1", "legacy")]
    [InlineData("@Bott 2", "legacy")]
    [InlineData("@Bott 3", "legacy")]
    [InlineData("@Bott 4", "legacy")]
    [InlineData("@Bott 5", "legacy")]
    [InlineData("@Bott 6", "legacy")]
    [InlineData("@Bott 7", "legacy")]
    [InlineData("@Bott 8", "legacy")]
    [InlineData("@Bott 9", "legacy")]
    [InlineData("@Bott 10", "legacy")]
    [InlineData("@Bott 11", "legacy")]
    [InlineData("@Bott 12", "legacy")]
    [InlineData("@Bott QR thanh toán", "legacy")]
    [InlineData("@Bott tự draft", "legacy")]
    [InlineData("@Bott draft đi", "legacy")]
    [InlineData("@Bott draft đi T7 05/12", "legacy")]
    [InlineData("@Bott xác nhận draft", "legacy")]
    [InlineData("@Bott draft lại", "legacy")]
    [InlineData("@Bott danh sách team", "legacy")]
    [InlineData("@Bott đồng bộ vote", "legacy")]
    [InlineData("@Bott lịch sử thao tác", "legacy")]
    [InlineData("@Bott hoàn tác", "legacy")]
    [InlineData("@Bott vào danh sách chờ", "legacy")]
    [InlineData("@Bott ai chưa vote", "legacy")]
    [InlineData("Bott ơi tìm video mèo", null)]
    [InlineData("@Bott tạo poll", null)]
    [InlineData("@Bott tìm ảnh vị trí mặt trăng", null)]
    [InlineData("@Bott tìm video hướng dẫn draft lại", null)]
    [InlineData("@Bott tạo poll thu tiền 22k", null)]
    [InlineData("@Bott mấy giờ ở London", null)]
    [InlineData("@Bott hello", null)]
    [InlineData("/npc ping", null)]
    [InlineData("thu tiền 22k/người", null)]
    public void Domain_commands_and_conversation_have_distinct_owners(string text, string? expected)
    {
        var original = Original(text);
        var turn = Turn(original);
        Assert.Equal(expected, NpcDraftIngress.DirectOwner(NpcDraftIngress.Address(original, turn), turn));
    }

    [Theory]
    [InlineData("tự draft",true)]
    [InlineData("danh sách team",true)]
    [InlineData("ảnh đội hình",true)]
    [InlineData("các trận sắp tới",true)]
    [InlineData("địa điểm sân",true)]
    [InlineData("T4 còn ai thiếu thông tin hồ sơ?",true)]
    [InlineData("lịch sử thao tác",true)]
    [InlineData("xem danh sách chờ",true)]
    [InlineData("đồng bộ tới đâu rồi?",true)]
    [InlineData("vào danh sách chờ",false)]
    [InlineData("hoàn tác",false)]
    [InlineData("11",false)]
    [InlineData("draft đi T7 05/12",false)]
    [InlineData("9 T7",false)]
    [InlineData("10",false)]
    [InlineData("draft lại",false)]
    [InlineData("tui không muốn chung team với To An nữa",false)]
    public void Dot_owns_only_migrated_natural_intents(string question,bool expected)
        =>Assert.Equal(expected,NpcDraftIngress.SupportsDotDomainIntent(question));

    [Theory]
    [InlineData("tạo đi", true)]
    [InlineData("đúng vậy tạo đi", true)]
    [InlineData("xác nhận tạo website", true)]
    [InlineData("tạo video", false)]
    [InlineData("tạo poll", false)]
    [InlineData("đừng tạo", false)]
    [InlineData("tạo đi ngày 7/12 khác", false)]
    public void Website_approval_is_not_any_sentence_containing_create(string text, bool expected) =>
        Assert.Equal(expected, NpcDraftIngress.IsExplicitWebsiteApproval(text));

    [Fact]
    public void Native_envelope_must_match_actor_group_and_message_and_codes_are_redacted()
    {
        var original = Original("@Bott xác minh DEMO12");
        var turn = Turn(original);
        Assert.True(NpcDraftIngress.MatchesEnvelope(turn, original));
        Assert.False(NpcDraftIngress.MatchesEnvelope(turn with { SenderId = "someone" }, original));
        Assert.False(NpcDraftIngress.MatchesEnvelope(turn with { ThreadId = "other" }, original));
        Assert.False(NpcDraftIngress.MatchesEnvelope(turn with { MessageId = "other" }, original));
        Assert.False(NpcDraftIngress.MatchesEnvelope(turn with { AccountId = "other" }, original));
        Assert.DoesNotContain("DEMO12", NpcDraftIngress.RedactVerificationCode(original.Content));
    }

    [Fact]
    public async Task Dot_job_and_domain_dispatch_have_durable_exclusive_ownership()
    {
        await using var sqlite = new SqliteConnection("Data Source=:memory:");
        await sqlite.OpenAsync();
        await using var db = new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(sqlite).Options);
        await db.Database.EnsureCreatedAsync();
        var admin = new User { Id = "admin", Email = "test@example.test", DisplayName = "Admin", PasswordHash = "test" };
        db.Users.Add(admin);
        db.ZaloConnections.Add(new ZaloConnection { Id = "connection", AdminUserId = admin.Id, AccountZaloId = "bot", DisplayName = "Bott", EncryptedCredentials = "test", Status = ZaloConnectionStatus.Connected });
        await db.SaveChangesAsync();
        await new ZaloAutoSessionStore(db).EnsureAsync();
        var now = DateTimeOffset.UtcNow.ToString("O");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ZaloTrackedGroups" ("Id","AdminUserId","ZaloConnectionId","GroupId","GroupName","CreatedAt","UpdatedAt")
            VALUES ('tracked','admin','connection','group','test group',{now},{now})
            """);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["NpcDot:Enabled"] = "true", ["NpcDot:HostEnabled"] = "true", ["NpcDot:AccountId"] = "bot",
            ["NpcDot:OwnerId"] = "actor", ["NPC_DOT_API_KEY"] = new string('x',32),
            ["Zalo:CredentialEncryptionKey"] = "test-only-key"
        }).Build();
        var handler = new FakeProvider();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:3000/") };
        var bridge = new ZaloBridgeClient(http);
        var protector = new ZaloCredentialProtector(config);
        var schema = new NpcDotSchema(); var wake = new NpcDotWake();
        var relay = new NpcDotRelay(db, config, protector, new Factory(http), bridge, schema, wake, NullLogger<NpcDotRelay>.Instance);
        var overbook = new ZaloOverbookService(db, bridge, protector, null!, null!, config, NullLogger<ZaloOverbookService>.Instance);
        var coordinator = new ZaloInboundCoordinator(db, overbook, null!, NullLogger<ZaloInboundCoordinator>.Instance);
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton(db).AddSingleton<IConfiguration>(config).AddSingleton<IHttpClientFactory>(new Factory(http))
            .AddSingleton(bridge).AddSingleton(protector).BuildServiceProvider();
        var ingress = new NpcDraftIngress(db, config, schema, relay, wake, coordinator, overbook, services, NullLogger<NpcDraftIngress>.Instance);
        var ordinary = Original("@Bott hello", "chat");
        Assert.True(await ingress.RouteAsync(Turn(ordinary), default));
        Assert.True(await ingress.RouteAsync(Turn(ordinary), default));
        Assert.Single(await db.NpcDotJobs.AsNoTracking().ToListAsync());
        Assert.True(await ingress.SuppressesLegacyAsync(ordinary, default));
        Assert.Equal("npc_routed", (await db.ZaloGroupMessages.AsNoTracking().SingleAsync(m => m.MessageId == "chat")).ReplyOutcome);
        var settlement = Original("@Bott thu tiền 22k/người", "settlement");
        Assert.True(await ingress.RouteAsync(Turn(settlement), default));
        Assert.True(await ingress.RouteAsync(Turn(settlement), default));
        Assert.Single(await db.NpcDotJobs.AsNoTracking().ToListAsync());
        Assert.Single(handler.Replies);
        Assert.Contains("mở sổ tiền", handler.Replies[0]);
        Assert.Equal("pre_route_handled", (await db.ZaloGroupMessages.AsNoTracking().SingleAsync(m => m.MessageId == "settlement")).ReplyOutcome);
        Assert.True(await ingress.SuppressesLegacyAsync(settlement, default));
        var consumed = await ingress.ConsumedIdsAsync("bot", "group", new[] { ("actor", "chat"), ("actor", "settlement"), ("actor", "unknown") }, default);
        Assert.Equal(2, consumed.Count);
        Assert.False(await ingress.SuppressesLegacyAsync(Original("hello", "chat", group: "other"), default));

        var store = new ZaloAutoSessionConversationStore(db);
        var expired = await store.CreateIfMissingAsync(new ZaloAutoSessionConversationData
        {
            ProposalId = "old-proposal", TrackedGroupId = "tracked", GroupId = "group", PollId = "old-poll",
            ActiveOrganizerId = "actor", OriginalOrganizerId = "actor", State = ZaloAutoSessionConversationState.Expired,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1), PreviewMessageId = "old-preview", CurrentBotMessageId = "old-preview"
        });
        await store.AddTurnAsync(expired.Id, "old-preview", "Bot", "bot", "Bott", "preview", "Preview", "system", 1);
        var active = await store.CreateIfMissingAsync(new ZaloAutoSessionConversationData
        {
            ProposalId = "new-proposal", TrackedGroupId = "tracked", GroupId = "group", PollId = "new-poll",
            ActiveOrganizerId = "actor", OriginalOrganizerId = "actor", State = ZaloAutoSessionConversationState.PreviewSent,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), PreviewMessageId = "new-preview", CurrentBotMessageId = "new-preview"
        });
        Assert.True(await NpcDraftIngress.HasAutoSessionAnchorAsync(db, "bot", "group", "old-preview", default));
        Assert.False(await NpcDraftIngress.HasAutoSessionAnchorAsync(db, "other-account", "group", "old-preview", default));
        var quote = new ZaloBridgeMessageQuote("old-preview", "bot", "Bott", "preview", "text", null, null);
        var confirmation = Original("@Bott đúng vậy tạo đi", "confirmation") with { Quote = quote };
        Assert.True(await ingress.RouteAsync(Turn(confirmation), default));
        Assert.True(await ingress.RouteAsync(Turn(confirmation), default));
        Assert.Equal(2, handler.Replies.Count);
        Assert.Contains("hết hạn", handler.Replies[1]);
        Assert.Empty(await db.MatchSessions.ToListAsync());
        Assert.Equal(ZaloAutoSessionConversationState.Expired, (await store.GetByIdAsync(expired.Id))!.State);
        Assert.Equal(ZaloAutoSessionConversationState.PreviewSent, (await store.GetByIdAsync(active.Id))!.State);
        Assert.Single(await db.NpcDotJobs.AsNoTracking().ToListAsync());

        config["NpcDot:DraftDomainWritesEnabled"]="true";
        var read = Original("@Bott các trận sắp tới", "read");
        Assert.True(await ingress.RouteAsync(Turn(read), default));
        Assert.True(await ingress.RouteAsync(Turn(read), default));
        Assert.Equal(2,await db.NpcDotJobs.AsNoTracking().CountAsync());
        Assert.Equal(2,handler.Replies.Count);
        Assert.Equal("npc_routed",(await db.ZaloGroupMessages.AsNoTracking().SingleAsync(m=>m.MessageId=="read")).ReplyOutcome);

        // An existing Dot preview is the owner even if the reply looks like
        // a settlement command; a non-confirmation must never become a commit.
        var source=await db.NpcDotJobs.AsNoTracking().SingleAsync(j=>j.MessageId=="chat");
        var proposalId=new string('a',64);
        var emptyPlan="{}";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "NpcDraftProposals" ("Id","JobId","Kind","SessionId","PlanJson","ExpiresAt","Status","PromptMessageId")
            VALUES ({proposalId},{source.Id},'share_slot','test-session',{emptyPlan},{DateTimeOffset.UtcNow.ToUnixTimeSeconds()+300},'pending','dot-preview')
            """);
        var anchored=Original("@Bott thu tiền 22k/người","dot-anchor") with
            { Quote=new ZaloBridgeMessageQuote("dot-preview","bot","Bott","preview","text",null,null) };
        Assert.True(await ingress.RouteAsync(Turn(anchored),default));
        Assert.Equal(3,await db.NpcDotJobs.AsNoTracking().CountAsync());
        Assert.Equal(2,handler.Replies.Count);
        Assert.Equal("npc_routed",(await db.ZaloGroupMessages.AsNoTracking().SingleAsync(m=>m.MessageId=="dot-anchor")).ReplyOutcome);
        Assert.Empty(await db.Database.SqlQuery<string>($"""
            SELECT "Id" AS "Value" FROM "NpcDraftProposals" WHERE "Id"={proposalId} AND "ConfirmJobId" IS NOT NULL
            """).ToListAsync());
    }

    private sealed class Factory(HttpClient client) : IHttpClientFactory { public HttpClient CreateClient(string name) => client; }
    private sealed class FakeProvider : HttpMessageHandler
    {
        public List<string> Replies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            Replies.Add(body.GetProperty("message").GetString()!);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { sent = true, mock = true, messageId = "receipt" }) };
        }
    }
}
