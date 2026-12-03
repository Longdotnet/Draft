using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

// Durable scheduled AI summaries/research, not arbitrary account operations.
// Execution reuses the current group Dot and rechecks the grant at every run.
public sealed class NpcDotSchedule(VolleyDraftDbContext db,IConfiguration config,NpcDotSchema schema,
    ZaloCredentialProtector protector,NpcDotWake wake,ZaloBridgeClient zalo)
{
    public sealed record TaskRow(string Id,string AccountId,string GroupId,string ActorId,string RouteFingerprint,
        string TaskCipher,long NextAt,long RepeatSeconds,long EndAt,string Status);
    private static long Now=>DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private bool Enabled=>NpcDotRouting.Enabled(config)&&NpcDotRouting.GroupOnly(config)&&config.GetValue("NpcDot:ActionsEnabled",true);

    public async Task<NpcGroupActionResult> ExecuteAsync(NpcDotJob job,string action,JsonElement args,bool superAdmin,CancellationToken ct)
    {
        if(!Enabled)return new("unavailable");
        if(action=="list_schedules")
        {
            if(args.EnumerateObject().Any())return new("invalid");
            var rows=await db.Database.SqlQuery<TaskRow>($"""
                SELECT * FROM "NpcDotScheduledTasks" WHERE "AccountId"={job.AccountId} AND "GroupId"={job.ThreadId}
                    AND "Status"='active' ORDER BY "NextAt" LIMIT 20
                """).ToListAsync(ct);
            var data=rows.Select(x=>new {schedule_id=x.Id,task=protector.Unprotect(x.TaskCipher),
                next_at=DateTimeOffset.FromUnixTimeSeconds(x.NextAt),repeat_seconds=x.RepeatSeconds,
                end_at=DateTimeOffset.FromUnixTimeSeconds(x.EndAt)}).ToArray();
            return new("ok",Data:JsonSerializer.SerializeToElement(data));
        }
        if(action=="cancel_schedule")
        {
            if(args.EnumerateObject().Any(x=>x.Name!="schedule_id")||!args.TryGetProperty("schedule_id",out var sid)||
                sid.ValueKind!=JsonValueKind.String||!Regex.IsMatch(sid.GetString()??"",@"^[a-f0-9]{64}$"))return new("invalid");
            var id=sid.GetString()!;
            var changed=await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "NpcDotScheduledTasks" SET "Status"='cancelled'
                WHERE "Id"={id} AND "AccountId"={job.AccountId} AND "GroupId"={job.ThreadId}
                  AND "Status"='active' AND ("ActorId"={job.SenderId} OR {superAdmin})
                """,ct);
            return changed==1?new("ok",id):new("rejected",Reason:"schedule_not_found_or_forbidden");
        }
        if(action!="create_schedule" || args.EnumerateObject().Any(x=>x.Name is not ("task" or "start_time" or "repeat" or "end_time")) ||
            !args.TryGetProperty("task",out var taskValue)||taskValue.ValueKind!=JsonValueKind.String||
            !args.TryGetProperty("start_time",out var startValue)||!Time(startValue,out var start)||
            !args.TryGetProperty("repeat",out var repeatValue)||repeatValue.ValueKind!=JsonValueKind.String)
            return new("invalid");
        var task=taskValue.GetString()!.Trim();
        if(task.Length is <1 or >1000||task.Contains('\0')||start<Now+30||start>Now+30*86400)return new("invalid");
        var repeat=repeatValue.GetString() switch{"once"=>0L,"daily"=>86400L,"weekly"=>604800L,_=>-1L};
        if(repeat<0)return new("invalid");
        var end=start;
        if(repeat>0)
        {
            if(!args.TryGetProperty("end_time",out var endValue)||!Time(endValue,out end)||end<start||end>start+30*86400)
                return new("invalid",Reason:"recurrence_requires_end_within_30_days");
        }
        else if(args.TryGetProperty("end_time",out _))return new("invalid");
        var scheduleId=NpcDotRouting.Hash("schedule",job.Id);
        var cipher=protector.Protect(task);
        // One schedule per creation request. Bound count and destination. The
        // action receipt separately fences ambiguous outcomes.
        var inserted=await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "NpcDotScheduledTasks" ("Id","AccountId","GroupId","ActorId","RouteFingerprint","TaskCipher","NextAt","RepeatSeconds","EndAt","Status")
            SELECT {scheduleId},{job.AccountId},{job.ThreadId},{job.SenderId},{job.RouteFingerprint},{cipher},{start},{repeat},{end},'active'
            WHERE (SELECT COUNT(*) FROM "NpcDotScheduledTasks" WHERE "AccountId"={job.AccountId}
                AND "GroupId"={job.ThreadId} AND "Status"='active')<10
            ON CONFLICT ("Id") DO NOTHING
            """,ct);
        return inserted==1?new("ok",scheduleId,Data:JsonSerializer.SerializeToElement(new {next_at=DateTimeOffset.FromUnixTimeSeconds(start),repeat_seconds=repeat,end_at=DateTimeOffset.FromUnixTimeSeconds(end)})):
            new("rejected",Reason:"schedule_limit_or_duplicate");
    }

    public async Task<bool> RunOneAsync(CancellationToken ct)
    {
        if(!Enabled)return false;
        await schema.EnsureAsync(db,ct);
        var now=Now;
        var task=await db.Database.SqlQuery<TaskRow>($"""
            SELECT * FROM "NpcDotScheduledTasks" WHERE "Status"='active' AND "NextAt"<={now}
            ORDER BY "NextAt" LIMIT 1
            """).SingleOrDefaultAsync(ct);
        if(task is null)return false;
        var messageId="schedule:"+task.Id+":"+task.NextAt;
        var incoming=new NpcDotEvent("group",task.AccountId,task.GroupId,task.ActorId,messageId,"");
        var access=await new NpcDotAccess(db,config).ResolveAsync(incoming,ct);
        var authorized=access is not null&&access.Route.Channel=="npc-group"&&access.Fingerprint==task.RouteFingerprint&&
            access.Role is ("admin" or "super_admin")&&await db.ZaloConnections.AsNoTracking().AnyAsync(
                x=>x.AccountZaloId==task.AccountId&&x.Status==ZaloConnectionStatus.Connected,ct);
        if(authorized&&now-task.NextAt<=300)
        {
            var check=await zalo.ExecuteNpcGroupActionAsync(task.AccountId,task.GroupId,task.ActorId,messageId,
                "verify_membership",JsonSerializer.SerializeToElement(new {}),true,now+30,ct);
            if(check.Status!="ok")
            {
                if(check.Reason=="actor_membership_unverified")authorized=false;
                else return false;
            }
        }
        // Coalesce missed runs: do not flood after downtime. Past-due one-off
        // jobs older than 5 minutes expire instead of executing unexpectedly.
        var next=task.RepeatSeconds>0?task.NextAt+((Math.Max(0,now-task.NextAt)/task.RepeatSeconds)+1)*task.RepeatSeconds:task.NextAt;
        var status=!authorized?"revoked":task.RepeatSeconds>0&&next<=task.EndAt?"active":"completed";
        var shouldRun=authorized&&now-task.NextAt<=300;
        if(!shouldRun&&status=="completed")status="expired";
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var changed=await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDotScheduledTasks" SET "NextAt"={next},"Status"={status}
            WHERE "Id"={task.Id} AND "Status"='active' AND "NextAt"={task.NextAt}
            """,ct);
        if(changed==1&&shouldRun)
        {
            var text="Tác vụ AI định kỳ đã được admin nhóm đặt lịch. Chỉ nghiên cứu, đọc dữ liệu nhóm được phép và gửi kết quả; không thực hiện thao tác thay đổi tài khoản/nhóm. Nội dung: "+protector.Unprotect(task.TaskCipher);
            var jobId=NpcDotRouting.Hash("group",task.AccountId,task.GroupId,task.ActorId,messageId);
            var hash=NpcDotRouting.Hash(text);
            var cipher=protector.Protect(text);
            // Scheduled turns are independent of live conversational order.
            var inserted=await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "NpcDotJobs" ("Id","Scope","AccountId","ThreadId","SenderId","MessageId","RouteFingerprint","TextFingerprint","TextCipher","Status","CreatedAt","ExpiresAt","NextAt","LeaseUntil","Attempts","ReplyPart")
                VALUES ({jobId},'group',{task.AccountId},{task.GroupId},{task.ActorId},{messageId},{task.RouteFingerprint},{hash},{cipher},'queued',{now},{now+7200},{now},0,0,0)
                ON CONFLICT ("Id") DO NOTHING
                """,ct);
            if(inserted!=1)shouldRun=false;
        }
        await tx.CommitAsync(ct);
        if(changed==1&&shouldRun)wake.Signal();
        return true;
    }
    private static bool Time(JsonElement value,out long unix)
    {
        unix=0;
        if(value.ValueKind!=JsonValueKind.String)return false;
        var s=value.GetString()??"";
        if(!Regex.IsMatch(s,@"^\d{4}-\d\d-\d\dT\d\d:\d\d(?::\d\d)?(?:Z|[+-]\d\d:\d\d)$")||
            !DateTimeOffset.TryParse(s,CultureInfo.InvariantCulture,DateTimeStyles.None,out var dt))return false;
        unix=dt.ToUnixTimeSeconds();return true;
    }
}

public sealed class NpcDotScheduleWorker(IServiceScopeFactory scopes,IConfiguration config,ILogger<NpcDotScheduleWorker> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            try
            {
                if(NpcDotRouting.Enabled(config)&&NpcDotRouting.GroupOnly(config)&&config.GetValue("NpcDot:ActionsEnabled",true))
                {
                    await using var scope=scopes.CreateAsyncScope();
                    var service=scope.ServiceProvider.GetRequiredService<NpcDotSchedule>();
                    for(var i=0;i<10&&await service.RunOneAsync(ct);i++){}
                }
            }
            catch(OperationCanceledException)when(ct.IsCancellationRequested){break;}
            catch(Exception){logger.LogWarning("NPC scheduled task reconciliation unavailable");}
            await Task.Delay(TimeSpan.FromSeconds(5),ct);
        }
    }
}
