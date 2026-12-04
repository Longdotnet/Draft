using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;
using VolleyDraft.Api.Services;
using Xunit;

namespace VolleyDraft.Api.Tests;

public sealed class NpcGroupHistoryQueryTests
{
    private const string Secret="test-only-history-signing-key-123456789";
    private static JsonElement Json(object value)=>JsonSerializer.SerializeToElement(value);
    private static JsonElement Data(NpcGroupActionResult result)
    {
        Assert.Equal("ok",result.Status);
        return result.Data!.Value;
    }
    private static JsonElement[] Rows(JsonElement data)=>data.GetProperty("messages").EnumerateArray().ToArray();
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection connection=new("Data Source=:memory:");
        public VolleyDraftDbContext Db {get;private set;}=null!;
        public DateTimeOffset Now {get;}=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        public NpcDotJob Job {get;set;}=null!;
        public async Task Init()
        {
            await connection.OpenAsync();
            Db=new(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
            await Db.Database.EnsureCreatedAsync();
            Db.Users.Add(new User{Id="owner",Email="history@example.test"});
            Db.ZaloConnections.AddRange(new ZaloConnection{Id="conn",AdminUserId="owner",AccountZaloId="100"},
                new ZaloConnection{Id="other",AdminUserId="owner",AccountZaloId="999"});
            Job=new NpcDotJob{Id="job",Scope="group",AccountId="100",ThreadId="500",SenderId="200",MessageId="999",
                RequestId="req_"+new string('a',32),RouteFingerprint="grant",Status="waiting",CreatedAt=Now.ToUnixTimeSeconds(),
                ExpiresAt=Now.AddMinutes(3).ToUnixTimeSeconds()};
            Add("01","200","Long","Chốt sân 19 giờ",Now.AddHours(-2));
            Add("02","300","Nhã Phương","Mình đồng ý sân",Now.AddHours(-1));
            Add("03","200","Long","Sân đổi thành 20 giờ https://example.test/token",Now.AddHours(-1));
            Add("04","100","Bott","Đã ghi nhận",Now.AddMinutes(-30),bot:true);
            Add("05","300","Nhã Phương","https://example.test/private-file",Now.AddMinutes(-20),type:"chat.photo");
            Add("06","200","Long","Yesterday evidence",Now.AddDays(-2));
            Add("07","200","Long","Other group secret",Now.AddMinutes(-5),group:"666");
            Add("08","200","Long","Other account secret",Now.AddMinutes(-5),conn:"other");
            Add("999","200","Long","Current request",Now);
            Add("09","200","Long","Late import",Now.AddHours(-3),observed:Now.AddMinutes(1));
            Add("10","200","Long","Before retention",Now.AddDays(-31));
            Add("11","200","Long","Recall event",Now.AddMinutes(-5),type:"undo");
            await Db.SaveChangesAsync();
        }
        public void Add(string id,string actor,string name,string text,DateTimeOffset sent,string group="500",string conn="conn",
            bool bot=false,string type="chat",DateTimeOffset? observed=null)
        {
            Db.ZaloGroupMessages.Add(new ZaloGroupMessage{Id=id,ZaloConnectionId=conn,GroupId=group,MessageId=id,SenderId=actor,
                SenderName=name,Content=text,MessageType=type,IsFromBot=bot,SentAt=sent,ReceivedAt=sent,
                FirstObservedAt=observed??sent,LastObservedAt=observed??sent});
        }
        public Task<NpcGroupActionResult> Call(string action,object args,NpcDotJob? job=null,bool preJoin=true)=>
            new NpcGroupHistoryQuery(Db,job??Job,Secret,preJoin).ExecuteAsync(action,Json(args),CancellationToken.None);
        public async ValueTask DisposeAsync(){await Db.DisposeAsync();await connection.DisposeAsync();}
    }
    [Fact]
    public async Task Search_keyset_filters_scope_and_reference_tampering()
    {
        await using var f=new Fixture();await f.Init();
        var p=Data(await f.Call("group_history_search",new{hours=24,query="san",limit=1}));
        Assert.False(p.GetProperty("complete").GetBoolean());
        Assert.True(p.GetProperty("has_more").GetBoolean());
        Assert.Contains("20 giờ",Assert.Single(Rows(p)).GetProperty("text").GetString());
        Assert.DoesNotContain("example.test",p.GetRawText());
        var cursor=p.GetProperty("next_cursor").GetString()!;
        var p2=Data(await f.Call("group_history_search",new{hours=24,query="san",limit=1,cursor}));
        Assert.Contains("đồng ý",Assert.Single(Rows(p2)).GetProperty("text").GetString());
        var p3=Data(await f.Call("group_history_search",new{hours=24,query="san",limit=1,cursor=p2.GetProperty("next_cursor").GetString()}));
        Assert.Contains("19 giờ",Assert.Single(Rows(p3)).GetProperty("text").GetString());
        Assert.False(p3.GetProperty("has_more").GetBoolean());
        Assert.Equal("invalid_history_cursor",(await f.Call("group_history_search",new{hours=24,query="other",cursor})).Reason);
        Assert.Equal("invalid_history_cursor",(await f.Call("group_history_search",new{hours=24,query="san",cursor=cursor+"x"})).Reason);
        var other=new NpcDotJob{Id="different",Scope="group",AccountId="100",ThreadId="500",SenderId="300",
            RouteFingerprint="grant",CreatedAt=f.Job.CreatedAt,MessageId="998"};
        Assert.Equal("invalid_history_cursor",(await f.Call("group_history_search",new{hours=24,query="san",cursor},other)).Reason);
        var all=Data(await f.Call("group_history_search",new{hours=720,kind="all",include_bot=true}));
        Assert.Equal(6,Rows(all).Length);
        Assert.DoesNotContain("secret",all.GetRawText());
        Assert.DoesNotContain("Late import",all.GetRawText());
        Assert.DoesNotContain("Current request",all.GetRawText());
        Assert.DoesNotContain("Recall event",all.GetRawText());
        var media=Assert.Single(Rows(Data(await f.Call("group_history_search",new{kind="media"}))));
        Assert.Equal(JsonValueKind.Null,media.GetProperty("text").ValueKind);
    }
    [Fact]
    public async Task Sender_time_coverage_and_membership_window()
    {
        await using var f=new Fixture();await f.Init();
        var found=Data(await f.Call("group_history_search",new{sender="Nha Phuong",hours=24}));
        Assert.Single(Rows(found));
        var own=Data(await f.Call("group_history_search",new{sender="@self",hours=72}));
        Assert.Equal(3,Rows(own).Length);
        var day=Data(await f.Call("group_history_search",new{start=f.Now.AddDays(-3).ToString("O"),end=f.Now.AddDays(-1).ToString("O")}));
        Assert.Single(Rows(day));
        Assert.Equal("invalid",(await f.Call("group_history_search",new{hours=24,start="2026-01-01",end="2026-01-02"})).Status);
        Assert.Equal("invalid",(await f.Call("group_history_search",new{hours=721})).Status);
        Assert.Equal("history_membership_window_unverified",(await f.Call("group_history_coverage",new{},preJoin:false)).Reason);
        f.Db.ZaloGroupMembershipPeriods.Add(new ZaloGroupMembershipPeriod{ZaloConnectionId="conn",GroupId="500",ZaloUserId="200",
            JoinedAt=f.Now.AddMinutes(-90),EvidenceKind=ZaloMembershipEvidenceKind.ProviderJoinEvent});
        await f.Db.SaveChangesAsync();
        var coverage=Data(await f.Call("group_history_coverage",new{},preJoin:false));
        Assert.False(coverage.GetProperty("complete").GetBoolean());
        Assert.Equal(f.Now.AddHours(-1),coverage.GetProperty("earliest_observed").GetDateTimeOffset());
        Assert.Equal(2,Rows(Data(await f.Call("group_history_search",new{hours=72},preJoin:false))).Length);
        f.Add("12","400","Nha Phuong","Same display name",f.Now.AddMinutes(-10));await f.Db.SaveChangesAsync();
        Assert.Equal("history_sender_ambiguous",(await f.Call("group_history_search",new{sender="Nhã Phương"})).Reason);
        Assert.Equal("history_sender_not_found",(await f.Call("group_history_search",new{sender="unknown"})).Reason);
    }
    [Fact]
    public async Task Thread_uses_real_parent_not_cross_group_or_snapshot()
    {
        await using var f=new Fixture();await f.Init();
        var graph=new ZaloMessageGraphStore(f.Db);
        await graph.RememberOutboundAsync("conn","500","04","03");
        await graph.RememberOutboundAsync("conn","500","03","07"); // parent exists in another group
        var page=Data(await f.Call("group_history_search",new{include_bot=true,query="ghi nhận"}));
        var reference=Assert.Single(Rows(page)).GetProperty("reference").GetString()!;
        var thread=Data(await f.Call("group_history_thread",new{reference}));
        Assert.Equal(2,Rows(thread).Length);
        Assert.True(thread.GetProperty("missing_parent").GetBoolean());
        Assert.DoesNotContain("Other group",thread.GetRawText());
        Assert.Equal("invalid_history_reference",(await f.Call("group_history_thread",new{reference=reference+"x"})).Reason);
        Assert.Equal("invalid_history_reference",(await f.Call("group_history_thread",new{reference="07"})).Reason);
    }
    [Fact]
    public async Task Sparse_search_cursor_and_long_matching_excerpt()
    {
        await using var f=new Fixture();await f.Init();
        // Two thousand newer distractors force a bounded empty first page.
        for(var i=0;i<2001;i++)
            f.Add("bulk"+i.ToString("D4"),"300","Nhã Phương","ordinary text",f.Now.AddSeconds(-10-i));
        f.Add("long-match","300","Nhã Phương",new string('x',1500)+" Sân cầu lông https://example.test/secret",f.Now.AddHours(-3));
        await f.Db.SaveChangesAsync();
        var first=Data(await f.Call("group_history_search",new{query="san cau long"}));
        Assert.Empty(Rows(first));
        Assert.True(first.GetProperty("has_more").GetBoolean());
        Assert.Equal(2000,first.GetProperty("scanned").GetInt32());
        var next=Data(await f.Call("group_history_search",new{query="san cau long",cursor=first.GetProperty("next_cursor").GetString()}));
        var row=Assert.Single(Rows(next));
        Assert.Contains("Sân cầu lông",row.GetProperty("text").GetString());
        Assert.True(row.GetProperty("match_in_excerpt").GetBoolean());
        Assert.True(row.GetProperty("excerpt_truncated").GetBoolean());
        Assert.DoesNotContain("example.test",next.GetRawText());
        Assert.False(next.GetProperty("has_more").GetBoolean());
    }
    [Fact]
    public async Task Backend_rechecks_role_scope_membership_and_revocation()
    {
        await using var f=new Fixture();await f.Init();
        var schema=new NpcDotSchema();await schema.EnsureAsync(f.Db,CancellationToken.None);
        var settings=new Dictionary<string,string?>{["NpcDot:Enabled"]="true",["NpcDot:HostEnabled"]="true",
            ["NpcDot:AccountId"]="100",["NpcDot:OwnerId"]="200",["NPC_DOT_API_KEY"]=Secret,
            ["NpcDot:HistoryQueryEnabled"]="true",["NpcDot:HistoryGroupIds"]="500",["NpcDot:HistoryAllowPreJoin"]="true"};
        var config=new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var access=new NpcDotAccess(f.Db,config);
        await access.ExecuteCommandAsync("100","200","private","200","grant-admin","/npc grant 300 admin",default);
        await access.ExecuteCommandAsync("100","200","private","200","grant-member","/npc grant 400 member",default);
        async Task<NpcDotJob> Job(string id,string actor,string group)
        {
            var route=await access.ResolveAsync(new("group","100",group,actor,id,"test"),default);
            var job=new NpcDotJob{Id=id,Scope="group",AccountId="100",ThreadId=group,SenderId=actor,MessageId=id,
                RequestId="req_"+id.PadLeft(32,'0'),RouteFingerprint=route!.Fingerprint,Status="waiting",
                CreatedAt=f.Now.ToUnixTimeSeconds(),ExpiresAt=f.Now.AddMinutes(3).ToUnixTimeSeconds()};
            f.Db.NpcDotJobs.Add(job);await f.Db.SaveChangesAsync();return job;
        }
        var admin=await Job("21","300","500");var member=await Job("22","400","500");var other=await Job("23","200","666");
        var calls=0;var revoke=false;var allowed=true;
        using var http=new HttpClient(new Handler(async req=>{
            calls++;var body=await req.Content!.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("verify_membership",body.GetProperty("action").GetString());
            Assert.Equal("500",body.GetProperty("groupId").GetString());
            if(revoke)await access.ExecuteCommandAsync("100","200","private","200","revoke-admin","/npc revoke 300",default);
            return new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new{status=allowed?"ok":"rejected"})};
        })){BaseAddress=new Uri("http://localhost:3000/")};
        var service=new NpcGroupAction(f.Db,config,schema,new ZaloBridgeClient(http),NullLogger<NpcGroupAction>.Instance);
        Task<NpcGroupActionResult> Read(NpcDotJob job)=>service.ExecuteAsync(new(job.RequestId,"group_history_search",Json(new{hours=24})),default);
        Assert.Equal("forbidden",(await Read(member)).Status);
        Assert.Equal("history_query_disabled",(await Read(other)).Reason);
        Assert.Equal(0,calls);
        allowed=false;Assert.Equal("history_membership_unverified",(await Read(admin)).Reason);
        allowed=true;Assert.Equal("ok",(await Read(admin)).Status);
        revoke=true;Assert.Equal("history_request_no_longer_authorized",(await Read(admin)).Reason);
        Assert.Equal("forbidden",(await Read(admin)).Status);
        Assert.Equal(3,calls);
    }
    private sealed class Handler(Func<HttpRequestMessage,Task<HttpResponseMessage>> send):HttpMessageHandler
    {protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)=>send(request);}
}
