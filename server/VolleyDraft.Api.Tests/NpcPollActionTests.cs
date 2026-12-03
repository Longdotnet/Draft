using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Http;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;
using VolleyDraft.Api.Services;
using Xunit;

namespace VolleyDraft.Api.Tests;

public sealed class NpcPollActionTests
{
    [Fact]
    public void Local_action_key_does_not_authorize_remote_request()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress=IPAddress.Loopback;
        Assert.False(NpcPollActionGate.Allows(context));
        context.Request.Headers["x-npc-action-key"]=NpcPollActionGate.Key;
        Assert.True(NpcPollActionGate.Allows(context));
        context.Connection.RemoteIpAddress=IPAddress.Parse("192.0.2.1");
        Assert.False(NpcPollActionGate.Allows(context));
    }

    [Theory]
    [InlineData("created")]
    [InlineData("uncertain")]
    [InlineData("rejected")]
    public async Task Poll_is_request_bound_and_provider_called_at_most_once(string result)
    {
        var ct=CancellationToken.None;
        await using var connection=new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db=new VolleyDraftDbContext(new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var schema=new NpcDotSchema();
        await schema.EnsureAsync(db,ct);
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["NpcDot:Enabled"]="true",["NpcDot:HostEnabled"]="true",
            ["NpcDot:AccountId"]="100",["NpcDot:OwnerId"]="200",["NPC_DOT_API_KEY"]=new string('a',32)
        }).Build();
        db.Users.Add(new User{Id="admin",Email="poll@example.test"});
        db.ZaloConnections.Add(new ZaloConnection{AdminUserId="admin",AccountZaloId="100"});
        await db.SaveChangesAsync(ct);
        var access=new NpcDotAccess(db,config);
        await access.ExecuteCommandAsync("100","200","private","200","grant-member","/npc grant 300 member",ct);
        await access.ExecuteCommandAsync("100","200","private","200","grant-admin","/npc grant 400 admin",ct);
        async Task<NpcDotJob> Job(string id,string sender,string scope="group")
        {
            var incoming=new NpcDotEvent(scope,"100",scope=="group"?"500":sender,sender,id,"Tạo poll");
            var route=await access.ResolveAsync(incoming,ct);
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var job=new NpcDotJob{Id=id,Scope=scope,AccountId="100",ThreadId=incoming.ThreadId,SenderId=sender,
                MessageId=id,RequestId="req_"+id.PadLeft(32,'0'),Status="waiting",
                RouteFingerprint=route!.Fingerprint,TextFingerprint="test",CreatedAt=now,ExpiresAt=now+180,NextAt=now};
            db.NpcDotJobs.Add(job);
            await db.SaveChangesAsync(ct);
            return job;
        }
        var member=await Job("1","300");
        var admin=await Job("2","400");
        var owner=await Job("3","200");
        var personal=await Job("4","200","private");
        await access.ExecuteCommandAsync("100","200","private","200","revoke-admin","/npc revoke 400",ct);
        int calls=0;
        using var client=new HttpClient(new Handler(async req=>{
            calls++;
            Assert.Equal("/v1/npc-group-polls",req.RequestUri!.AbsolutePath);
            var body=await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("100",body.GetProperty("accountId").GetString());
            Assert.Equal("500",body.GetProperty("groupId").GetString());
            Assert.Equal("200",body.GetProperty("actorId").GetString());
            Assert.Equal("Vote sân tuần này",body.GetProperty("question").GetString());
            Assert.Equal(3,body.GetProperty("options").GetArrayLength());
            Assert.True(body.GetProperty("allowMultiChoices").GetBoolean());
            if(result=="uncertain") throw new HttpRequestException("lost provider response");
            return new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new{
                created=result=="created",mock=false,pollId=result=="created"?"12345":null,
                reason=result=="rejected"?"actor_membership_unverified":null})};
        })){BaseAddress=new Uri("http://localhost:3000/")};
        var service=new NpcPollAction(db,config,schema,new ZaloBridgeClient(client),NullLogger<NpcPollAction>.Instance);
        var request=new NpcPollActionRequest(owner.RequestId,"Vote sân tuần này",["T2","T4","T6"],true);
        Assert.Equal("forbidden",(await service.ExecuteAsync(request with{RequestId=member.RequestId},ct)).Status);
        Assert.Equal("forbidden",(await service.ExecuteAsync(request with{RequestId=admin.RequestId},ct)).Status);
        Assert.Equal("inactive",(await service.ExecuteAsync(request with{RequestId=personal.RequestId},ct)).Status);
        Assert.Equal("invalid",(await service.ExecuteAsync(request with{Options=["a"," A "]},ct)).Status);
        Assert.Equal(0,calls);
        var first=await service.ExecuteAsync(request,ct);
        var repeat=await service.ExecuteAsync(request,ct);
        Assert.Equal(result,first.Status);
        Assert.Equal(first,repeat);
        Assert.Equal("conflict",(await service.ExecuteAsync(request with{Question="Different"},ct)).Status);
        Assert.Equal(1,calls);
        Assert.Equal(result=="created"?"12345":null,first.PollId);
        Assert.Equal(result=="rejected"?"actor_membership_unverified":null,first.Reason);
    }

    private sealed class Handler(Func<HttpRequestMessage,Task<HttpResponseMessage>> send):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)=>send(request);
    }
}
