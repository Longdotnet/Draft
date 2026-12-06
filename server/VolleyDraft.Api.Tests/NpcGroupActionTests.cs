using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Contracts;
using VolleyDraft.Api.Models;
using VolleyDraft.Api.Services;
using Xunit;
using Xunit.Abstractions;
using System.Diagnostics;

namespace VolleyDraft.Api.Tests;
public sealed class NpcGroupActionTests(ITestOutputHelper output)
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
    public async Task Domain_roster_and_preview_use_actual_group_actor_and_player_ids_without_writing()
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db=new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        db.Users.Add(new User{Id="admin",Email="domain@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{Id="conn",AdminUserId="admin",AccountZaloId="100"});
        db.MatchSessions.AddRange(
            new MatchSession{Id="session",Name="Trận tới",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="500",BotEnabled=true,StartTime=DateTimeOffset.UtcNow.AddDays(1)},
            new MatchSession{Id="foreign",Name="Trận nhóm khác",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="501",BotEnabled=true,StartTime=DateTimeOffset.UtcNow.AddDays(1)});
        db.PlayerProfiles.AddRange(new PlayerProfile{Id="p1",ZaloUserId="300",DisplayName="Pin"},new PlayerProfile{Id="p2",ZaloUserId="400",DisplayName="Pin"});
        db.SessionPlayers.AddRange(new SessionPlayer{Id="s1",SessionId="session",PlayerProfileId="p1",DisplayName="Pin"},
            new SessionPlayer{Id="s2",SessionId="session",PlayerProfileId="p2",DisplayName="Pin"},
            new SessionPlayer{Id="absent",SessionId="session",DisplayName="Absent",IsPresent=false},
            new SessionPlayer{Id="other",SessionId="foreign",DisplayName="Other"});
        await db.SaveChangesAsync(ct);
        var job=new NpcDotJob{AccountId="100",ThreadId="500",SenderId="300"};
        var domain=new NpcDraftDomain(db,job,null);
        var roster=await domain.ReadAsync("get_session_roster",JsonSerializer.SerializeToElement(new{session_id="session"}),ct);
        Assert.Equal("ok",roster.Status);
        var players=roster.Data!.Value.GetProperty("players").EnumerateArray().ToArray();
        Assert.Equal("s1",Assert.Single(players.Where(p=>p.GetProperty("is_self").GetBoolean())).GetProperty("player_id").GetString());
        Assert.All(players,p=>Assert.False(p.TryGetProperty("zaloUserId",out _)));
        Assert.Equal("rejected",(await domain.ReadAsync("get_session_roster",JsonSerializer.SerializeToElement(new{session_id="foreign"}),ct)).Status);
        Assert.Equal("invalid",(await domain.ReadAsync("get_session_roster",JsonSerializer.SerializeToElement(new{session_id="session",actor_id="400"}),ct)).Status);
        JsonElement Preview(string[] ids,string relation="together",string operation="set")=>JsonSerializer.SerializeToElement(new{session_id="session",player_ids=ids,relation,operation});
        var preview=await domain.ReadAsync("preview_team_relationship",Preview(["s1","s2"]),ct);
        Assert.Equal("ok",preview.Status);
        Assert.False(preview.Data!.Value.GetProperty("applied").GetBoolean());
        Assert.Equal(new[]{"s1","s2"},preview.Data.Value.GetProperty("player_ids").EnumerateArray().Select(p=>p.GetString()).OrderBy(p=>p).ToArray());
        Assert.Equal("ok",(await domain.ReadAsync("preview_team_relationship",Preview(["s1","s2"],"apart"),ct)).Status);
        Assert.Equal("rejected",(await domain.ReadAsync("preview_team_relationship",Preview(["s1","absent"]),ct)).Status);
        Assert.Equal("rejected",(await domain.ReadAsync("preview_team_relationship",Preview(["s1","other"]),ct)).Status);
        Assert.Equal("invalid",(await domain.ReadAsync("preview_team_relationship",Preview(["s1","s1"]),ct)).Status);
        var outsider=new NpcDraftDomain(db,new NpcDotJob{AccountId="100",ThreadId="500",SenderId="999"},null);
        Assert.Equal("forbidden",(await outsider.ReadAsync("preview_team_relationship",Preview(["s1","s2"]),ct)).Status);
        var session=await db.MatchSessions.SingleAsync(s=>s.Id=="session",ct);
        session.BotOperatorZaloUserIdsJson="[\"999\"]";
        await db.SaveChangesAsync(ct);
        Assert.Equal("ok",(await outsider.ReadAsync("preview_team_relationship",Preview(["s1","s2"]),ct)).Status);
        Assert.Empty(await db.TeamPreferenceGroups.ToListAsync(ct));
        Assert.Empty(await db.TeamSeparationConstraints.ToListAsync(ct));
        Assert.Empty(await db.ZaloBotConversationStates.ToListAsync(ct));
    }

    [Fact]
    public async Task Domain_reads_require_active_job_and_verified_group_membership()
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db=new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var schema=new NpcDotSchema(); await schema.EnsureAsync(db,ct);
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["NpcDot:Enabled"]="true",["NpcDot:HostEnabled"]="true",["NpcDot:AccountId"]="100",
            ["NpcDot:OwnerId"]="200",["NPC_DOT_API_KEY"]=new string('a',32)
        }).Build();
        db.Users.Add(new User{Id="admin",Email="domain-scope@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{Id="conn",AdminUserId="admin",AccountZaloId="100"});
        db.MatchSessions.Add(new MatchSession{Id="session",Name="Trận test",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="500",BotEnabled=true});
        await db.SaveChangesAsync(ct);
        var route=await new NpcDotAccess(db,config).ResolveAsync(new NpcDotEvent("group","100","500","200","1","test"),ct);
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var job=new NpcDotJob{Id="domain-test",Scope="group",AccountId="100",ThreadId="500",SenderId="200",MessageId="1",
            RequestId="req_"+new string('b',32),Status="waiting",RouteFingerprint=route!.Fingerprint,TextFingerprint="test",CreatedAt=now,ExpiresAt=now+180};
        db.NpcDotJobs.Add(job);await db.SaveChangesAsync(ct);
        var membership=false;var calls=0;
        using var client=new HttpClient(new Handler(async req=>{
            calls++;
            Assert.Equal("/v1/npc-group-actions",req.RequestUri!.AbsolutePath);
            var body=await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("verify_membership",body.GetProperty("action").GetString());
            Assert.Equal("500",body.GetProperty("groupId").GetString());
            Assert.Equal("200",body.GetProperty("actorId").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new{status=membership?"ok":"rejected"})};
        })){BaseAddress=new Uri("http://localhost:3000/")};
        var service=new NpcGroupAction(db,config,schema,new ZaloBridgeClient(client),NullLogger<NpcGroupAction>.Instance);
        var request=new NpcGroupActionRequest(job.RequestId,"get_session_roster",JsonSerializer.SerializeToElement(new{session_id="session"}));
        Assert.Equal("forbidden",(await service.ExecuteAsync(request,ct)).Status);
        membership=true;
        Assert.Equal("ok",(await service.ExecuteAsync(request,ct)).Status);
        Assert.Equal(2,calls);
        job.MessageId="schedule:1";await db.SaveChangesAsync(ct);
        Assert.Equal("forbidden",(await service.ExecuteAsync(request,ct)).Status);
        job.MessageId="1";job.Status="done";await db.SaveChangesAsync(ct);
        Assert.Equal("inactive",(await service.ExecuteAsync(request,ct)).Status);
        Assert.Equal(2,calls);
    }

    [Fact]
    public async Task Draft_proposal_requires_actual_actor_quote_and_applies_exactly_once()
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db=new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var schema=new NpcDotSchema();await schema.EnsureAsync(db,ct);
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["NpcDot:Enabled"]="true",["NpcDot:HostEnabled"]="true",["NpcDot:AccountId"]="100",
            ["NpcDot:OwnerId"]="200",["NPC_DOT_API_KEY"]=new string('a',32),
            ["NpcDot:DraftDomainWritesEnabled"]="true"
        }).Build();
        db.Users.Add(new User{Id="admin",Email="proposal@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{Id="conn",AdminUserId="admin",AccountZaloId="100"});
        db.MatchSessions.Add(new MatchSession{Id="session",Name="Trận test",AdminUserId="admin",
            ZaloConnectionId="conn",ZaloGroupId="500",BotEnabled=true,StartTime=DateTimeOffset.UtcNow.AddDays(1),TeamCount=2,TeamSize=2});
        db.PlayerProfiles.AddRange(new PlayerProfile{Id="profile1",ZaloUserId="200",DisplayName="A"},
            new PlayerProfile{Id="profile2",ZaloUserId="300",DisplayName="B"});
        db.SessionPlayers.AddRange(new SessionPlayer{Id="p1",SessionId="session",PlayerProfileId="profile1",DisplayName="A",Score=2},
            new SessionPlayer{Id="p2",SessionId="session",PlayerProfileId="profile2",DisplayName="B",Score=2},
            new SessionPlayer{Id="p3",SessionId="session",DisplayName="C",Score=2},
            new SessionPlayer{Id="p4",SessionId="session",DisplayName="D",Score=2});
        await db.SaveChangesAsync(ct);
        var access=new NpcDotAccess(db,config);
        await access.ExecuteCommandAsync("100","200","private","200","grant","/npc grant 300 member",ct);
        async Task<NpcDotJob> Add(string id,string actor)
        {
            var route=await access.ResolveAsync(new NpcDotEvent("group","100","500",actor,id,"test"),ct);
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var job=new NpcDotJob{Id=id,Scope="group",AccountId="100",ThreadId="500",SenderId=actor,MessageId=id,
                RequestId="req_"+id.PadLeft(32,'0'),Status="waiting",RouteFingerprint=route!.Fingerprint,
                TextFingerprint="test",CreatedAt=now,ExpiresAt=now+180,NextAt=now};
            db.NpcDotJobs.Add(job);await db.SaveChangesAsync(ct);return job;
        }
        var quoteCalls=0;
        using var client=new HttpClient(new Handler(async req=>{
            Assert.Equal("/v1/npc-group-actions",req.RequestUri!.AbsolutePath);
            var body=await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("500",body.GetProperty("groupId").GetString());
            var action=body.GetProperty("action").GetString();
            if(action=="verify_membership")
                return new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new{status="ok"})};
            Assert.Equal("quote_reply",action);
            quoteCalls++;
            var text=body.GetProperty("args").GetProperty("text").GetString()!;
            Assert.Contains("Reply trực tiếp",text);
            return new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new{status="ok",receiptId=(9000+quoteCalls).ToString()})};
        })){BaseAddress=new Uri("http://localhost:3000/")};
        var zalo=new ZaloBridgeClient(client);
        var history=new ZaloBotActionHistoryService(db,NullLogger<ZaloBotActionHistoryService>.Instance);
        var service=new NpcGroupAction(db,config,schema,zalo,NullLogger<NpcGroupAction>.Instance,history:history);
        var source=await Add("1","200");
        JsonElement Plan(string relation="together",string operation="set")=>JsonSerializer.SerializeToElement(
            new{session_id="session",player_ids=new[]{"p1","p2"},relation,operation});
        Task<NpcGroupActionResult> Execute(NpcDotJob job,string action,JsonElement args)=>
            service.ExecuteAsync(new(job.RequestId,action,args),ct);
        var prepare=await Execute(source,"prepare_team_relationship",Plan());
        Assert.Equal("ok",prepare.Status);
        Assert.False(prepare.Data!.Value.GetProperty("applied").GetBoolean());
        Assert.Equal(prepare.ReceiptId,(await Execute(source,"prepare_team_relationship",Plan())).ReceiptId);
        Assert.Equal(1,quoteCalls);
        Assert.Empty(await db.TeamPreferenceGroups.ToListAsync(ct));
        var proposal=JsonSerializer.SerializeToElement(new{proposal_id=prepare.ReceiptId});
        Assert.Equal("actual_confirmation_required",(await new NpcDraftDomainWorkflow(db,source,zalo,null,history).CommitAsync(proposal,ct)).Reason);
        Assert.Equal("actual_confirmation_required",(await Execute(source,"commit_team_relationship",proposal)).Reason);
        var other=await Add("2","300");
        var confirm=await Add("3","200");
        ZaloIncomingMessageEvent Reply(NpcDotJob job,string text,string quoteId,string quoteSender="100")=>new(
            "100","100","500",job.MessageId,job.SenderId,"Actor",text,[],true,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            new(quoteId,quoteSender,"Bot","Preview","text",null,null));
        Assert.Equal("proposal_not_found",(await Execute(other,"get_draft_proposal",proposal)).Reason);
        await NpcDraftDomainWorkflow.BindConfirmationAsync(db,Reply(other,"đồng ý","9001"),other.Id,ct);
        await NpcDraftDomainWorkflow.BindConfirmationAsync(db,Reply(confirm,"đồng ý","9999"),confirm.Id,ct);
        await NpcDraftDomainWorkflow.BindConfirmationAsync(db,Reply(confirm,"đồng ý","9001","300"),confirm.Id,ct);
        await NpcDraftDomainWorkflow.BindConfirmationAsync(db,Reply(confirm,"đồng ý nhưng để mai","9001"),confirm.Id,ct);
        var metadata=new Dictionary<string,object>();
        await NpcDraftDomainWorkflow.AddBoundMetadataAsync(db,confirm,metadata,ct);
        Assert.Empty(metadata);
        await NpcDraftDomainWorkflow.BindConfirmationAsync(db,Reply(confirm,"đồng ý","9001"),confirm.Id,ct);
        await NpcDraftDomainWorkflow.AddBoundMetadataAsync(db,confirm,metadata,ct);
        Assert.Equal(prepare.ReceiptId,metadata["draft_proposal_id"]);
        Assert.Equal("confirmed",metadata["draft_proposal_status"]);
        var commit=await Execute(confirm,"commit_team_relationship",proposal);
        Assert.Equal("ok",commit.Status);
        Assert.True(commit.Data!.Value.GetProperty("applied").GetBoolean());
        Assert.Equal(commit.ReceiptId,(await Execute(confirm,"commit_team_relationship",proposal)).ReceiptId);
        Assert.Single(await db.TeamPreferenceGroups.ToListAsync(ct));
        Assert.Equal(2,await db.TeamPreferenceGroupPlayers.CountAsync(ct));
        Assert.Single(await db.ZaloBotActionHistory.ToListAsync(ct));

        var changeSource=await Add("4","200");
        var change=await Execute(changeSource,"prepare_team_relationship",Plan("apart","change"));
        Assert.Equal("ok",change.Status);
        var changeArgs=JsonSerializer.SerializeToElement(new{proposal_id=change.ReceiptId});
        var cancel=await Add("5","200");
        await NpcDraftDomainWorkflow.BindConfirmationAsync(db,Reply(cancel,"huỷ","9002"),cancel.Id,ct);
        Assert.Equal("proposal_not_active",(await Execute(cancel,"commit_team_relationship",changeArgs)).Reason);
        Assert.Single(await db.TeamPreferenceGroups.ToListAsync(ct));
        Assert.Empty(await db.TeamSeparationConstraints.ToListAsync(ct));

        var driftSource=await Add("6","200");
        var drift=await Execute(driftSource,"prepare_team_relationship",Plan("apart","change"));
        Assert.Equal("ok",drift.Status);
        await db.SessionPlayers.Where(x=>x.Id=="p2").ExecuteUpdateAsync(u=>u.SetProperty(x=>x.IsPresent,false),ct);
        var driftConfirm=await Add("7","200");
        await NpcDraftDomainWorkflow.BindConfirmationAsync(db,Reply(driftConfirm,"đồng ý","9003"),driftConfirm.Id,ct);
        var driftResult=await Execute(driftConfirm,"commit_team_relationship",JsonSerializer.SerializeToElement(new{proposal_id=drift.ReceiptId}));
        Assert.Equal("rejected",driftResult.Status);
        Assert.Empty(await db.TeamSeparationConstraints.ToListAsync(ct));
        Assert.Single(await db.ZaloBotActionHistory.ToListAsync(ct));

        await db.SessionPlayers.Where(x=>x.Id=="p2").ExecuteUpdateAsync(u=>u.SetProperty(x=>x.IsPresent,true),ct);
        async Task ApplyRelationship(string sourceId,string confirmationId,string relation,string operation)
        {
            var start=await Add(sourceId,"200");
            var proposed=await Execute(start,"prepare_team_relationship",Plan(relation,operation));
            Assert.Equal("ok",proposed.Status);
            var approved=await Add(confirmationId,"200");
            await NpcDraftDomainWorkflow.BindConfirmationAsync(db,Reply(approved,"đồng ý",(9000+quoteCalls).ToString()),approved.Id,ct);
            var applied=await Execute(approved,"commit_team_relationship",JsonSerializer.SerializeToElement(new{proposal_id=proposed.ReceiptId}));
            Assert.Equal("ok",applied.Status);
            Assert.True(applied.Data!.Value.GetProperty("applied").GetBoolean());
        }
        await ApplyRelationship("8","9","apart","change");
        Assert.Empty(await db.TeamPreferenceGroups.ToListAsync(ct));
        Assert.Single(await db.TeamSeparationConstraints.ToListAsync(ct));
        await ApplyRelationship("10","11","together","change");
        Assert.Single(await db.TeamPreferenceGroups.ToListAsync(ct));
        Assert.Empty(await db.TeamSeparationConstraints.ToListAsync(ct));
        await ApplyRelationship("12","13","together","clear");
        Assert.Empty(await db.TeamPreferenceGroups.ToListAsync(ct));
        await ApplyRelationship("14","15","apart","set");
        Assert.Single(await db.TeamSeparationConstraints.ToListAsync(ct));
        await ApplyRelationship("16","17","apart","clear");
        Assert.Empty(await db.TeamSeparationConstraints.ToListAsync(ct));
        Assert.Equal(6,await db.ZaloBotActionHistory.CountAsync(ct));
    }

    [Theory]
    [InlineData(6)]
    [InlineData(18)]
    public async Task Dot_draft_requires_bound_approval_and_sends_real_court_index_payload_without_redrafting(int playerCount)
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db=new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        await DatabaseSchemaPatch.EnsureLatestAsync(db);
        var schema=new NpcDotSchema();await schema.EnsureAsync(db,ct);
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["NpcDot:Enabled"]="true",["NpcDot:HostEnabled"]="true",["NpcDot:AccountId"]="100",
            ["NpcDot:OwnerId"]="200",["NPC_DOT_API_KEY"]=new string('a',32),
            ["NpcDot:DraftDomainWritesEnabled"]="true",["Zalo:CredentialEncryptionKey"]="draft-test-key"
        }).Build();
        var protector=new ZaloCredentialProtector(config);
        db.Users.Add(new User{Id="admin",Email="auto-draft@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{Id="conn",AdminUserId="admin",AccountZaloId="100",EncryptedCredentials=protector.Protect("{}")});
        await db.SaveChangesAsync(ct);
        var engine=new SessionDraftService(db);
        var created=await engine.CreateSessionAsync("admin",new CreateSessionRequest("Trận test MCP",3,playerCount/3));
        Assert.True(created.IsSuccess,created.Error);
        var sessionId=created.Value!.Id;
        var session=await db.MatchSessions.SingleAsync(x=>x.Id==sessionId,ct);
        session.ZaloConnectionId="conn";session.ZaloGroupId="500";session.BotEnabled=true;
        session.StartTime=DateTimeOffset.UtcNow.AddHours(2);session.BotOperatorZaloUserIdsJson="[\"200\"]";
        await db.SaveChangesAsync(ct);
        for(var i=1;i<=playerCount;i++)
            Assert.True((await engine.AddPlayerAsync("admin",sessionId,new AddPlayerRequest("Player "+i,PlayerRole.New,PlayerLevel.New,PlayerGender.Male))).IsSuccess);
        db.ChangeTracker.Clear();
        var access=new NpcDotAccess(db,config);
        await access.ExecuteCommandAsync("100","200","private","200","grant","/npc grant 300 member",ct);
        async Task<NpcDotJob> Add(string id,string actor="200")
        {
            var route=await access.ResolveAsync(new NpcDotEvent("group","100","500",actor,id,"test"),ct);
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var job=new NpcDotJob{Id=id,Scope="group",AccountId="100",ThreadId="500",SenderId=actor,MessageId=id,
                RequestId="req_"+id.PadLeft(32,'0'),Status="waiting",RouteFingerprint=route!.Fingerprint,
                TextFingerprint="test",CreatedAt=now,ExpiresAt=now+180,NextAt=now};
            db.NpcDotJobs.Add(job);await db.SaveChangesAsync(ct);return job;
        }
        var quotes=0;var imageCalls=0;var imageDelivered=true;var textReplies=new List<string>();
        using var client=new HttpClient(new Handler(async req=>{
            var body=await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if(req.RequestUri!.AbsolutePath=="/v1/npc-group-actions")
            {
                Assert.Equal("500",body.GetProperty("groupId").GetString());
                if(body.GetProperty("action").GetString()=="verify_membership")
                    return new(HttpStatusCode.OK){Content=JsonContent.Create(new{status="ok"})};
                Assert.Equal("quote_reply",body.GetProperty("action").GetString());
                Assert.True(body.GetProperty("args").GetProperty("text").GetString()!.Contains("Court Index") ||
                    body.GetProperty("args").GetProperty("text").GetString()!.Contains("Chọn đại diện"));
                return new(HttpStatusCode.OK){Content=JsonContent.Create(new{status="ok",receiptId=(8000+ ++quotes).ToString()})};
            }
            if(req.RequestUri.AbsolutePath=="/v1/groups/500/roles")
                return new(HttpStatusCode.OK){Content=JsonContent.Create(new BridgeGroupRoles("500","200",[]))};
            if(req.RequestUri.AbsolutePath=="/v1/group-members")
                return new(HttpStatusCode.OK){Content=JsonContent.Create(new BridgeMembersResponse([]))};
            Assert.Equal("/v1/group-messages",req.RequestUri.AbsolutePath);
            Assert.Equal("500",body.GetProperty("groupId").GetString());
            if(!body.TryGetProperty("imageBase64",out var imageValue)||imageValue.ValueKind!=JsonValueKind.String)
            {
                textReplies.Add(body.GetProperty("message").GetString()!);
                return new(HttpStatusCode.OK){Content=JsonContent.Create(new{sent=true,mock=false,messageId="9500"})};
            }
            Assert.Equal("court-index.png",body.GetProperty("imageFileName").GetString());
            var bytes=Convert.FromBase64String(body.GetProperty("imageBase64").GetString()!);
            Assert.True(bytes.Length>1000);Assert.Equal(new byte[]{137,80,78,71,13,10,26,10},bytes.Take(8).ToArray());
            imageCalls++;
            await Task.Delay(TimeSpan.FromSeconds(2),ct);
            return new(HttpStatusCode.OK){Content=JsonContent.Create(new{sent=true,mock=false,messageId=(9000+imageCalls).ToString(),imageDelivered})};
        })){BaseAddress=new Uri("http://localhost:3000/")};
        var zalo=new ZaloBridgeClient(client);
        var integration=new ZaloIntegrationService(db,zalo,protector,null!,null!,null!);
        var history=new ZaloBotActionHistoryService(db,NullLogger<ZaloBotActionHistoryService>.Instance);
        using var cache=new MemoryCache(new MemoryCacheOptions());
        var cards=new ZaloTeamCardService(db,integration,config,new Factory(client),cache,NullLogger<ZaloTeamCardService>.Instance);
        var service=new NpcGroupAction(db,config,schema,zalo,NullLogger<NpcGroupAction>.Instance,integration:integration,history:history,cards:cards);
        var args=JsonSerializer.SerializeToElement(new{session_id=sessionId});
        Task<NpcGroupActionResult> Execute(NpcDotJob job,string action,JsonElement payload)=>service.ExecuteAsync(new(job.RequestId,action,payload),ct);
        var member=await Add("21","300");
        Assert.Equal("rejected",(await Execute(member,"prepare_auto_draft",args)).Status);
        var captainJob=await Add("25");
        var eligible=await Execute(captainJob,"get_captains",args);
        Assert.Equal("ok",eligible.Status);
        var ids=eligible.Data!.Value.GetProperty("eligible_players").EnumerateArray().Take(3)
            .Select(p=>p.GetProperty("player_id").GetString()!).ToArray();
        Assert.Equal(3,ids.Length);
        var captainArgs=JsonSerializer.SerializeToElement(new{session_id=sessionId,player_ids=ids});
        Assert.Equal("rejected",(await Execute(member,"prepare_manual_captains",captainArgs)).Status);
        var captainPreview=await Execute(captainJob,"prepare_manual_captains",captainArgs);
        Assert.Equal("ok",captainPreview.Status);Assert.Equal(1,quotes);
        var captainProposal=JsonSerializer.SerializeToElement(new{proposal_id=captainPreview.ReceiptId});
        Assert.Equal("actual_confirmation_required",(await Execute(captainJob,"commit_manual_captains",captainProposal)).Reason);
        var captainApproval=await Add("26");
        await NpcDraftDomainWorkflow.BindConfirmationAsync(db,new ZaloIncomingMessageEvent("100","100","500",captainApproval.MessageId,"200","Actor","đồng ý",[],true,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),new("8001","100","Bott","preview","text",null,null)),captainApproval.Id,ct);
        var captainResult=await Execute(captainApproval,"commit_manual_captains",captainProposal);
        Assert.Equal("ok",captainResult.Status);
        Assert.Equal("CaptainSelection",captainResult.Data!.Value.GetProperty("status").GetString());
        Assert.Equal(ids,(await db.Teams.AsNoTracking().Where(t=>t.SessionId==sessionId).OrderBy(t=>t.Name)
            .Select(t=>t.CaptainSessionPlayerId).ToListAsync(ct)).ToArray());
        Assert.Equal(captainResult.ReceiptId,(await Execute(captainApproval,"commit_manual_captains",captainProposal)).ReceiptId);
        var source=await Add("22");
        var ready=await Execute(source,"get_draft_readiness",args);
        Assert.Equal("ok",ready.Status);Assert.True(ready.Data!.Value.GetProperty("ready").GetBoolean());
        var beforeResult=await Execute(source,"get_draft_result",args);
        Assert.Equal("ok",beforeResult.Status);
        Assert.False(beforeResult.Data!.Value.GetProperty("draft_completed").GetBoolean());
        Assert.Equal(playerCount,beforeResult.Data.Value.GetProperty("roster").GetArrayLength());
        var date=session.StartTime!.Value.ToOffset(TimeSpan.FromHours(7)).ToString("yyyy-MM-dd");
        var dateResult=await Execute(source,"get_draft_result",JsonSerializer.SerializeToElement(new{local_date=date}));
        Assert.Equal(sessionId,dateResult.Data!.Value.GetProperty("session_id").GetString());
        Assert.False(dateResult.Data.Value.GetProperty("draft_completed").GetBoolean());
        var prepare=await Execute(source,"prepare_auto_draft",args);
        Assert.Equal("ok",prepare.Status);Assert.Equal(2,quotes);Assert.Equal(0,imageCalls);
        var proposal=JsonSerializer.SerializeToElement(new{proposal_id=prepare.ReceiptId});
        Assert.Equal("actual_confirmation_required",(await Execute(source,"commit_auto_draft",proposal)).Reason);
        var approved=await Add("23");
        await NpcDraftDomainWorkflow.BindConfirmationAsync(db,new ZaloIncomingMessageEvent("100","100","500",approved.MessageId,"200","Actor","đồng ý",[],true,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),new("8002","100","Bott","preview","text",null,null)),approved.Id,ct);
        var metadata=new Dictionary<string,object>();await NpcDraftDomainWorkflow.AddBoundMetadataAsync(db,approved,metadata,ct);
        Assert.Equal("auto_draft",metadata["draft_proposal_kind"]);
        var timer=Stopwatch.StartNew();
        var commit=await Execute(approved,"commit_auto_draft",proposal);
        output.WriteLine($"BENCHMARK local draft commit players={playerCount} (no render/upload): {timer.ElapsedMilliseconds} ms");
        Assert.Equal("ok",commit.Status);Assert.True(commit.Data!.Value.GetProperty("applied").GetBoolean());
        Assert.Equal("Finished",commit.Data.Value.GetProperty("status").GetString());
        Assert.Equal("queued",commit.Data.Value.GetProperty("image_delivery_status").GetString());
        Assert.Equal(0,imageCalls);
        Assert.Equal(commit.ReceiptId,(await Execute(approved,"commit_auto_draft",proposal)).ReceiptId);
        var sameCard=await Execute(approved,"publish_draft_card",args);
        Assert.Equal(commit.Data.Value.GetProperty("card_job_id").GetString(),sameCard.ReceiptId);
        Assert.Equal(0,imageCalls);
        Assert.Equal(SessionStatus.Finished,(await db.MatchSessions.AsNoTracking().SingleAsync(x=>x.Id==sessionId,ct)).Status);
        Assert.Equal("draft_already_started",(await Execute(await Add("27"),"prepare_manual_captains",captainArgs)).Reason);
        Assert.Equal(playerCount,await db.DraftSlots.CountAsync(x=>x.SessionId==sessionId&&x.AssignedTeamId!=null,ct));
        Assert.Single(await db.ZaloBotActionHistory.Where(x=>x.SessionId==sessionId&&x.ActionType=="AutoDraft").ToListAsync(ct));
        // The text/receipt is recoverable even when the Dot turn deadline has
        // already elapsed. An independent card job survives that deadline.
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await db.NpcDotJobs.Where(j=>j.Id!=approved.Id).ExecuteUpdateAsync(s=>s.SetProperty(j=>j.Status,"done"),ct);
        await db.NpcDotJobs.Where(j=>j.Id==approved.Id).ExecuteUpdateAsync(s=>s.SetProperty(j=>j.CreatedAt,now-181)
            .SetProperty(j=>j.ExpiresAt,now+600).SetProperty(j=>j.NextAt,now),ct);
        using var sidecar=new HttpClient(new Handler(req=>{
            Assert.Equal(HttpMethod.Get,req.Method);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new{
                request_id=approved.RequestId,channel="npc-group",subscription_id="sub_"+new string('a',64),
                reply_status="pending",delivery_status="accepted"})});
        }));
        var relay=new NpcDotRelay(db,config,protector,new Factory(sidecar),zalo,schema,new NpcDotWake(),NullLogger<NpcDotRelay>.Instance);
        Assert.True(await relay.RunOneAsync(ct));
        Assert.True(await relay.RunOneAsync(ct));
        Assert.Contains("Đã lưu kết quả chia đội",Assert.Single(textReplies));
        Assert.Equal(0,imageCalls);
        var worker=new NpcDraftCardQueue(db,config,zalo,cards,history,NullLogger<NpcDraftCardQueue>.Instance);
        timer.Restart();
        Assert.True(await worker.RunOneAsync(ct));
        output.WriteLine($"BENCHMARK local card worker players={playerCount} (includes simulated 2s upload): {timer.ElapsedMilliseconds} ms");
        Assert.Equal(1,imageCalls);
        Assert.False(await worker.RunOneAsync(ct));
        var statusJob=await Add("28");
        var status=await Execute(statusJob,"get_draft_proposal",proposal);
        Assert.Equal("delivered",status.Data!.Value.GetProperty("image_delivery_status").GetString());
        Assert.Equal("9001",status.Data.Value.GetProperty("provider_message_id").GetString());
        var saved=await Execute(statusJob,"get_draft_result",args);
        Assert.True(saved.Data!.Value.GetProperty("draft_completed").GetBoolean());
        Assert.Equal("delivered",saved.Data.Value.GetProperty("image_delivery_status").GetString());
        var resend=await Add("24");
        imageDelivered=false;
        var result=await Execute(resend,"publish_draft_card",args);
        Assert.Equal("ok",result.Status);
        Assert.Equal("queued",result.Data!.Value.GetProperty("image_delivery_status").GetString());
        Assert.Equal(1,imageCalls);
        Assert.True(await worker.RunOneAsync(ct));
        Assert.Equal(2,imageCalls);
        var failed=await NpcDraftCardQueue.ReadAsync(db,result.ReceiptId!,ct);
        Assert.Equal("uncertain",failed!.Status);
        Assert.Equal(result.ReceiptId,(await Execute(resend,"publish_draft_card",args)).ReceiptId);
        Assert.False(await worker.RunOneAsync(ct));
        Assert.Equal(2,imageCalls);
        var stale=await Execute(await Add("29"),"publish_draft_card",args);
        Assert.Equal("queued",stale.Data!.Value.GetProperty("image_delivery_status").GetString());
        await db.Teams.Where(t=>t.SessionId==sessionId).ExecuteUpdateAsync(s=>s.SetProperty(t=>t.TotalAverageScore,t=>t.TotalAverageScore+1),ct);
        Assert.True(await worker.RunOneAsync(ct));
        Assert.Equal("failed",(await NpcDraftCardQueue.ReadAsync(db,stale.ReceiptId!,ct))!.Status);
        Assert.Equal(2,imageCalls);
        Assert.Single(await db.ZaloBotActionHistory.Where(x=>x.SessionId==sessionId&&x.ActionType=="AutoDraft").ToListAsync(ct));
    }

    private sealed class Factory(HttpClient client):IHttpClientFactory {public HttpClient CreateClient(string name)=>client;}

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

    [Fact]
    public async Task Settlement_domain_preserves_scope_permissions_cash_and_receipts()
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db=new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var schema=new NpcDotSchema();await schema.EnsureAsync(db,ct);
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["NpcDot:Enabled"]="true",["NpcDot:HostEnabled"]="true",["NpcDot:AccountId"]="100",
            ["NpcDot:OwnerId"]="200",["NPC_DOT_API_KEY"]=new string('a',32),
            ["NpcDot:DraftDomainWritesEnabled"]="true",["Public:BaseUrl"]="https://draft.example.test"
        }).Build();
        db.Users.Add(new User{Id="admin",Email="settlement-domain@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{Id="conn",AdminUserId="admin",AccountZaloId="100"});
        db.MatchSessions.AddRange(
            new MatchSession{Id="session",Name="Trận test",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="500",BotEnabled=true,BotOperatorZaloUserIdsJson="[\"200\"]"},
            new MatchSession{Id="foreign",Name="Nhóm khác",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="501",BotEnabled=true,BotOperatorZaloUserIdsJson="[\"200\"]"});
        db.PlayerProfiles.Add(new PlayerProfile{Id="profile",ZaloUserId="300",DisplayName="Pin"});
        db.SessionPlayers.AddRange(new SessionPlayer{Id="player",SessionId="session",DisplayName="Pin",PlayerProfileId="profile"},
            new SessionPlayer{Id="guest",SessionId="session",DisplayName="Guest",IsPresent=true},
            new SessionPlayer{Id="absent",SessionId="session",DisplayName="Absent",IsPresent=false});
        await db.SaveChangesAsync(ct);
        var access=new NpcDotAccess(db,config);
        await access.ExecuteCommandAsync("100","200","private","200","grant","/npc grant 300 member",ct);
        async Task<NpcDotJob> Add(string id,string actor="200")
        {
            var route=await access.ResolveAsync(new NpcDotEvent("group","100","500",actor,id,"test"),ct);
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var j=new NpcDotJob{Id=id,Scope="group",AccountId="100",ThreadId="500",SenderId=actor,MessageId=id,
                RequestId="req_"+id.PadLeft(32,'0'),Status="waiting",RouteFingerprint=route!.Fingerprint,
                TextFingerprint="test",CreatedAt=now,ExpiresAt=now+180,NextAt=now};
            db.NpcDotJobs.Add(j);await db.SaveChangesAsync(ct);return j;
        }
        var sent=0;var delivered=true;var membership=true;var quotes=0;
        using var client=new HttpClient(new Handler(async req=>{
            var body=await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("500",body.GetProperty("groupId").GetString());
            if(req.RequestUri!.AbsolutePath=="/v1/npc-group-actions")
            {
                if(body.GetProperty("action").GetString()=="quote_reply")
                    return new(HttpStatusCode.OK){Content=JsonContent.Create(new{status="ok",receiptId=(8000+ ++quotes).ToString()})};
                Assert.Equal("verify_membership",body.GetProperty("action").GetString());
                return new(HttpStatusCode.OK){Content=JsonContent.Create(new{status=membership?"ok":"rejected"})};
            }
            Assert.Equal("/v1/group-messages",req.RequestUri.AbsolutePath);
            Assert.Equal("settlement.png",body.GetProperty("imageFileName").GetString());
            var bytes=Convert.FromBase64String(body.GetProperty("imageBase64").GetString()!);
            Assert.Equal(new byte[]{137,80,78,71,13,10,26,10},bytes.Take(8).ToArray());
            sent++;
            return new(HttpStatusCode.OK){Content=JsonContent.Create(new{sent=true,mock=false,messageId=(9000+sent).ToString(),imageDelivered=delivered})};
        })){BaseAddress=new Uri("http://localhost:3000/")};
        var service=new NpcGroupAction(db,config,schema,new ZaloBridgeClient(client),NullLogger<NpcGroupAction>.Instance);
        Task<NpcGroupActionResult> Call(NpcDotJob j,string action,object args)=>service.ExecuteAsync(new(j.RequestId,action,JsonSerializer.SerializeToElement(args)),ct);
        var fee=new{session_id="session",amount_per_full_slot=60000};
        var member=await Add("101","300");
        Assert.Equal("rejected",(await Call(member,"create_settlement",fee)).Status);
        Assert.Equal("rejected",(await Call(await Add("102"),"create_settlement",new{session_id="foreign",amount_per_full_slot=60000})).Status);
        Assert.Equal("invalid",(await Call(await Add("103"),"create_settlement",new{session_id="session",amount_per_full_slot=-1})).Status);
        Assert.Empty(await db.MatchSettlements.ToListAsync(ct));
        var owner=await Add("104");
        var created=await Call(owner,"create_settlement",fee);
        Assert.Equal("ok",created.Status);Assert.True(created.Data!.Value.GetProperty("applied").GetBoolean());
        Assert.Equal(120000m,created.Data.Value.GetProperty("total_due").GetDecimal());
        Assert.Equal(created.ReceiptId,(await Call(owner,"create_settlement",fee)).ReceiptId);
        Assert.Equal("conflict",(await Call(owner,"create_settlement",new{session_id="session",amount_per_full_slot=90000})).Status);
        Assert.Equal("rejected",(await Call(await Add("105"),"create_settlement",new{session_id="session",amount_per_full_slot=90000})).Status);
        var saved=await db.MatchSettlements.AsNoTracking().Include(x=>x.Entries).SingleAsync(ct);
        Assert.Equal(60000m,saved.AmountPerFullSlot);Assert.Equal(2,saved.Entries.Count);
        Assert.All(saved.Entries,x=>Assert.Equal(SettlementPaymentStatus.Unpaid,x.PaymentStatus));
        var read=await Call(member,"get_settlement",new{session_id="session",view="payments"});
        Assert.Equal("ok",read.Status);Assert.Equal(2,read.Data!.Value.GetProperty("entries").GetArrayLength());
        Assert.DoesNotContain("zalo",read.Data.Value.GetRawText(),StringComparison.OrdinalIgnoreCase);
        Assert.Equal("forbidden",(await Call(member,"get_settlement",new{session_id="session",view="summary"})).Status);
        Assert.Equal("ok",(await Call(owner,"get_settlement",new{session_id="session",view="summary"})).Status);
        var entry=saved.Entries.Single(e=>e.SessionPlayerId=="player");
        var payment=new{session_id="session",entry_id=entry.Id,paid=true,amount_received=65000};
        Assert.Equal("rejected",(await Call(member,"prepare_settlement_payment",payment)).Status);
        var prepareJob=await Add("108");
        var prepared=await Call(prepareJob,"prepare_settlement_payment",payment);
        Assert.Equal("ok",prepared.Status);
        Assert.False(prepared.Data!.Value.GetProperty("applied").GetBoolean());
        var proposal=new{proposal_id=prepared.ReceiptId};
        Assert.Equal("rejected",(await Call(prepareJob,"commit_settlement_payment",proposal)).Status);
        var approved=await Add("109");
        await NpcDraftDomainWorkflow.BindConfirmationAsync(db,new ZaloIncomingMessageEvent("100","100","500",approved.MessageId,"200","Actor","đồng ý",[],true,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),new("8001","100","Bott","preview","text",null,null)),approved.Id,ct);
        var paid=await Call(approved,"commit_settlement_payment",proposal);
        Assert.Equal("ok",paid.Status);
        Assert.Equal(65000m,paid.Data!.Value.GetProperty("actual_paid_amount").GetDecimal());
        Assert.Equal(paid.ReceiptId,(await Call(approved,"commit_settlement_payment",proposal)).ReceiptId);
        Assert.Equal("rejected",(await Call(member,"publish_settlement_card",new{session_id="session",view="summary"})).Status);
        Assert.Equal(0,sent);
        var publish=await Add("106");
        var card=await Call(publish,"publish_settlement_card",new{session_id="session",view="payments"});
        Assert.Equal("ok",card.Status);Assert.Equal("9001",card.Data!.Value.GetProperty("provider_message_id").GetString());
        Assert.Equal(card.ReceiptId,(await Call(publish,"publish_settlement_card",new{session_id="session",view="payments"})).ReceiptId);
        Assert.Equal(1,sent);
        delivered=false;
        var unknown=await Add("107");
        Assert.Equal("uncertain",(await Call(unknown,"publish_settlement_card",new{session_id="session",view="summary"})).Status);
        Assert.Equal("uncertain",(await Call(unknown,"publish_settlement_card",new{session_id="session",view="summary"})).Status);
        Assert.Equal(2,sent);
        membership=false;
        Assert.Equal("forbidden",(await Call(owner,"get_settlement",new{session_id="session"})).Status);
        Assert.Single(await db.MatchSettlements.ToListAsync(ct));
    }

    [Fact]
    public async Task Draft_session_command_reads_return_actual_schedule_venue_poll_and_qr_only_for_original_group()
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db=new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var schema=new NpcDotSchema();await schema.EnsureAsync(db,ct);
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["NpcDot:Enabled"]="true",["NpcDot:HostEnabled"]="true",["NpcDot:AccountId"]="100",
            ["NpcDot:OwnerId"]="200",["NPC_DOT_API_KEY"]=new string('a',32),["NpcDot:DraftDomainWritesEnabled"]="true"
        }).Build();
        db.Users.Add(new User{Id="admin",Email="session-tools@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{Id="conn",AdminUserId="admin",AccountZaloId="100"});
        db.MatchSessions.AddRange(
            new MatchSession{Id="session",Name="Trận tới",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="500",BotEnabled=true,
                StartTime=DateTimeOffset.UtcNow.AddDays(1),Location="Sân A",ParkingInstructions="Cổng B",
                LocationImageUrl="https://example.test/venue.png",PaymentQrImageUrl="https://example.test/qr.png",PaymentInstructions="Ghi tên Zalo"},
            new MatchSession{Id="foreign",Name="Nhóm khác",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="501",BotEnabled=true,StartTime=DateTimeOffset.UtcNow.AddDays(1)},
            new MatchSession{Id="disabled",Name="Bot tắt",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="500",BotEnabled=false,StartTime=DateTimeOffset.UtcNow.AddDays(1)},
            new MatchSession{Id="past",Name="Trận cũ",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="500",BotEnabled=true,StartTime=DateTimeOffset.UtcNow.AddDays(-1)},
            new MatchSession{Id="later",Name="Trận sau",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="500",BotEnabled=true,StartTime=DateTimeOffset.UtcNow.AddDays(15)});
        db.PollImports.Add(new PollImport{Id="import",SessionId="session",ImportedByUserId="admin",ZaloGroupId="500",
            PollId="123",PollQuestion="Trận tới",SelectedOptionIdsJson="[\"456\"]"});
        db.SessionPlayers.Add(new SessionPlayer{Id="missing",SessionId="session",DisplayName="Pin",IsPresent=true,Gender=PlayerGender.Unknown});
        await db.SaveChangesAsync(ct);
        var route=await new NpcDotAccess(db,config).ResolveAsync(new NpcDotEvent("group","100","500","200","1","test"),ct);
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var job=new NpcDotJob{Id="session-test",Scope="group",AccountId="100",ThreadId="500",SenderId="200",MessageId="1",
            RequestId="req_"+new string('c',32),Status="waiting",RouteFingerprint=route!.Fingerprint,
            TextFingerprint="test",CreatedAt=now,ExpiresAt=now+180,NextAt=now};
        db.NpcDotJobs.Add(job);await db.SaveChangesAsync(ct);
        var verified=true;
        using var client=new HttpClient(new Handler(async req=>{
            var body=await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("500",body.GetProperty("groupId").GetString());
            Assert.Equal("verify_membership",body.GetProperty("action").GetString());
            return new(HttpStatusCode.OK){Content=JsonContent.Create(new{status=verified?"ok":"rejected"})};
        })){BaseAddress=new Uri("http://localhost:3000/")};
        var service=new NpcGroupAction(db,config,schema,new ZaloBridgeClient(client),NullLogger<NpcGroupAction>.Instance);
        Task<NpcGroupActionResult> Call(string action,object args)=>service.ExecuteAsync(new(job.RequestId,action,JsonSerializer.SerializeToElement(args)),ct);
        var upcoming=await Call("list_upcoming_sessions",new{days=7});
        Assert.Equal("ok",upcoming.Status);
        Assert.Equal("session",Assert.Single(upcoming.Data!.Value.GetProperty("sessions").EnumerateArray()).GetProperty("session_id").GetString());
        Assert.Equal("invalid",(await Call("list_upcoming_sessions",new{days=31})).Status);
        var details=await Call("get_session_details",new{session_id="session"});
        Assert.Equal("ok",details.Status);Assert.Equal("Sân A",details.Data!.Value.GetProperty("location").GetString());
        Assert.Equal("Cổng B",details.Data.Value.GetProperty("parking_instructions").GetString());
        Assert.Equal("123",details.Data.Value.GetProperty("linked_poll").GetProperty("poll_id").GetString());
        Assert.Equal("456",details.Data.Value.GetProperty("linked_poll").GetProperty("option_ids")[0].GetString());
        Assert.DoesNotContain("adminUserId",details.Data.Value.GetRawText(),StringComparison.OrdinalIgnoreCase);
        var qr=await Call("get_payment_qr",new{session_id="session"});
        Assert.Equal("ok",qr.Status);Assert.True(qr.Data!.Value.GetProperty("configured").GetBoolean());
        Assert.Equal("https://example.test/qr.png",qr.Data.Value.GetProperty("image_url").GetString());
        Assert.False((await Call("get_payment_qr",new{session_id="past"})).Data!.Value.GetProperty("configured").GetBoolean());
        var incomplete=await Call("get_incomplete_profiles",new{session_id="session"});
        Assert.Equal("ok",incomplete.Status);
        Assert.True(Assert.Single(incomplete.Data!.Value.GetProperty("players").EnumerateArray()).GetProperty("missing_gender").GetBoolean());
        foreach(var action in new[]{"get_session_details","get_payment_qr","get_incomplete_profiles"})
        {
            Assert.Equal("rejected",(await Call(action,new{session_id="foreign"})).Status);
            Assert.Equal("rejected",(await Call(action,new{session_id="disabled"})).Status);
            Assert.Equal("invalid",(await Call(action,new{session_id="session",actor_id="other"})).Status);
        }
        verified=false;
        Assert.Equal("forbidden",(await Call("get_payment_qr",new{session_id="session"})).Status);
        Assert.Equal("forbidden",(await Call("list_upcoming_sessions",new{days=7})).Status);
    }

    [Fact]
    public async Task Dot_waitlist_profile_history_and_activity_preserve_actual_actor_and_group_scope()
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db=new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var schema=new NpcDotSchema();await schema.EnsureAsync(db,ct);
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["NpcDot:Enabled"]="true",["NpcDot:HostEnabled"]="true",["NpcDot:AccountId"]="100",
            ["NpcDot:OwnerId"]="200",["NPC_DOT_API_KEY"]=new string('a',32),["NpcDot:DraftDomainWritesEnabled"]="true"
        }).Build();
        db.Users.Add(new User{Id="admin",Email="waitlist-activity@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{Id="conn",AdminUserId="admin",AccountZaloId="100"});
        db.MatchSessions.AddRange(
            new MatchSession{Id="session",Name="Test",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="500",
                BotEnabled=true,StartTime=DateTimeOffset.UtcNow.AddDays(1),TeamCount=3,TeamSize=2,BotOperatorZaloUserIdsJson="[\"200\"]"},
            new MatchSession{Id="foreign",Name="Foreign",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="501",
                BotEnabled=true,StartTime=DateTimeOffset.UtcNow.AddDays(1)});
        db.ZaloGroupMembers.AddRange(
            new ZaloGroupMember{Id="owner",ZaloConnectionId="conn",GroupId="500",ZaloUserId="200",DisplayName="Owner"},
            new ZaloGroupMember{Id="member",ZaloConnectionId="conn",GroupId="500",ZaloUserId="300",DisplayName="Member"},
            new ZaloGroupMember{Id="other",ZaloConnectionId="conn",GroupId="501",ZaloUserId="400",DisplayName="Foreign member"});
        db.SessionPlayers.Add(new SessionPlayer{Id="player",SessionId="session",DisplayName="Player",Gender=PlayerGender.Unknown});
        db.SessionPlayers.Add(new SessionPlayer{Id="foreign-player",SessionId="foreign",DisplayName="Foreign player"});
        await db.SaveChangesAsync(ct);
        var access=new NpcDotAccess(db,config);
        await access.ExecuteCommandAsync("100","200","private","200","grant","/npc grant 300 member",ct);
        async Task<NpcDotJob> Add(string id,string actor="200")
        {
            var route=await access.ResolveAsync(new NpcDotEvent("group","100","500",actor,id,"test"),ct);
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var j=new NpcDotJob{Id=id,Scope="group",AccountId="100",ThreadId="500",SenderId=actor,MessageId=id,
                RequestId="req_"+id.PadLeft(32,'0'),Status="waiting",RouteFingerprint=route!.Fingerprint,
                TextFingerprint="test",CreatedAt=now,ExpiresAt=now+180,NextAt=now};
            db.NpcDotJobs.Add(j);await db.SaveChangesAsync(ct);return j;
        }
        var sends=0;var verified=true;
        using var client=new HttpClient(new Handler(async req=>{
            var body=await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("500",body.GetProperty("groupId").GetString());
            if(req.RequestUri!.AbsolutePath=="/v1/npc-group-actions")
            {
                Assert.Equal("verify_membership",body.GetProperty("action").GetString());
                return new(HttpStatusCode.OK){Content=JsonContent.Create(new{status=verified?"ok":"rejected"})};
            }
            Assert.Equal("/v1/group-messages",req.RequestUri.AbsolutePath);
            sends++;
            return new(HttpStatusCode.OK){Content=JsonContent.Create(new{sent=true,mock=false,messageId=(9000+sends).ToString()})};
        })){BaseAddress=new Uri("http://localhost:3000/")};
        var bridge=new ZaloBridgeClient(client);
        var history=new ZaloBotActionHistoryService(db,NullLogger<ZaloBotActionHistoryService>.Instance);
        var waitlist=new SessionWaitlistService(db,bridge,null!,history,config,NullLogger<SessionWaitlistService>.Instance);
        var service=new NpcGroupAction(db,config,schema,bridge,NullLogger<NpcGroupAction>.Instance,history:history,waitlists:waitlist);
        Task<NpcGroupActionResult> Call(NpcDotJob j,string action,object args)=>service.ExecuteAsync(new(j.RequestId,action,JsonSerializer.SerializeToElement(args)),ct);
        var owner=await Add("101");var member=await Add("102","300");
        Assert.Equal("forbidden",(await Call(member,"list_member_activity",new{days=90,filter="least_active",page=1,page_size=10})).Status);
        Assert.Equal("unavailable",(await Call(member,"get_my_activity",new{days=90})).Status);
        db.ZaloActivityBackfillJobs.Add(new ZaloActivityBackfillJob{Id="sync",ZaloConnectionId="conn",GroupId="500",
            Status=ZaloActivityBackfillStatus.CompletedWithLimitations,Stage=ZaloActivityBackfillStage.Completed});
        await db.SaveChangesAsync(ct);
        var all=await Call(owner,"list_member_activity",new{days=90,filter="no_vote",page=1,page_size=10});
        Assert.Equal("ok",all.Status);Assert.Equal(2,all.Data!.Value.GetProperty("items").GetArrayLength());
        Assert.DoesNotContain("Foreign member",all.Data.Value.GetRawText());
        Assert.DoesNotContain("ZaloUserId",all.Data.Value.GetRawText(),StringComparison.OrdinalIgnoreCase);
        var self=await Call(member,"get_my_activity",new{days=90});
        Assert.Equal("ok",self.Status);Assert.Equal("Member",Assert.Single(self.Data!.Value.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal("invalid",(await Call(member,"get_my_activity",new{days=90,actor_id="200"})).Status);
        Assert.Equal("forbidden",(await Call(member,"get_activity_sync_status",new{})).Status);
        Assert.Equal("ok",(await Call(owner,"get_activity_sync_status",new{})).Status);
        Assert.Equal("rejected",(await Call(member,"get_waitlist",new{session_id="foreign"})).Status);
        Assert.Equal("invalid",(await Call(await Add("103","300"),"manage_my_waitlist",new{session_id="session",operation="join",actor_id="200"})).Status);
        var joinJob=await Add("104","300");
        var joined=await Call(joinJob,"manage_my_waitlist",new{session_id="session",operation="join"});
        Assert.Equal("ok",joined.Status);Assert.Equal("Invited",joined.Data!.Value.GetProperty("status").GetString());
        Assert.Equal(1,sends);Assert.False(joined.Data.Value.GetProperty("invitation_delivery_verified").GetBoolean());
        Assert.Equal(joined.ReceiptId,(await Call(joinJob,"manage_my_waitlist",new{session_id="session",operation="join"})).ReceiptId);
        Assert.Equal(1,sends);
        var queue=await Call(member,"get_waitlist",new{session_id="session"});
        Assert.Equal("ok",queue.Status);Assert.True(Assert.Single(queue.Data!.Value.GetProperty("entries").EnumerateArray()).GetProperty("is_self").GetBoolean());
        Assert.Equal("rejected",(await Call(await Add("105"),"manage_my_waitlist",new{session_id="session",operation="accept"})).Status);
        var accepted=await Call(await Add("106","300"),"manage_my_waitlist",new{session_id="session",operation="accept"});
        Assert.Equal("ok",accepted.Status);Assert.Equal("Accepted",accepted.Data!.Value.GetProperty("status").GetString());
        Assert.Single(await db.SessionPlayers.AsNoTracking().Where(p=>p.SessionId=="session"&&p.PlayerProfile!=null&&p.PlayerProfile.ZaloUserId=="300").ToListAsync(ct));
        Assert.Equal("rejected",(await Call(await Add("107","300"),"manage_my_waitlist",new{session_id="session",operation="leave"})).Status);
        var updated=await Call(await Add("108"),"update_player_profile",new{session_id="session",player_id="player",gender="male",role="setter",level="good"});
        Assert.Equal("ok",updated.Status);Assert.Equal("Setter",updated.Data!.Value.GetProperty("role").GetString());
        Assert.Equal("rejected",(await Call(await Add("109","300"),"update_player_profile",new{session_id="session",player_id="player",gender="female"})).Status);
        Assert.Equal("rejected",(await Call(await Add("110"),"update_player_profile",new{session_id="session",player_id="foreign-player",gender="male"})).Status);
        Assert.Equal("invalid",(await Call(await Add("111"),"update_player_profile",new{session_id="session",player_id="player",gender="1"})).Status);
        Assert.Equal(PlayerGender.Male,(await db.SessionPlayers.AsNoTracking().SingleAsync(p=>p.Id=="player",ct)).Gender);
        Assert.Equal("forbidden",(await Call(member,"get_action_history",new{session_id="session",limit=8})).Status);
        var actions=await Call(owner,"get_action_history",new{session_id="session",limit=8});
        Assert.Equal("ok",actions.Status);Assert.Contains("UpdatePlayerProfile",actions.Data!.Value.GetRawText());
        Assert.Equal("ok",(await Call(owner,"get_shared_slots",new{session_id="session"})).Status);
        verified=false;
        Assert.Equal("forbidden",(await Call(member,"get_my_activity",new{days=90})).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dot_share_slot_binds_roster_ids_actor_confirmation_and_state(bool postDraft)
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db=new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var schema=new NpcDotSchema();await schema.EnsureAsync(db,ct);
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["NpcDot:Enabled"]="true",["NpcDot:HostEnabled"]="true",["NpcDot:AccountId"]="100",
            ["NpcDot:OwnerId"]="200",["NPC_DOT_API_KEY"]=new string('a',32),["NpcDot:DraftDomainWritesEnabled"]="true"
        }).Build();
        db.Users.Add(new User{Id="admin",Email="share@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{Id="conn",AdminUserId="admin",AccountZaloId="100"});
        db.MatchSessions.AddRange(
            new MatchSession{Id="session",Name="Test",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="500",
                BotEnabled=true,StartTime=DateTimeOffset.UtcNow.AddDays(1),TeamCount=3,TeamSize=2,BotOperatorZaloUserIdsJson="[\"200\"]"},
            new MatchSession{Id="foreign",Name="Foreign",AdminUserId="admin",ZaloConnectionId="conn",ZaloGroupId="501",
                BotEnabled=true,StartTime=DateTimeOffset.UtcNow.AddDays(1)});
        db.SessionPlayers.AddRange(new SessionPlayer{Id="a",SessionId="session",DisplayName="Alpha",Gender=PlayerGender.Male,Score=3},
            new SessionPlayer{Id="b",SessionId="session",DisplayName="Beta",Gender=PlayerGender.Male,Score=2},
            new SessionPlayer{Id="c",SessionId="session",DisplayName="Gamma",Gender=PlayerGender.Male,Score=1},
            new SessionPlayer{Id="f",SessionId="foreign",DisplayName="Foreign"});
        if(postDraft)
        {
            db.MatchSessions.Local.Single(s=>s.Id=="session").Status=SessionStatus.Finished;
            foreach(var (id,name,score) in new[]{("a","Alpha",3d),("b","Beta",2d),("c","Gamma",1d)})
            {
                db.Teams.Add(new Team{Id="team-"+id,SessionId="session",Name="Team "+id,TotalAverageScore=score});
                db.DraftSlots.Add(new DraftSlot{Id="slot-"+id,SessionId="session",AssignedTeamId="team-"+id,
                    DisplayName=name,Gender=PlayerGender.Male,AverageScore=score,
                    Players=[new DraftSlotPlayer{SessionPlayerId=id,RotationOrder=1}]});
            }
        }
        await db.SaveChangesAsync(ct);
        var access=new NpcDotAccess(db,config);
        await access.ExecuteCommandAsync("100","200","private","200","grant","/npc grant 300 member",ct);
        var sequence=0;
        async Task<NpcDotJob> Add(string actor="200")
        {
            var id=(++sequence).ToString();
            var route=await access.ResolveAsync(new NpcDotEvent("group","100","500",actor,id,"test"),ct);
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var j=new NpcDotJob{Id=id,Scope="group",AccountId="100",ThreadId="500",SenderId=actor,MessageId=id,
                RequestId="req_"+id.PadLeft(32,'0'),Status="waiting",RouteFingerprint=route!.Fingerprint,
                TextFingerprint="test",CreatedAt=now,ExpiresAt=now+180,NextAt=now};
            db.NpcDotJobs.Add(j);await db.SaveChangesAsync(ct);return j;
        }
        var quotes=0;
        using var client=new HttpClient(new Handler(async req=>{
            var body=await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("500",body.GetProperty("groupId").GetString());
            var action=body.GetProperty("action").GetString();
            if(action=="verify_membership")return new(HttpStatusCode.OK){Content=JsonContent.Create(new{status="ok"})};
            Assert.Equal("quote_reply",action);
            return new(HttpStatusCode.OK){Content=JsonContent.Create(new{status="ok",receiptId=(9000+ ++quotes).ToString()})};
        })){BaseAddress=new Uri("http://localhost:3000/")};
        var bridge=new ZaloBridgeClient(client);
        var history=new ZaloBotActionHistoryService(db,NullLogger<ZaloBotActionHistoryService>.Instance);
        var service=new NpcGroupAction(db,config,schema,bridge,NullLogger<NpcGroupAction>.Instance,history:history);
        Task<NpcGroupActionResult> Call(NpcDotJob j,string action,object args)=>service.ExecuteAsync(new(j.RequestId,action,JsonSerializer.SerializeToElement(args)),ct);
        object Plan(params string[] partners)=>new{session_id="session",anchor_player_id="a",partner_player_ids=partners};
        Task Bind(NpcDotJob j,string quote)=>NpcDraftDomainWorkflow.BindConfirmationAsync(db,new ZaloIncomingMessageEvent(
            "100","100","500",j.MessageId,j.SenderId,"Actor","đồng ý",[],true,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            new(quote,"100","Bot","Preview","text",null,null)),j.Id,ct);
        Assert.Equal("rejected",(await Call(await Add("300"),"prepare_share_slot",Plan("b"))).Status);
        Assert.Equal("rejected",(await Call(await Add(),"prepare_share_slot",Plan("f"))).Status);
        Assert.Equal("invalid",(await Call(await Add(),"prepare_share_slot",Plan("b","b"))).Status);
        var source=await Add();
        var prepared=await Call(source,"prepare_share_slot",Plan("b","c"));
        Assert.Equal("ok",prepared.Status);
        Assert.Empty(await db.DraftSlots.Where(s=>s.Type==DraftSlotType.Shared).ToListAsync(ct));
        var proposal=new{proposal_id=prepared.ReceiptId};
        Assert.Equal("actual_confirmation_required",(await Call(source,"commit_share_slot",proposal)).Reason);
        var wrong=await Add("300");await Bind(wrong,"9001");
        Assert.Equal("actual_confirmation_required",(await Call(wrong,"commit_share_slot",proposal)).Reason);
        await db.SessionPlayers.Where(p=>p.Id=="b").ExecuteUpdateAsync(s=>s.SetProperty(p=>p.Score,4),ct);
        var stale=await Add();await Bind(stale,"9001");
        Assert.Equal("proposal_state_changed",(await Call(stale,"commit_share_slot",proposal)).Reason);
        Assert.Empty(await db.DraftSlots.Where(s=>s.Type==DraftSlotType.Shared).ToListAsync(ct));
        var next=await Call(await Add(),"prepare_share_slot",Plan("b","c"));
        Assert.Equal("ok",next.Status);
        var confirmed=await Add();await Bind(confirmed,"9002");
        var args=new{proposal_id=next.ReceiptId};
        var result=await Call(confirmed,"commit_share_slot",args);
        Assert.True(result.Status=="ok",$"{result.Status}: {result.Reason}");
        Assert.True(result.Data!.Value.GetProperty("applied").GetBoolean());
        var slot=Assert.Single(await db.DraftSlots.AsNoTracking().Include(s=>s.Players).Where(s=>s.Type==DraftSlotType.Shared).ToListAsync(ct));
        Assert.Equal(DraftSlotType.Shared,slot.Type);
        Assert.Equal(new[]{"a","b","c"},slot.Players.OrderBy(p=>p.RotationOrder).Select(p=>p.SessionPlayerId).ToArray());
        if(postDraft)
        {
            Assert.Equal("team-a",slot.AssignedTeamId);
            Assert.Single(await db.DraftSlots.AsNoTracking().Where(s=>s.SessionId=="session"&&s.AssignedTeamId!=null).ToListAsync(ct));
        }
        Assert.Equal(result.ReceiptId,(await Call(confirmed,"commit_share_slot",args)).ReceiptId);
        Assert.Single(await db.ZaloBotActionHistory.ToListAsync(ct));
        Assert.Equal(2,quotes);
    }

    private sealed class Handler(Func<HttpRequestMessage,Task<HttpResponseMessage>> send):HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)=>send(request); }
}
