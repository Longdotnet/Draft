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
public sealed class NpcGroupActionTests
{
    [Fact]
    public async Task Conditional_roster_uses_local_day_and_group_team_scope()
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db=new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        db.Users.Add(new User{Id="admin",Email="roster@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{Id="conn",AdminUserId="admin",AccountZaloId="100"});
        db.MatchSessions.AddRange(
            new MatchSession{Id="sat",Name="T7",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="500",StartTime=DateTimeOffset.Parse("2026-12-04T18:00:00Z")},
            new MatchSession{Id="foreign",Name="Foreign",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="501",StartTime=DateTimeOffset.Parse("2026-12-04T18:00:00Z")});
        db.PlayerProfiles.AddRange(new PlayerProfile{Id="p1",ZaloUserId="300",DisplayName="Pin"},new PlayerProfile{Id="p2",ZaloUserId="400",DisplayName="Pin"});
        db.SessionPlayers.AddRange(new SessionPlayer{Id="s1",SessionId="sat",PlayerProfileId="p1"},new SessionPlayer{Id="s2",SessionId="sat",PlayerProfileId="p2"});
        db.Teams.Add(new Team{Id="team",SessionId="sat",Name="Đội 1"});
        db.DraftSlots.Add(new DraftSlot{Id="slot",SessionId="sat",AssignedTeamId="team"});
        db.DraftSlotPlayers.Add(new DraftSlotPlayer{DraftSlotId="slot",SessionPlayerId="s2"});
        await db.SaveChangesAsync(ct);
        var roster=new NpcMentionRoster(db,new NpcDotJob{AccountId="100",ThreadId="500"});
        var list=await roster.ListAsync(JsonSerializer.SerializeToElement(new{local_date="2026-12-05"}),ct);
        Assert.Equal("sat",Assert.Single(list.Data!.Value.GetProperty("sessions").EnumerateArray()).GetProperty("session_id").GetString());
        var result=await roster.ResolveAsync(JsonSerializer.SerializeToElement(new{target=new{kind="roster",session_id="sat",team_id="team"},exclude_self=true}),ct);
        Assert.Null(result.Error);
        Assert.Equal("400",Assert.Single(result.Args.GetProperty("target").GetProperty("member_ids").EnumerateArray()).GetString());
        Assert.Equal("session_not_verified_in_group",(await roster.ResolveAsync(JsonSerializer.SerializeToElement(new{target=new{kind="roster",session_id="foreign"}}),ct)).Error);
        Assert.Equal("invalid_roster",(await roster.ResolveAsync(JsonSerializer.SerializeToElement(new{target=new{kind="roster",member_ids=new[]{"300"}}}),ct)).Error);
    }

    [Fact]
    public async Task Typing_only_for_active_authorized_group_turn_and_coalesces_actors()
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db=new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var schema=new NpcDotSchema();await schema.EnsureAsync(db,ct);
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["NpcDot:Enabled"]="true",["NpcDot:HostEnabled"]="true",["NpcDot:AccountId"]="100",
            ["NpcDot:OwnerId"]="200",["NPC_DOT_API_KEY"]=new string('a',32)
        }).Build();
        db.Users.Add(new User{Id="admin",Email="typing@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{AdminUserId="admin",AccountZaloId="100"});
        await db.SaveChangesAsync(ct);
        var access=new NpcDotAccess(db,config);
        await access.ExecuteCommandAsync("100","200","private","200","grant","/npc grant 300 member",ct);
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        async Task<NpcDotJob> Add(string id,string actor,string status,string messageId,long created)
        {
            var route=await access.ResolveAsync(new NpcDotEvent("group","100","500",actor,messageId,"test"),ct);
            var job=new NpcDotJob{Id=id,Scope="group",AccountId="100",ThreadId="500",SenderId=actor,MessageId=messageId,
                RequestId="req_"+id.PadLeft(32,'0'),Status=status,RouteFingerprint=route!.Fingerprint,
                TextFingerprint="test",CreatedAt=created,ExpiresAt=now+180,NextAt=now};
            db.NpcDotJobs.Add(job);await db.SaveChangesAsync(ct);return job;
        }
        var owner=await Add("1","200","waiting","11",now-2);
        var member=await Add("2","300","waiting","12",now-1);
        await Add("3","200","queued","13",now);
        await Add("4","200","ready","14",now);
        await Add("5","200","waiting","schedule:15",now);
        await Add("6","200","waiting","16",now-181);
        int calls=0;
        using var client=new HttpClient(new Handler(async req=>{
            calls++;
            Assert.Equal("/v1/npc-group-typing",req.RequestUri!.AbsolutePath);
            var body=await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("500",body.GetProperty("groupId").GetString());
            Assert.Equal("11",body.GetProperty("messageId").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new{sent=true})};
        })){BaseAddress=new Uri("http://localhost:3000/")};
        var zalo=new ZaloBridgeClient(client);
        Assert.Equal(1,await NpcDotTypingWorker.PulseAsync(db,schema,zalo,config,ct));
        owner.Status="done";await db.SaveChangesAsync(ct);
        await access.ExecuteCommandAsync("100","200","private","200","revoke","/npc revoke 300",ct);
        Assert.Equal(0,await NpcDotTypingWorker.PulseAsync(db,schema,zalo,config,ct));
        Assert.Equal(1,calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_actions_are_scoped_and_unknown_results_are_not_replayed(bool fail)
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db=new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var schema=new NpcDotSchema();await schema.EnsureAsync(db,ct);
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["NpcDot:Enabled"]="true",["NpcDot:HostEnabled"]="true",["NpcDot:AccountId"]="100",
            ["NpcDot:OwnerId"]="200",["NPC_DOT_API_KEY"]=new string('a',32),["Zalo:CredentialEncryptionKey"]="test-only-key"
        }).Build();
        db.Users.Add(new User{Id="admin",Email="action@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{AdminUserId="admin",AccountZaloId="100"});
        await db.SaveChangesAsync(ct);
        var access=new NpcDotAccess(db,config);
        await access.ExecuteCommandAsync("100","200","private","200","grant-member","/npc grant 300 member",ct);
        async Task<NpcDotJob> Job(string id,string actor)
        {
            var route=await access.ResolveAsync(new NpcDotEvent("group","100","500",actor,id,"test"),ct);
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var job=new NpcDotJob{Id=id,Scope="group",AccountId="100",ThreadId="500",SenderId=actor,MessageId=id,
                RequestId="req_"+id.PadLeft(32,'0'),Status="waiting",RouteFingerprint=route!.Fingerprint,
                TextFingerprint="test",CreatedAt=now,ExpiresAt=now+180,NextAt=now};
            db.NpcDotJobs.Add(job);await db.SaveChangesAsync(ct);return job;
        }
        var owner=await Job("1","200");var member=await Job("2","300");
        int calls=0;
        using var client=new HttpClient(new Handler(async req=>{
            calls++;
            Assert.Equal("/v1/npc-group-actions",req.RequestUri!.AbsolutePath);
            var body=await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("500",body.GetProperty("groupId").GetString());
            Assert.Equal("200",body.GetProperty("actorId").GetString());
            if(fail)throw new HttpRequestException("unknown");
            return new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new{status="ok",receiptId="12345"})};
        })){BaseAddress=new Uri("http://localhost:3000/")};
        var zalo=new ZaloBridgeClient(client);
        var schedules=new NpcDotSchedule(db,config,schema,new ZaloCredentialProtector(config),new NpcDotWake(),zalo);
        var service=new NpcGroupAction(db,config,schema,zalo,NullLogger<NpcGroupAction>.Instance,schedules);
        var request=new NpcGroupActionRequest(owner.RequestId,"react",JsonSerializer.SerializeToElement(new{reaction="heart"}));
        Assert.Equal("forbidden",(await service.ExecuteAsync(new(member.RequestId,"vote_poll",JsonSerializer.SerializeToElement(new{})),ct)).Status);
        Assert.Equal(0,calls);
        Assert.Equal(fail?"uncertain":"ok",(await service.ExecuteAsync(request,ct)).Status);
        Assert.Equal(fail?"uncertain":"ok",(await service.ExecuteAsync(request,ct)).Status);
        Assert.Equal("conflict",(await service.ExecuteAsync(request with{Args=JsonSerializer.SerializeToElement(new{reaction="like"})},ct)).Status);
        Assert.Equal(1,calls);
        Assert.Equal(fail?"uncertain":"ok",(await service.ExecuteAsync(new(owner.RequestId,"send_file",JsonSerializer.SerializeToElement(new{filename="test.txt",text="test"})),ct)).Status);
        Assert.Equal(2,calls);
        var mention=new NpcGroupActionRequest(owner.RequestId,"send_conditional_mentions",JsonSerializer.SerializeToElement(new{target=new{kind="poll",poll_id="123",option_ids=new[]{"1"}},text="Test"}));
        Assert.Equal(fail?"uncertain":"ok",(await service.ExecuteAsync(mention,ct)).Status);
        Assert.Equal(fail?"uncertain":"ok",(await service.ExecuteAsync(mention,ct)).Status);
        Assert.Equal(3,calls);
        // Simulate prepared video transport; bytes are not sent to a real provider.
        var videoArgs=JsonSerializer.SerializeToElement(new {base64=Convert.ToBase64String(new byte[5*1024*1024]),duration_ms=90000,width=480,height=854,thumbnail="data:image/png;base64,AA=="});
        Assert.Equal("invalid",(await service.ExecuteAsync(new(owner.RequestId,"send_file",videoArgs),ct)).Status);
        var video=new NpcGroupActionRequest(owner.RequestId,"send_video",videoArgs);
        Assert.Equal(fail?"uncertain":"ok",(await service.ExecuteAsync(video,ct)).Status);
        Assert.Equal(fail?"uncertain":"ok",(await service.ExecuteAsync(video,ct)).Status);
        Assert.Equal(4,calls);
        var create=new NpcGroupActionRequest(owner.RequestId,"create_schedule",JsonSerializer.SerializeToElement(new {
            task="test",start_time=DateTimeOffset.UtcNow.AddMinutes(2).ToString("yyyy-MM-ddTHH:mm:sszzz"),repeat="once"}));
        var receipt=await service.ExecuteAsync(create,ct);
        Assert.Equal("ok",receipt.Status);Assert.NotNull(receipt.ReceiptId);
        Assert.Equal(receipt.ReceiptId,(await service.ExecuteAsync(create,ct)).ReceiptId);
        Assert.Equal("ok",(await service.ExecuteAsync(new(owner.RequestId,"cancel_schedule",JsonSerializer.SerializeToElement(new{schedule_id=receipt.ReceiptId})),ct)).Status);
        Assert.Equal(4,calls);
    }
    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    public async Task Scheduled_poll_executes_only_when_due_and_never_replays(bool uncertain,bool revoke)
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db=new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var schema=new NpcDotSchema();await schema.EnsureAsync(db,ct);
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["NpcDot:Enabled"]="true",["NpcDot:HostEnabled"]="true",["NpcDot:AccountId"]="100",
            ["NpcDot:OwnerId"]="200",["NPC_DOT_API_KEY"]=new string('a',32),["Zalo:CredentialEncryptionKey"]="test-only-key"
        }).Build();
        db.Users.Add(new User{Id="admin",Email="scheduled@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{AdminUserId="admin",AccountZaloId="100"});
        await db.SaveChangesAsync(ct);
        var access=new NpcDotAccess(db,config);
        await access.ExecuteCommandAsync("100","200","private","200","grant-admin","/npc grant 300 admin",ct);
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var route=await access.ResolveAsync(new NpcDotEvent("group","100","500","300","1","test"),ct);
        var job=new NpcDotJob{Id="schedule-test",Scope="group",AccountId="100",ThreadId="500",SenderId="300",
            MessageId="1",RequestId="req_"+new string('a',32),Status="waiting",RouteFingerprint=route!.Fingerprint,
            TextFingerprint="test",CreatedAt=now,ExpiresAt=now+180,NextAt=now};
        db.NpcDotJobs.Add(job);await db.SaveChangesAsync(ct);
        var providerCalls=0;
        using var client=new HttpClient(new Handler(async req=>{
            providerCalls++;
            Assert.Equal("/v1/npc-group-polls",req.RequestUri!.AbsolutePath);
            var body=await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("500",body.GetProperty("groupId").GetString());
            Assert.Equal("300",body.GetProperty("actorId").GetString());
            Assert.Equal("Sunday volleyball?",body.GetProperty("question").GetString());
            Assert.Equal(new[]{"Yes","No"},body.GetProperty("options").EnumerateArray().Select(x=>x.GetString()).ToArray());
            if(uncertain)throw new HttpRequestException("test ambiguous send");
            return new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new{created=true,mock=false,pollId="67890"})};
        })){BaseAddress=new Uri("http://localhost:3000/")};
        var zalo=new ZaloBridgeClient(client);
        var schedules=new NpcDotSchedule(db,config,schema,new ZaloCredentialProtector(config),new NpcDotWake(),zalo);
        var service=new NpcGroupAction(db,config,schema,zalo,NullLogger<NpcGroupAction>.Instance,schedules);
        var request=new NpcGroupActionRequest(job.RequestId,"create_schedule",JsonSerializer.SerializeToElement(new{
            task="Sunday poll",delay_seconds=120,repeat="once",
            native_action=new{type="create_poll",question="Sunday volleyball?",options=new[]{"Yes","No"},allow_multi_choices=false}}));
        var result=await service.ExecuteAsync(request,ct);
        Assert.Equal("ok",result.Status);
        Assert.Equal("create_poll",result.Data!.Value.GetProperty("kind").GetString());
        Assert.Equal(now+120,result.Data.Value.GetProperty("next_at").GetDateTimeOffset().ToUnixTimeSeconds());
        Assert.Equal(result.ReceiptId,(await service.ExecuteAsync(request,ct)).ReceiptId);
        Assert.False(await schedules.RunOneAsync(ct));Assert.Equal(0,providerCalls);
        var id=result.ReceiptId!;
        Assert.Equal("ok",(await schedules.ExecuteAsync(job,"manage_schedule",JsonSerializer.SerializeToElement(new{schedule_id=id,operation="pause"}),false,ct)).Status);
        Assert.False(await schedules.RunOneAsync(ct));
        Assert.Equal("ok",(await schedules.ExecuteAsync(job,"manage_schedule",JsonSerializer.SerializeToElement(new{schedule_id=id,operation="resume"}),false,ct)).Status);
        // Advance the stored deadline instead of sleeping two minutes in the unit test.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDotScheduledTasks" SET "NextAt"={now-1},"EndAt"={now-1} WHERE "Id"={id}
            """,ct);
        if(revoke)await access.ExecuteCommandAsync("100","200","private","200","revoke-admin","/npc revoke 300",ct);
        Assert.True(await schedules.RunOneAsync(ct));
        Assert.False(await schedules.RunOneAsync(ct));
        Assert.Equal(revoke?0:1,providerCalls);
        var runs=await db.Database.SqlQuery<NpcDotSchedule.RunRow>($"""
            SELECT * FROM "NpcDotScheduledRuns" WHERE "ScheduleId"={id}
            """).ToListAsync(ct);
        if(revoke)Assert.Empty(runs);
        else
        {
            var run=Assert.Single(runs);
            Assert.Equal(uncertain?"uncertain":"delivered",run.Status);
            Assert.Equal(uncertain?null:"67890",run.ReceiptId);
        }
        // A native action must not enqueue a second AI turn.
        Assert.Equal(1,await db.NpcDotJobs.CountAsync(ct));
    }

    private sealed class Handler(Func<HttpRequestMessage,Task<HttpResponseMessage>> send):HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)=>send(request); }
}
