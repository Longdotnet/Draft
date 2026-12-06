using System.Net;
using System.Diagnostics;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;
using VolleyDraft.Api.Services;
using Xunit;
using Xunit.Abstractions;

namespace VolleyDraft.Api.Tests;

public sealed class NpcDotRelayTests(ITestOutputHelper output)
{
    private static Dictionary<string, string?> Settings() => new()
    {
        ["NpcDot:Enabled"] = "true", ["NpcDot:AccountId"] = "bot", ["NpcDot:OwnerId"] = "owner",
        ["NpcDot:Personal:BaseUrl"] = "https://personal.example/",
        ["NpcDot:Personal:ApiKey"] = new string('p', 32),
        ["NpcDot:Personal:SubscriptionId"] = "sub_personal",
        ["NpcDot:GroupEnabled"] = "true", ["NpcDot:GroupIds"] = "allowed",
        ["NpcDot:DynamicAccess"] = "false",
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

    [Fact]
    public async Task Embedded_group_conversion_blocks_personal_ai_and_uses_only_group_channel()
    {
        var ct = CancellationToken.None;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options;
        var values = Settings();
        values["NpcDot:HostEnabled"] = "true";
        values["NPC_DOT_API_KEY"] = new string('x', 32);
        values["NpcDot:GroupEnabled"] = "false";
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        Assert.True(NpcDotRouting.GroupOnly(config));
        Assert.Equal(NpcDotRouting.LocalPrivateChannel, NpcDotRouting.Resolve(config, Private)?.Channel);
        Assert.Null(NpcDotRouting.Resolve(config, Group));
        var group = Group with { SenderId = "owner" };
        var route = NpcDotRouting.Resolve(config, group);
        Assert.Equal("npc-group", route?.Channel);
        Assert.Null(route?.SubscriptionId);
        Assert.Equal("http://127.0.0.1:8765/", route?.BaseUrl.AbsoluteUri);
        await using var db = new VolleyDraftDbContext(options);
        await db.Database.EnsureCreatedAsync(ct);
        db.Users.Add(new User { Id = "admin", Email = "converted@example.test" });
        db.ZaloConnections.Add(new ZaloConnection { AdminUserId = "admin", AccountZaloId = "bot" });
        await db.SaveChangesAsync(ct);
        var calls = 0;
        var subscription = "sub_" + new string('a', 64);
        var subscribed = false;
        DateTimeOffset? replyTimestamp=null;
        var remote = new DelegateHandler(async request =>
        {
            calls++;
            Assert.Equal("127.0.0.1", request.RequestUri!.Host);
            Assert.Equal(new string('x', 32), request.Headers.Authorization?.Parameter);
            if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
                Assert.Equal("npc-group", body.GetProperty("channel").GetString());
                Assert.Equal(System.Text.Json.JsonValueKind.Null, body.GetProperty("subscription_id").ValueKind);
                if (body.GetProperty("text").GetString() == "làm lại coi đc k")
                    Assert.Equal("req_converted", body.GetProperty("metadata").GetProperty("previous_request_id").GetString());
                else Assert.Equal(group.Text, body.GetProperty("text").GetString());
                if (!subscribed) return new HttpResponseMessage(HttpStatusCode.Conflict);
                return Json(new {request_id="req_converted",channel="npc-group",subscription_id=subscription});
            }
            return Json(new {request_id="req_converted",channel="npc-group",subscription_id=subscription,
                reply_status="replied",delivery_status="accepted",reply="Group reply",replied_at=replyTimestamp});
        });
        var sent = new List<string>();
        using var provider = new HttpClient(new DelegateHandler(async request =>
        {
            var body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            sent.Add(body.GetProperty("message").GetString()!);
            return Json(new {sent=true,mock=false,messageId="receipt-"+sent.Count});
        })) {BaseAddress=new Uri("http://localhost:3000/")};
        var relay = new NpcDotRelay(db, config, new ZaloCredentialProtector(config), new Factory(remote),
            new ZaloBridgeClient(provider), new NpcDotSchema(), new NpcDotWake(), NullLogger<NpcDotRelay>.Instance);
        Assert.True(await relay.EnqueueAsync(Private with { Text="Private secret text" }, ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.Equal(0,calls);
        Assert.Contains("NPC hiện phục vụ group", Assert.Single(sent));
        Assert.True(await relay.EnqueueAsync(group, ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.Contains("không chuyển sang AI khác",sent.Last());
        subscribed = true;
        Assert.True(await relay.EnqueueAsync(group with {MessageId="after-subscription"}, ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.Equal(3,calls);
        Assert.Equal(3,sent.Count);
        Assert.Equal("Group reply",sent.Last());
        var follow = group with { MessageId="follow-up", Text="làm lại coi đc k", Continuation=true };
        Assert.False(await relay.EnqueueAsync(follow with { ThreadId="other-group" },ct));
        Assert.False(await relay.EnqueueAsync(follow with { SenderId="stranger" },ct));
        Assert.True(await relay.EnqueueAsync(follow,ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.Equal(5,calls);
        Assert.Equal(4,sent.Count);
        await db.Database.ExecuteSqlRawAsync("UPDATE \"NpcDotConversationLeases\" SET \"ExpiresAt\"=0",ct);
        Assert.False(await relay.EnqueueAsync(follow with { MessageId="expired-follow" },ct));
        // A reply committed before the turn deadline must not be discarded just
        // because the relay's final poll was delayed. A genuinely late reply
        // is still rejected and no new model turn is submitted.
        async Task CheckDeadline(string messageId,bool timely)
        {
            Assert.True(await relay.EnqueueAsync(group with {MessageId=messageId},ct));
            Assert.True(await relay.RunOneAsync(ct));
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            replyTimestamp=DateTimeOffset.FromUnixTimeSeconds(now-(timely?30:1));
            await db.NpcDotJobs.Where(j=>j.MessageId==messageId).ExecuteUpdateAsync(s=>s
                .SetProperty(j=>j.CreatedAt,now-190).SetProperty(j=>j.NextAt,now),ct);
            var before=calls;
            Assert.True(await relay.RunOneAsync(ct));
            Assert.True(await relay.RunOneAsync(ct));
            Assert.Equal(before+1,calls);
            if(timely)Assert.Equal("Group reply",sent.Last());
            else Assert.Contains("không chuyển sang AI khác",sent.Last());
        }
        await CheckDeadline("timely-reply-delayed-poll",true);
        await CheckDeadline("late-reply-rejected",false);
    }

    [Fact]
    public async Task Same_actor_in_multiple_groups_has_independent_context_and_reply_destinations()
    {
        var ct = CancellationToken.None;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db = new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var values = Settings();
        values["NpcDot:HostEnabled"] = "true";
        values["NPC_DOT_API_KEY"] = new string('x', 32);
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        db.Users.Add(new User { Id = "admin", Email = "multigroup@example.test" });
        db.ZaloConnections.Add(new ZaloConnection { AdminUserId = "admin", AccountZaloId = "bot" });
        await db.SaveChangesAsync(ct);
        var scopeA = NpcDotRouting.Hash("bot", "group-a");
        var scopeB = NpcDotRouting.Hash("bot", "group-b");
        var reqA = "req_" + new string('a', 32);
        var reqB = "req_" + new string('b', 32);
        var reqFollowA = "req_" + new string('c', 32);
        var reqFollowB = "req_" + new string('d', 32);
        var subscription = "sub_" + new string('e', 64);
        var replies = new Dictionary<string, string>();
        var destinations = new List<(string Group, string Text)>();
        var submissions = new HashSet<string>();
        var remote = new DelegateHandler(async request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
                var meta = body.GetProperty("metadata");
                var scope = meta.GetProperty("group_scope").GetString();
                var group = scope == scopeA ? "group-a" : "group-b";
                Assert.Contains(scope, new[] { scopeA, scopeB });
                Assert.Equal(NpcDotRouting.Hash("bot", group, "owner"), meta.GetProperty("actor_scope").GetString());
                Assert.Equal("super_admin", meta.GetProperty("actor_role").GetString());
                Assert.True(submissions.Add(body.GetProperty("idempotency_key").GetString()!));
                Assert.Equal("npc-group", body.GetProperty("channel").GetString());
                Assert.Equal(System.Text.Json.JsonValueKind.Null, body.GetProperty("subscription_id").ValueKind);
                var follow = body.GetProperty("text").GetString() == "làm lại";
                var first = group == "group-a" ? reqA : reqB;
                if (follow) Assert.Equal(first, meta.GetProperty("previous_request_id").GetString());
                else Assert.False(meta.TryGetProperty("previous_request_id", out _));
                var id = follow ? group == "group-a" ? reqFollowA : reqFollowB : first;
                replies.Add(id, group + (follow ? " follow" : " first"));
                return Json(new { request_id = id, channel = "npc-group", subscription_id = subscription });
            }
            var requestId = request.RequestUri!.Segments.Last();
            return Json(new { request_id = requestId, channel = "npc-group", subscription_id = subscription,
                reply_status = "replied", delivery_status = "accepted", reply = replies[requestId] });
        });
        using var provider = new HttpClient(new DelegateHandler(async request =>
        {
            var body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            destinations.Add((body.GetProperty("groupId").GetString()!, body.GetProperty("message").GetString()!));
            return Json(new { sent = true, mock = false, messageId = "receipt-" + destinations.Count });
        })) { BaseAddress = new Uri("http://localhost:3000/") };
        var relay = new NpcDotRelay(db, config, new ZaloCredentialProtector(config), new Factory(remote),
            new ZaloBridgeClient(provider), new NpcDotSchema(), new NpcDotWake(), NullLogger<NpcDotRelay>.Instance);
        var a = new NpcDotEvent("group", "bot", "group-a", "owner", "same-msg-id", "hello");
        var b = a with { ThreadId = "group-b" };
        Assert.True(await relay.EnqueueAsync(a, ct));
        Assert.True(await relay.EnqueueAsync(b, ct));
        for (var i = 0; i < 6; i++) Assert.True(await relay.RunOneAsync(ct));
        Assert.False(await relay.RunOneAsync(ct));
        Assert.True(await relay.EnqueueAsync(a with { MessageId = "follow", Text = "làm lại", Continuation = true }, ct));
        Assert.True(await relay.EnqueueAsync(b with { MessageId = "follow", Text = "làm lại", Continuation = true }, ct));
        for (var i = 0; i < 6; i++) Assert.True(await relay.RunOneAsync(ct));
        Assert.False(await relay.RunOneAsync(ct));
        Assert.Equal(4, submissions.Count);
        Assert.Equal(4, destinations.Count);
        Assert.All(destinations, sent => Assert.StartsWith(sent.Group + " ", sent.Text));
        Assert.Contains(("group-a", "group-a follow"), destinations);
        Assert.Contains(("group-b", "group-b follow"), destinations);
        Assert.Equal(4, await db.NpcDotJobs.CountAsync(j => j.Status == "done" && j.LastError == null, ct));
    }

    [Theory]
    [InlineData("created",true)]
    [InlineData("uncertain",true)]
    [InlineData("rejected",true)]
    [InlineData("created",false)]
    public async Task Conversation_receipts_and_recovery_are_scoped_pinned_and_not_replayed(string outcome,bool failedReply)
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options=new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options;
        await using var db=new VolleyDraftDbContext(options);
        await db.Database.EnsureCreatedAsync(ct);
        var settings=Settings();settings["NpcDot:HostEnabled"]="true";settings["NPC_DOT_API_KEY"]=new string('x',32);
        var config=new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var schema=new NpcDotSchema();
        db.Users.Add(new User{Id="admin",Email="conversation@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{AdminUserId="admin",AccountZaloId="bot"});
        await db.SaveChangesAsync(ct);await schema.EnsureAsync(db,ct);
        var firstId="req_"+new string('a',32);
        var followId="req_"+new string('b',32);
        var freshId="req_"+new string('c',32);
        var sub="sub_"+new string('d',64);
        var submissions=new List<System.Text.Json.JsonElement>();
        using var remote=new DelegateHandler(async request=>{
            if(request.Method==HttpMethod.Post)
            {
                var payload=await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
                submissions.Add(payload);
                var text=payload.GetProperty("text").GetString();
                var id=text=="first poll"?firstId:text=="làm tiếp đi"?followId:freshId;
                return Json(new{request_id=id,channel="npc-group",subscription_id=sub});
            }
            var req=request.RequestUri!.Segments.Last();
            var fail=req==firstId&&failedReply;
            return Json(new{request_id=req,channel="npc-group",subscription_id=sub,
                reply_status=fail?"expired":"replied",delivery_status=fail?"failed":"accepted",
                reply=fail?null:"Chọn bước tiếp theo nhé.",
                conversation_state=new{phase="awaiting_input"}});
        });
        int pollCalls=0, sends=0;
        using var provider=new HttpClient(new DelegateHandler(async request=>{
            if(request.RequestUri!.AbsolutePath=="/v1/npc-group-polls")
            {
                pollCalls++;
                if(outcome=="uncertain")throw new HttpRequestException("unknown provider outcome");
                return Json(new{created=outcome=="created",mock=false,pollId=outcome=="created"?"12345":null});
            }
            var payload=await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            Assert.Equal("allowed",payload.GetProperty("groupId").GetString());
            sends++;
            return Json(new{sent=true,mock=false,messageId="receipt-"+sends});
        })){BaseAddress=new Uri("http://localhost:3000/")};
        var zalo=new ZaloBridgeClient(provider);
        NpcDotRelay Relay(VolleyDraftDbContext context)=>new(context,config,new ZaloCredentialProtector(config),
            new Factory(remote),zalo,schema,new NpcDotWake(),NullLogger<NpcDotRelay>.Instance);
        var input=Group with{SenderId="owner",MessageId="first",Text="first poll"};
        var relay=Relay(db);
        Assert.True(await relay.EnqueueAsync(input,ct));
        Assert.True(await relay.RunOneAsync(ct));
        var poll=new NpcPollAction(db,config,schema,zalo,NullLogger<NpcPollAction>.Instance);
        var action=new NpcPollActionRequest(firstId,"Sân thứ 7",["UTE","SVH"]);
        Assert.Equal(outcome,(await poll.ExecuteAsync(action,ct)).Status);
        var follow=input with{MessageId="follow",Text="làm tiếp đi",Continuation=true};
        Assert.True(await relay.EnqueueAsync(follow,ct)); // previous job still active
        Assert.False(await relay.EnqueueAsync(follow with{ThreadId="other"},ct));
        Assert.False(await relay.EnqueueAsync(follow with{SenderId="ungranted"},ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.True(await relay.RunOneAsync(ct));
        if(!failedReply)
        {
            var expiry=await db.Database.SqlQuery<long>($"SELECT \"ExpiresAt\" AS \"Value\" FROM \"NpcDotConversationLeases\"").SingleAsync(ct);
            Assert.InRange(expiry-DateTimeOffset.UtcNow.ToUnixTimeSeconds(),850,900);
        }
        await using(var reopened=new VolleyDraftDbContext(options))
        {
            Assert.True(await Relay(reopened).RunOneAsync(ct)); // restart at next turn
        }
        var metadata=submissions[1].GetProperty("metadata");
        Assert.Equal(firstId,metadata.GetProperty("previous_request_id").GetString());
        Assert.Equal(failedReply?"failed":"delivered",metadata.GetProperty("previous_turn_status").GetString());
        var evidence=Assert.Single(metadata.GetProperty("previous_actions").EnumerateArray());
        Assert.Equal("create_poll",evidence.GetProperty("action").GetString());
        Assert.Equal(outcome,evidence.GetProperty("status").GetString());
        if(outcome=="created")Assert.Equal("12345",evidence.GetProperty("receipt_id").GetString());
        else Assert.False(evidence.TryGetProperty("receipt_id",out _));
        var second=await poll.ExecuteAsync(action with{RequestId=followId},ct);
        Assert.Equal(outcome=="created"?"conflict":outcome,second.Status);
        Assert.Equal(outcome=="rejected"?2:1,pollCalls);
        var followJob=await db.NpcDotJobs.AsNoTracking().SingleAsync(x=>x.RequestId==followId,ct);
        var pinned=await NpcConversationContext.ReadPinAsync(db,followJob.Id,ct);
        Assert.NotNull(pinned);
        Assert.True(pinned!.Continuation);
        Assert.Equal(firstId,pinned.PreviousRequestId);
        Assert.Equal(pinned,await NpcConversationContext.ResolveAsync(db,followJob,true,ct),
            new ConversationPinComparer());
        Assert.True(await relay.RunOneAsync(ct));
        Assert.True(await relay.RunOneAsync(ct));
        // Explicit new requests can create a new poll; continuation is not a global ban.
        Assert.True(await relay.EnqueueAsync(input with{MessageId="fresh",Text="new poll"},ct));
        Assert.True(await relay.RunOneAsync(ct));
        var before=pollCalls;
        Assert.Equal(outcome,(await poll.ExecuteAsync(action with{RequestId=freshId},ct)).Status);
        Assert.Equal(before+1,pollCalls);
    }

    private sealed class ConversationPinComparer : IEqualityComparer<NpcConversationContext.Pin>
    {
        public bool Equals(NpcConversationContext.Pin? a,NpcConversationContext.Pin? b)=>
            a?.PreviousRequestId==b?.PreviousRequestId && a?.PreviousStatus==b?.PreviousStatus &&
            a?.Continuation==b?.Continuation && a?.Legacy==b?.Legacy &&
            (a?.Actions??[]).SequenceEqual(b?.Actions??[]);
        public int GetHashCode(NpcConversationContext.Pin value)=>value.PreviousRequestId?.GetHashCode()??0;
    }

    [Fact]
    public async Task Queued_followup_after_unsubmitted_failure_never_reaches_dot_without_context()
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db=new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var values=Settings();values["NpcDot:HostEnabled"]="true";values["NPC_DOT_API_KEY"]=new string('x',32);
        var config=new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        db.Users.Add(new User{Id="admin",Email="failed-follow@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{AdminUserId="admin",AccountZaloId="bot"});
        await db.SaveChangesAsync(ct);
        int submits=0,sends=0;
        using var remote=new DelegateHandler(_=>{submits++;return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));});
        using var provider=new HttpClient(new DelegateHandler(_=>{sends++;return Task.FromResult(Json(new{sent=true,mock=false,messageId="receipt-"+sends}));}))
            {BaseAddress=new Uri("http://localhost:3000/")};
        var relay=new NpcDotRelay(db,config,new ZaloCredentialProtector(config),new Factory(remote),
            new ZaloBridgeClient(provider),new NpcDotSchema(),new NpcDotWake(),NullLogger<NpcDotRelay>.Instance);
        var first=Group with{SenderId="owner",MessageId="first"};
        Assert.True(await relay.EnqueueAsync(first,ct));
        Assert.True(await relay.EnqueueAsync(first with{MessageId="follow",Text="làm tiếp đi",Continuation=true},ct));
        for(int i=0;i<4;i++)Assert.True(await relay.RunOneAsync(ct));
        Assert.False(await relay.RunOneAsync(ct));
        Assert.Equal(1,submits);
        Assert.Equal(2,sends);
        Assert.Equal("conversation_context_unavailable",await db.NpcDotJobs.AsNoTracking().Where(x=>x.MessageId=="follow").Select(x=>x.LastError).SingleAsync(ct));
        Assert.False(await relay.EnqueueAsync(first with{MessageId="later",Text="làm tiếp đi",Continuation=true},ct));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Queue_is_durable_deduplicates_and_delivers_only_to_original_private_chat(bool includeImage, bool includeSticker)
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
            initial.ZaloConnections.Add(new ZaloConnection { AdminUserId = "admin", AccountZaloId = "bot",
                EncryptedCredentials = new ZaloCredentialProtector(configuration).Protect("{}") });
            await initial.SaveChangesAsync(ct);
        }
        var submits = 0;
        var sends = 0;
        var replyReady = false;
        var progressReady = false;
        var wake = new NpcDotWake();
        var sentTexts = new List<string>();
        var sentImages = new List<string>();
        var sentStickers = new List<string>();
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
                reply_status = replyReady ? "replied" : "pending", delivery_status = "accepted", reply = replyReady ? (includeImage ? "PONG NPC\n![Example image](" + imageUrl + ")" : "PONG NPC") + (includeSticker ? "\n[sticker:cheer]" : "") : null });
        });
        var transport = new DelegateHandler(async request =>
        {
            sends++;
            var payload = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            Assert.Equal("owner", payload.GetProperty("threadId").GetString());
            if (request.RequestUri!.AbsolutePath == "/v1/npc-private-stickers")
            {
                sentStickers.Add(payload.GetProperty("reaction").GetString()!);
                return Json(new { sent = true, mock = false, messageId = "sticker-receipt" });
            }
            Assert.Equal("/v1/npc-private-messages", request.RequestUri!.AbsolutePath);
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
            if (includeSticker) Assert.True(await Relay(worker).RunOneAsync(ct));
            var row = await worker.NpcDotJobs.AsNoTracking().SingleAsync(ct);
            Assert.Equal("done", row.Status);
            Assert.Null(row.TextCipher);
            Assert.Null(row.ReplyCipher);
            Assert.False(await Relay(worker).RunOneAsync(ct));
        }
        Assert.Equal(1, submits);
        Assert.Equal(3 + (includeImage ? 1 : 0) + (includeSticker ? 1 : 0), sends);
        Assert.Equal(includeSticker ? new[] { "cheer" } : Array.Empty<string>(), sentStickers);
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

    [Fact]
    public async Task Group_pilot_checks_live_uid_grants_and_never_calls_personal_dot()
    {
        var ct = CancellationToken.None;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options;
        var values = Settings();
        values["NpcDot:DynamicAccess"] = "true";
        values["NpcDot:GroupEnabled"] = "false";
        values["NpcDot:StrictGroup"] = "false";
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        await using var db = new VolleyDraftDbContext(options);
        await db.Database.EnsureCreatedAsync(ct);
        db.Users.Add(new User { Id = "admin", Email = "pilot@example.test" });
        db.ZaloConnections.Add(new ZaloConnection { AdminUserId = "admin", AccountZaloId = "bot" });
        await db.SaveChangesAsync(ct);
        var schema = new NpcDotSchema();
        await schema.EnsureAsync(db, ct);
        var access = new NpcDotAccess(db, config);
        var sent = new List<string>();
        var remoteCalls = 0;
        using var provider = new HttpClient(new DelegateHandler(async request =>
        {
            if(request.RequestUri!.AbsolutePath=="/v1/npc-group-actions")
            {
                var directoryRequest=await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
                Assert.Equal("permission_directory",directoryRequest.GetProperty("action").GetString());
                Assert.Equal("new-group",directoryRequest.GetProperty("groupId").GetString());
                return Json(new {status="ok",data=new {
                    members=new[]{new{uid="owner",name="Người quản trị"},new{uid="123456",name="Pin"},
                        new{uid="234567",name="Fun"},new{uid="345678",name="Long"}},
                    complete=true,leaders=new[]{"owner","234567","345678"},rolesVerified=true}});
            }
            Assert.Equal("/v1/group-messages", request.RequestUri!.AbsolutePath);
            var payload = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            Assert.Equal("new-group", payload.GetProperty("groupId").GetString());
            sent.Add(payload.GetProperty("message").GetString()!);
            return Json(new { sent = true, mock = false, messageId = "receipt-" + sent.Count });
        })) { BaseAddress = new Uri("http://localhost:3000/") };
        var relay = new NpcDotRelay(db, config, new ZaloCredentialProtector(config),
            new Factory(new DelegateHandler(_ => { remoteCalls++; throw new InvalidOperationException(); })),
            new ZaloBridgeClient(provider), schema, new NpcDotWake(), NullLogger<NpcDotRelay>.Instance);
        var member = new NpcDotEvent("group", "bot", "new-group", "123456", "m1", "/npc ping");
        Assert.False(await relay.EnqueueAsync(member, ct));
        Assert.True(await relay.EnqueueAsync(member with { SenderId = "owner", MessageId = "o1" }, ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.Contains("super_admin", Assert.Single(sent));
        Assert.Contains("Không có quyền", await access.ExecuteCommandAsync("bot", "123456", "private", "123456", "fake", "/npc grant 123456 admin", ct));
        Assert.Contains("Đã cấp", await access.ExecuteCommandAsync("bot", "owner", "private", "owner", "grant1", "/npc grant 123456 member", ct));
        Assert.True(await relay.EnqueueAsync(member, ct));
        Assert.True(await relay.RunOneAsync(ct)); // ready, not sent yet
        Assert.Contains("Đã thu hồi", await access.ExecuteCommandAsync("bot", "owner", "private", "owner", "revoke1", "/npc revoke 123456", ct));
        await access.ExecuteCommandAsync("bot", "owner", "private", "owner", "grant1", "/npc grant 123456 member", ct);
        Assert.False(await relay.EnqueueAsync(member with { MessageId = "m2" }, ct));
        await access.ExecuteCommandAsync("bot", "owner", "private", "owner", "grant2", "/npc grant 123456 admin", ct);
        Assert.True(await relay.RunOneAsync(ct)); // old grant version must fail even after re-grant
        Assert.Single(sent);
        Assert.True(await relay.EnqueueAsync(member with { MessageId = "m3" }, ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.Contains("admin", sent.Last());
        Assert.Equal(2, sent.Count);
        Assert.False(await relay.EnqueueAsync(member with { MessageId = "m4", Text = "AI group request" }, ct));
        Assert.Equal(0, remoteCalls);
        Assert.Equal(1, await db.NpcDotJobs.CountAsync(x => x.Status == "failed", ct));
        var names = new Dictionary<string,string> { ["owner"]="Người quản trị", ["123456"]="Pin" };
        var list = await access.ExecuteCommandAsync("bot", "owner", "group", "new-group", "list1", "/npc permissions", ct, names);
        Assert.Contains("Pin: admin", list);
        Assert.DoesNotContain("123456", list);
        Assert.DoesNotContain("owner", list);
        Assert.True(await relay.EnqueueAsync(member with { SenderId = "owner", MessageId = "g1", Text = "/npc grant 234567,345678 member", AdminCommand = true }, ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.Contains("Đã cấp quyền member", sent.Last());
        Assert.Contains("Fun",sent.Last());
        Assert.Contains("Long",sent.Last());
        Assert.DoesNotContain("234567", sent.Last());
        Assert.DoesNotContain("345678", sent.Last());
        Assert.NotNull(await access.ResolveAsync(member with { SenderId = "234567" }, ct));
        Assert.False(await relay.EnqueueAsync(member with { MessageId = "fake-grant", Text = "/npc grant 456789 admin" }, ct));
        Assert.True(await relay.EnqueueAsync(member with { SenderId = "owner", MessageId = "g2", Text = "/npc revoke 234567,345678", AdminCommand = true }, ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.Null(await access.ResolveAsync(member with { SenderId = "234567" }, ct));
        Assert.Null(await access.ResolveAsync(member with { SenderId = "345678" }, ct));
        var incomplete=await access.ExecuteCommandAsync("bot","owner","group","new-group","list2","/npc permissions",ct,
            new Dictionary<string,string>());
        Assert.Contains("1 quyền đã lưu",incomplete);
        Assert.DoesNotContain("123456",incomplete);
        var leadership=new NpcDotAccess.PermissionDirectory(new Dictionary<string,string>{{"owner","Owner"},{"234567","Fun"},{"345678","Long"}},
            true,["owner","234567","345678"],true);
        var preview=await access.ExecuteCommandAsync("bot","owner","group","new-group","preview","/npc leaders admin",ct,directory:leadership);
        Assert.Contains("Fun, Long",preview);
        Assert.Contains("Chưa thay đổi quyền",preview);
        Assert.Null(await access.ResolveAsync(member with {SenderId="234567"},ct));
        var token=preview.Split(' ').Last();
        Assert.Contains("Không có quyền",await access.ExecuteCommandAsync("bot","123456","group","new-group","unauthorized","/npc leaders admin "+token,ct,directory:leadership));
        var changed=await access.ExecuteCommandAsync("bot","owner","group","new-group","changed","/npc leaders admin "+token,ct,
            directory:leadership with{Leaders=["owner","234567"]});
        Assert.Contains("Chưa thay đổi quyền",changed);
        Assert.Null(await access.ResolveAsync(member with {SenderId="234567"},ct));
        var granted=await access.ExecuteCommandAsync("bot","owner","group","new-group","confirm","/npc leaders admin "+token,ct,directory:leadership);
        Assert.Contains("Đã cấp quyền admin cho Fun, Long",granted);
        Assert.Equal("admin",(await access.ResolveAsync(member with {SenderId="234567"},ct))!.Role);
        await using var reopened = new VolleyDraftDbContext(options);
        Assert.NotNull(await new NpcDotAccess(reopened, config).ResolveAsync(member, ct));
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task Strict_group_never_calls_legacy_or_personal_and_handles_unavailability(bool groupReady, bool remoteFails)
    {
        var ct = CancellationToken.None;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options;
        var values = Settings();
        values["NpcDot:DynamicAccess"] = "true";
        values["NpcDot:StrictGroup"] = "true";
        values["NpcDot:GroupEnabled"] = groupReady ? "true" : "false";
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        await using var db = new VolleyDraftDbContext(options);
        await db.Database.EnsureCreatedAsync(ct);
        db.Users.Add(new User { Id = "admin", Email = "strict@example.test" });
        db.ZaloConnections.Add(new ZaloConnection { AdminUserId = "admin", AccountZaloId = "bot" });
        await db.SaveChangesAsync(ct);
        var schema = new NpcDotSchema();
        await schema.EnsureAsync(db, ct);
        var access = new NpcDotAccess(db, config);
        var sent = new List<string>();
        var remoteCalls = 0;
        var remote = new DelegateHandler(async request =>
        {
            remoteCalls++;
            Assert.Equal("group.example", request.RequestUri!.Host);
            Assert.Equal(new string('g',32), request.Headers.Authorization?.Parameter);
            if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
                Assert.Equal("npc-group", body.GetProperty("channel").GetString());
                var metadata = body.GetProperty("metadata");
                Assert.Equal("super_admin", metadata.GetProperty("actor_role").GetString());
                Assert.Equal(NpcDotRouting.Hash("bot", "other-group"), metadata.GetProperty("group_scope").GetString());
                Assert.Equal(NpcDotRouting.Hash("bot", "other-group", "owner"), metadata.GetProperty("actor_scope").GetString());
                if (remoteFails) return new HttpResponseMessage(HttpStatusCode.Conflict);
                return Json(new { request_id = "req_group", channel = "npc-group", subscription_id = "sub_group" });
            }
            return Json(new { request_id = "req_group", channel = "npc-group", subscription_id = "sub_group",
                reply_status = "replied", delivery_status = "accepted", reply = "Hello from group Dot" });
        });
        using var provider = new HttpClient(new DelegateHandler(async request =>
        {
            Assert.Equal("/v1/group-messages", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            Assert.Equal("other-group", body.GetProperty("groupId").GetString());
            sent.Add(body.GetProperty("message").GetString()!);
            return Json(new { sent = true, mock = false, messageId = "receipt-" + sent.Count });
        })) { BaseAddress = new Uri("http://localhost:3000/") };
        var relay = new NpcDotRelay(db, config, new ZaloCredentialProtector(config), new Factory(remote),
            new ZaloBridgeClient(provider), schema, new NpcDotWake(), NullLogger<NpcDotRelay>.Instance);
        var input = new NpcDotEvent("group","bot","other-group","owner","strict-1","hello");
        Assert.False(await relay.EnqueueAsync(input with { SenderId = "stranger" }, ct));
        Assert.True(await relay.EnqueueAsync(input, ct));
        Assert.True(await relay.EnqueueAsync(input, ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.True(await relay.RunOneAsync(ct));
        if (groupReady && !remoteFails) Assert.True(await relay.RunOneAsync(ct));
        Assert.False(await relay.RunOneAsync(ct));
        Assert.Equal(groupReady ? remoteFails ? 1 : 2 : 0, remoteCalls);
        if (groupReady && !remoteFails) Assert.Equal("Hello from group Dot", Assert.Single(sent));
        else Assert.Contains("không chuyển sang AI khác", Assert.Single(sent));
        Assert.False(await relay.EnqueueAsync(input with { SenderId = "stranger", AdminCommand = true, Text = "/npc grant 123456 admin" }, ct));
        if (!groupReady)
        {
            Assert.True(await relay.EnqueueAsync(input with { MessageId = "raw-grant", Text = "/npc grant 123456 admin" }, ct));
            Assert.True(await relay.RunOneAsync(ct));
            Assert.True(await relay.RunOneAsync(ct));
            Assert.Null(await access.ResolveAsync(input with { SenderId = "123456" }, ct));
            Assert.Contains("không chuyển sang AI khác", sent.Last());
        }
        if (groupReady && !remoteFails)
        {
            // Expire a submitted request before its next poll; no late reply
            // may be delivered and the durable failure reason must survive.
            Assert.True(await relay.EnqueueAsync(input with { MessageId = "deadline" }, ct));
            Assert.True(await relay.RunOneAsync(ct));
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await db.NpcDotJobs.Where(x => x.MessageId == "deadline")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedAt, now - 181)
                    .SetProperty(x => x.NextAt, now), ct);
            var beforePoll = remoteCalls;
            Assert.True(await relay.RunOneAsync(ct));
            Assert.True(await relay.RunOneAsync(ct));
            Assert.Equal(beforePoll, remoteCalls);
            Assert.Contains("không chuyển sang AI khác", sent.Last());
            Assert.Equal("dot_group_deadline", await db.NpcDotJobs.AsNoTracking()
                .Where(x => x.MessageId == "deadline").Select(x => x.LastError).SingleAsync(ct));
        }
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS \"Value\" FROM \"NpcDotGrants\"").SingleAsync(ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sticker_markers_become_native_send_parts_and_are_limited(bool privateChat)
    {
        var parts = NpcDotRelay.SplitNpcReply("Haha!\n[sticker:laugh]\n[sticker:cheer]", privateChat);
        Assert.Equal(2, parts.Count);
        Assert.Equal("Haha!", parts[0].Text.Trim());
        Assert.Equal("laugh", parts[1].StickerReaction);
        Assert.Null(parts[1].ImageSource);
        Assert.Equal("love", Assert.Single(NpcDotRelay.SplitNpcReply("[sticker:love]", privateChat)).StickerReaction);
    }

    [Fact]
    public void Group_chat_bubbles_are_ordered_versioned_and_bounded()
    {
        const string text = "Hello bạn nha!\r\n\r\nCái này là PostgreSQL nè.\nSQLite chỉ xử lý trong bộ nhớ thôi.";
        Assert.Single(NpcDotRelay.SplitNpcReply(text, false, true));
        var parts = NpcDotRelay.SplitNpcReply(NpcDotRelay.ChatBubblesPrefix + text, false, true);
        Assert.Equal(new[] {"Hello bạn nha!", "Cái này là PostgreSQL nè.", "SQLite chỉ xử lý trong bộ nhớ thôi."},
            parts.Select(p => p.Text));
        Assert.Equal(4, NpcDotRelay.SplitChatBubbles("Một\nHai\nBa\nBốn\nNăm\nSáu").Count);
        Assert.Equal("Bốn\nNăm\nSáu", NpcDotRelay.SplitChatBubbles("Một\nHai\nBa\nBốn\nNăm\nSáu")[3]);
        Assert.Single(NpcDotRelay.SplitChatBubbles("Chào bạn!"));
        const string prose = "Mình có thể gửi câu trả lời theo từng ý để bạn dễ đọc hơn trên giao diện nhóm. Mỗi ý được gửi thành một tin nhắn riêng nhưng vẫn giữ nguyên thứ tự nội dung và không làm mất thông tin.";
        Assert.Equal(2, NpcDotRelay.SplitChatBubbles(prose).Count);
        foreach (var structured in new[] { "Cách thực hiện:\n1. Mở app\n2. Chọn nhóm", "Code:\n```sql\nSELECT 1;\n```", "Thông tin:\n- A\n- B", "Bảng:\n| A | B |\n| 1 | 2 |" })
            Assert.Equal(structured, Assert.Single(NpcDotRelay.SplitChatBubbles(structured)));
        var sticker = NpcDotRelay.SplitNpcReply(NpcDotRelay.ChatBubblesPrefix + "Chào nha!\nBạn khỏe không?\n[sticker:cheer]", false, true);
        Assert.Equal(3, sticker.Count);
        Assert.Equal("cheer", sticker[2].StickerReaction);
        var photo = NpcDotRelay.SplitNpcReply(NpcDotRelay.ChatBubblesPrefix + "Ảnh đây!\n![Test](https://upload.wikimedia.org/test.png)", false, true);
        Assert.Equal(2, photo.Count);
        Assert.NotNull(photo[1].ImageSource);
        Assert.Single(NpcDotRelay.SplitNpcReply("\0npc-quote:Chào bạn!\nBạn khỏe không?", false, true));
    }

    [Fact]
    public void Npc_automatically_selects_casual_stickers_once_and_respects_context()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["NpcDot:AutoStickerCooldownSeconds"] = "30"
        }).Build();
        var now = DateTimeOffset.UtcNow;
        var thread = Guid.NewGuid().ToString("N");
        string Plan(string reply, int seconds = 0, string scope = "private") =>
            NpcDotRelay.PlanExpressiveReply(reply, "bot", thread, scope, "job", config, now.AddSeconds(seconds));
        Assert.EndsWith("[sticker:laugh]", Plan("Haha mắc cười quá 😂"));
        Assert.Equal("Haha vui quá 😂", Plan("Haha vui quá 😂", 1));
        Assert.EndsWith("[sticker:cheer]", Plan("Chúc mừng nha 🎉", 31));
        Assert.EndsWith("[sticker:laugh]", Plan("Haha vui quá 😂", 1, "group"));
        foreach (var serious in new[] { "SQL bị lỗi 😂", "Haha nhưng bạn đang gặp tai nạn", "Đã cấp quyền 🎉", "Báo cáo benchmark 🎉",
                     "Hướng dẫn gửi ảnh", "Không có gì vui 😂", "Xin lỗi bạn 🙏", "Một dòng\nHaha 😂", "https://example.com 😂" })
            Assert.Equal(serious, Plan(serious, 90));
        const string explicitChoice = "Haha vui quá 😂\n[sticker:wow]";
        Assert.Equal(explicitChoice, Plan(explicitChoice, 90));
        var suppressed = NpcDotRelay.SplitNpcReply(Plan("Haha 😂\n[sticker:none]", 90), true);
        Assert.Single(suppressed);
        Assert.Null(suppressed[0].StickerReaction);
        Assert.DoesNotContain("[sticker:", suppressed[0].Text);
    }

    [Theory]
    [InlineData("mention",false)]
    [InlineData("mention",true)]
    [InlineData("image",false)]
    [InlineData("gif",false)]
    public async Task Rich_group_reply_is_bound_to_original_job_and_current_role(string kind,bool admin)
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options=new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options;
        var values=Settings();values["NpcDot:HostEnabled"]="true";values["NPC_DOT_API_KEY"]=new string('x',32);
        var config=new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var schema=new NpcDotSchema();
        await using var db=new VolleyDraftDbContext(options);
        await db.Database.EnsureCreatedAsync(ct);
        db.Users.Add(new User{Id="admin",Email="rich@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{AdminUserId="admin",AccountZaloId="bot"});
        await db.SaveChangesAsync(ct);await schema.EnsureAsync(db,ct);
        const string actor="123456";
        await new NpcDotAccess(db,config).ExecuteCommandAsync("bot","owner","private","owner","grant-rich",
            "/npc grant "+actor+(admin?" admin":" member"),ct);
        const string photo="https://photo.talk.zdn.vn/test.png";
        var image=kind=="gif"?"data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==":"https://upload.wikimedia.org/test.png";
        var text=kind=="mention"?"\0npc-mentions:"+System.Text.Json.JsonSerializer.Serialize(new {Text="hello",Names=new[]{admin?"@all":"Pin"}}):$"![Ảnh]({image})";
        var sub="sub_"+new string('a',64);
        var remote=new DelegateHandler(async request=>{
            if(request.Method==HttpMethod.Post){
                var body=await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
                Assert.Equal("npc-group",body.GetProperty("channel").GetString());
                Assert.Equal(NpcDotRouting.Hash("bot","allowed",actor),body.GetProperty("metadata").GetProperty("actor_scope").GetString());
                Assert.Equal(photo,body.GetProperty("metadata").GetProperty("image_url").GetString());
                return Json(new {request_id="req_rich",channel="npc-group",subscription_id=sub});
            }
            return Json(new {request_id="req_rich",channel="npc-group",subscription_id=sub,reply_status="replied",delivery_status="accepted",reply=text});
        });
        var sends=0;
        using var provider=new HttpClient(new DelegateHandler(async request=>{
            sends++;
            Assert.Equal("/v1/npc-group-rich-messages",request.RequestUri!.AbsolutePath);
            var body=await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            Assert.Equal("allowed",body.GetProperty("groupId").GetString());
            Assert.Equal(actor,body.GetProperty("actorId").GetString());
            Assert.Equal(admin,body.GetProperty("allowAll").GetBoolean());
            if(kind=="mention")Assert.Equal(admin?"@all":"Pin",body.GetProperty("mentionNames")[0].GetString());
            else Assert.Equal(image,body.GetProperty("imageSource").GetString());
            return Json(new {sent=true,mock=false,messageId="rich-receipt",mentionDelivered=kind=="mention",imageDelivered=kind!="mention"});
        })){BaseAddress=new Uri("http://localhost:3000/")};
        var relay=new NpcDotRelay(db,config,new ZaloCredentialProtector(config),new Factory(remote),new ZaloBridgeClient(provider),schema,new NpcDotWake(),NullLogger<NpcDotRelay>.Instance);
        var input=Group with{SenderId=actor,MessageId="rich-original",Text="NPC ơi",ImageUrl=photo};
        Assert.False(await relay.EnqueueAsync(input with{SenderId="stranger"},ct));
        Assert.True(await relay.EnqueueAsync(input,ct));
        Assert.True(await relay.RunOneAsync(ct));Assert.True(await relay.RunOneAsync(ct));Assert.True(await relay.RunOneAsync(ct));
        Assert.False(await relay.RunOneAsync(ct));
        Assert.Equal(1,sends);
        var job=await db.NpcDotJobs.AsNoTracking().SingleAsync(ct);
        Assert.Equal("done",job.Status);Assert.Null(job.LastError);
    }

    [Fact]
    public async Task Group_authorization_microbenchmark()
    {
        var ct = CancellationToken.None;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options;
        await using var db = new VolleyDraftDbContext(options);
        await new NpcDotSchema().EnsureAsync(db, ct);
        var values = Settings();
        var legacy = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        values["NpcDot:DynamicAccess"] = "true";
        var dynamic = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var service = new NpcDotAccess(db, dynamic);
        await service.ExecuteCommandAsync("bot", "owner", "private", "owner", "bench-grant", "/npc grant 123456 member", ct);
        var request = Group with { SenderId = "123456" };
        for (var i = 0; i < 50; i++)
        {
            Assert.NotNull(NpcDotRouting.Resolve(legacy, request));
            Assert.NotNull(await service.ResolveAsync(request, ct));
        }
        const int samples = 1000;
        var baseline = new double[samples];
        var candidate = new double[samples];
        for (var i = 0; i < samples; i++)
        {
            var t = Stopwatch.GetTimestamp();
            var oldRoute = NpcDotRouting.Resolve(legacy, request);
            baseline[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            t = Stopwatch.GetTimestamp();
            var newRoute = await service.ResolveAsync(request, ct);
            candidate[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            Assert.Equal(oldRoute!.Channel, newRoute!.Route.Channel);
        }
        Array.Sort(baseline);
        Array.Sort(candidate);
        output.WriteLine($"NPC ACL microbenchmark (SQLite memory, 50 warmups, {samples} paired samples): static mean={baseline.Average():F4}ms p50={baseline[499]:F4}ms p95={baseline[949]:F4}ms; dynamic mean={candidate.Average():F4}ms p50={candidate[499]:F4}ms p95={candidate[949]:F4}ms");
    }

    [Theory]
    [InlineData(5, 1)]
    [InlineData(5, 4)]
    [InlineData(10, 1)]
    [InlineData(10, 4)]
    [InlineData(20, 1)]
    [InlineData(20, 4)]
    [InlineData(50, 4)]
    [InlineData(100, 4)]
    public async Task Concurrent_group_relay_benchmark(int actors, int workers)
    {
        var folder = Directory.CreateTempSubdirectory("npc-relay-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(actors>20?150:60));
            var ct = timeout.Token;
            var options = new DbContextOptionsBuilder<VolleyDraftDbContext>()
                .UseSqlite($"Data Source={Path.Combine(folder.FullName, "relay.db")};Pooling=False").Options;
            var values = Settings();
            values["NpcDot:HostEnabled"] = "true";
            values["NPC_DOT_API_KEY"] = new string('x', 32);
            values["NpcDot:RelayWorkers"] = workers.ToString();
            var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var schema = new NpcDotSchema();
            var wake = new NpcDotWake();
            var protector = new ZaloCredentialProtector(config);
            var submitted = new ConcurrentDictionary<string, string>();
            var delivered = new ConcurrentDictionary<string, double>();
            var duplicate = 0;
            var active = 0;
            var peak = 0;
            var firstOverlap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new Stopwatch();
            var subscription = "sub_" + new string('a', 64);
            using var remote = new DelegateHandler(async request =>
            {
                if (request.Method == HttpMethod.Post)
                {
                    var body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
                    var actor = body.GetProperty("text").GetString()!;
                    var scope = body.GetProperty("metadata").GetProperty("actor_scope").GetString();
                    Assert.Equal(NpcDotRouting.Hash("bot", "allowed", actor), scope);
                    var id = "req_" + actor;
                    if (!submitted.TryAdd(id, actor)) Interlocked.Increment(ref duplicate);
                    var concurrent = Interlocked.Increment(ref active);
                    int previous;
                    do { previous = Volatile.Read(ref peak); }
                    while (concurrent > previous && Interlocked.CompareExchange(ref peak, concurrent, previous) != previous);
                    // The 100 ms simulated provider delay is shorter than
                    // connection setup on a busy workstation. Require real
                    // overlap of the first two workers, rather than relying
                    // on their timing by chance. A serialized relay times out.
                    if(workers>1)
                    {
                        if(concurrent>=2)firstOverlap.TrySetResult();
                        await firstOverlap.Task.WaitAsync(TimeSpan.FromSeconds(5),ct);
                    }
                    await Task.Delay(100, ct);
                    Interlocked.Decrement(ref active);
                    return Json(new {request_id=id, channel="npc-group", subscription_id=subscription});
                }
                var req = request.RequestUri!.Segments.Last();
                await Task.Delay(25, ct);
                return Json(new {request_id=req, channel="npc-group", subscription_id=subscription,
                    reply_status="replied",delivery_status="accepted",reply=submitted[req]});
            });
            using var provider = new HttpClient(new DelegateHandler(async request =>
            {
                var body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
                Assert.Equal("allowed", body.GetProperty("groupId").GetString());
                var actor = body.GetProperty("message").GetString()!;
                await Task.Delay(10, ct);
                if (!delivered.TryAdd(actor, clock.Elapsed.TotalMilliseconds)) Interlocked.Increment(ref duplicate);
                return Json(new {sent=true,mock=false,messageId="receipt-"+actor});
            })) {BaseAddress=new Uri("http://localhost:3000/")};
            NpcDotRelay Relay(VolleyDraftDbContext db) => new(db, config, protector, new Factory(remote),
                new ZaloBridgeClient(provider), schema, wake, NullLogger<NpcDotRelay>.Instance);
            await using (var db = new VolleyDraftDbContext(options))
            {
                await db.Database.EnsureCreatedAsync(ct);
                db.Users.Add(new User {Id="admin", Email="relay@example.test"});
                db.ZaloConnections.Add(new ZaloConnection {AdminUserId="admin",AccountZaloId="bot"});
                await db.SaveChangesAsync(ct);
                await schema.EnsureAsync(db, ct);
                for (var i=0; i<actors; i++)
                {
                    var actor = (100000+i).ToString();
                    await new NpcDotAccess(db, config).ExecuteCommandAsync("bot","owner","private","owner", "grant-"+actor, "/npc grant "+actor+" member",ct);
                    Assert.True(await Relay(db).EnqueueAsync(Group with {SenderId=actor,MessageId="msg-"+actor,Text=actor},ct));
                }
            }
            var services = new ServiceCollection();
            services.AddScoped(_ => new VolleyDraftDbContext(options));
            services.AddScoped(sp => Relay(sp.GetRequiredService<VolleyDraftDbContext>()));
            await using var root = services.BuildServiceProvider();
            using var worker = new NpcDotRelayWorker(root.GetRequiredService<IServiceScopeFactory>(),config,wake,NullLogger<NpcDotRelayWorker>.Instance);
            clock.Start();
            await worker.StartAsync(ct);
            try
            {
                while (true)
                {
                    await using var db = new VolleyDraftDbContext(options);
                    if (await db.NpcDotJobs.CountAsync(x => x.Status=="done",ct)==actors) break;
                    await Task.Delay(25,ct);
                }
            }
            finally { await worker.StopAsync(CancellationToken.None); }
            Assert.Equal(actors,submitted.Count);
            Assert.Equal(actors,delivered.Count);
            Assert.Equal(0,duplicate);
            Assert.Equal(Enumerable.Range(100000,actors).Select(i=>i.ToString()),delivered.Keys.OrderBy(x=>x));
            var samples=delivered.Values.OrderBy(x=>x).ToArray();
            var median = (samples[(actors-1)/2]+samples[actors/2])/2;
            output.WriteLine($"NPC RELAY BENCHMARK actors={actors} workers={workers} peak={peak} p50_ms={median:F1} p95_ms={samples[(int)Math.Ceiling(actors*.95)-1]:F1} max_ms={samples[^1]:F1} throughput={actors*1000/samples[^1]:F2} delivered={delivered.Count} duplicates={duplicate}");
            Assert.InRange(peak,workers==1?1:2,workers);
        }
        finally { folder.Delete(true); }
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
