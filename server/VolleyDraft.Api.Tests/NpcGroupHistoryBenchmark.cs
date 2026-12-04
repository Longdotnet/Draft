using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;
using VolleyDraft.Api.Services;
using Xunit;
using Xunit.Abstractions;

namespace VolleyDraft.Api.Tests;

// Explicit opt-in, entirely synthetic file-backed SQLite. Never connects to production.
public sealed class NpcHistoryBenchmarkFactAttribute : FactAttribute
{
    public NpcHistoryBenchmarkFactAttribute()
    {
        if(Environment.GetEnvironmentVariable("NPC_HISTORY_BENCHMARK")!="1")
            Skip="Set NPC_HISTORY_BENCHMARK=1 to run the synthetic scale benchmark.";
    }
}

public sealed class NpcGroupHistoryBenchmark(ITestOutputHelper output)
{
    [NpcHistoryBenchmarkFact]
    public async Task Million_rows_twenty_readers()
    {
        const int count=1_000_000, readers=20, samplesPerReader=5;
        var path=Path.Combine(Path.GetTempPath(),"npc-history-benchmark-"+Guid.NewGuid().ToString("N")+".db");
        var cs=new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString();
        var options=new DbContextOptionsBuilder<VolleyDraftDbContext>().UseSqlite(cs).Options;
        var now=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var seed=Stopwatch.StartNew();
        try
        {
            await using(var db=new VolleyDraftDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                db.Users.Add(new User{Id="bench-user",Email="bench@example.test"});
                db.ZaloConnections.Add(new ZaloConnection{Id="bench-conn",AdminUserId="bench-user",AccountZaloId="100"});
                await db.SaveChangesAsync();
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n<{count}),
                    rows AS (SELECT n,datetime({now.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss")},'-'||n||' seconds') AS stamp FROM numbers)
                    INSERT INTO "ZaloGroupMessages" ("Id","ZaloConnectionId","GroupId","MessageId","SenderId","SenderName",
                        "Content","MessageType","ObservationSource","IsFromBot","SentAt","ReceivedAt","FirstObservedAt","LastObservedAt",
                        "ReplyAttemptCount","AiCalled")
                    SELECT printf('h%07d',n),'bench-conn',CAST(500+n%10 AS TEXT),printf('m%07d',n),
                        CAST(200+n%100 AS TEXT),'Member '||n%100,
                        CASE WHEN n%100=0 THEN 'Chốt sân bóng lúc 19 giờ' ELSE 'Synthetic ordinary group message' END,
                        'chat','Realtime',0,stamp,stamp,stamp,stamp,0,0 FROM rows;
                    """);
                Assert.Equal(count,await db.ZaloGroupMessages.CountAsync());
            }
            seed.Stop();
            var readTimes=new ConcurrentBag<double>();
            var searchTimes=new ConcurrentBag<double>();
            NpcDotJob Job(int actor)=>new(){Id="bench-"+actor,Scope="group",AccountId="100",ThreadId="500",
                SenderId=(200+actor).ToString(),MessageId="current",RouteFingerprint="bench",
                CreatedAt=now.ToUnixTimeSeconds(),Status="waiting"};
            var recent=JsonSerializer.SerializeToElement(new{hours=720,limit=50});
            var search=JsonSerializer.SerializeToElement(new{hours=720,limit=50,query="san bong"});
            async Task Run(int actor)
            {
                await using var db=new VolleyDraftDbContext(options);
                var svc=new NpcGroupHistoryQuery(db,Job(actor),"synthetic-only-benchmark-signing-key-123",true);
                for(var i=-1;i<samplesPerReader;i++)
                {
                    var sw=Stopwatch.StartNew();
                    var page=await svc.ExecuteAsync("group_history_search",recent,default);
                    sw.Stop();
                    Assert.Equal("ok",page.Status);
                    Assert.Equal(50,page.Data!.Value.GetProperty("messages").GetArrayLength());
                    if(i>=0)readTimes.Add(sw.Elapsed.TotalMilliseconds);
                    sw.Restart();
                    var result=await svc.ExecuteAsync("group_history_search",search,default);
                    sw.Stop();
                    Assert.Equal("ok",result.Status);
                    var rows=result.Data!.Value.GetProperty("messages");
                    Assert.Equal(50,rows.GetArrayLength());
                    Assert.All(rows.EnumerateArray(),m=>Assert.Contains("sân bóng",m.GetProperty("text").GetString()));
                    if(i>=0)searchTimes.Add(sw.Elapsed.TotalMilliseconds);
                }
            }
            // SQLite's async API can complete synchronously; distinct worker tasks
            // keep these 20 independent readers from turning into a serial loop.
            await Task.WhenAll(Enumerable.Range(0,readers).Select(i=>Task.Run(()=>Run(i))));
            object Stats(ConcurrentBag<double> data)
            {
                var values=data.OrderBy(x=>x).ToArray();
                double P(double q)=>Math.Round(values[(int)Math.Ceiling(values.Length*q)-1],2);
                return new{samples=values.Length,p50_ms=P(.5),p95_ms=P(.95),p99_ms=P(.99)};
            }
            output.WriteLine(JsonSerializer.Serialize(new{provider="SQLite",rows=count,groups=10,readers,
                seed_ms=seed.ElapsedMilliseconds,size_bytes=new FileInfo(path).Length,
                recent=Stats(readTimes),search=Stats(searchTimes)}));
        }
        finally
        {
            if(File.Exists(path))File.Delete(path);
        }
    }
}
