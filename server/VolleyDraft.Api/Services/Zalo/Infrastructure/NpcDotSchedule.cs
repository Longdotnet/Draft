using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

// Durable schedules: read-only AI tasks or validated native actions.
// Native actions execute without another AI turn, using a durable run reservation.
public sealed class NpcDotSchedule(VolleyDraftDbContext db,IConfiguration config,NpcDotSchema schema,
    ZaloCredentialProtector protector,NpcDotWake wake,ZaloBridgeClient zalo,ILogger<NpcDotSchedule>? logger=null)
{
    public sealed record TaskRow(string Id,string AccountId,string GroupId,string ActorId,string RouteFingerprint,
        string TaskCipher,long NextAt,long RepeatSeconds,long EndAt,string Status);
    public sealed record NativeTask(string Type,string Label,string? Question,string[]? Options,bool Multi,string? Message);
    public sealed record RunRow(string ScheduleId,long DueAt,long StartedAt,string Status,string? ReceiptId);
    private const string NativePrefix="\0npc-scheduled-action-v1:";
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
                    AND "Status" IN ('active','paused','completed','expired','revoked','cancelled')
                    ORDER BY CASE WHEN "Status"='active' THEN 0 WHEN "Status"='paused' THEN 1 ELSE 2 END,
                    "NextAt" DESC LIMIT 20
                """).ToListAsync(ct);
            var runs=await db.Database.SqlQuery<RunRow>($"""
                SELECT r.* FROM "NpcDotScheduledRuns" r JOIN "NpcDotScheduledTasks" t ON t."Id"=r."ScheduleId"
                WHERE t."AccountId"={job.AccountId} AND t."GroupId"={job.ThreadId}
                ORDER BY r."DueAt" DESC LIMIT 40
                """).ToListAsync(ct);
            var data=rows.Select(x=>{
                var content=protector.Unprotect(x.TaskCipher);
                var native=DecodeNative(content);
                return new {schedule_id=x.Id,task=native?.Label??content,kind=native?.Type??"ai_task",status=x.Status,
                    next_at=DateTimeOffset.FromUnixTimeSeconds(x.NextAt),repeat_seconds=x.RepeatSeconds,
                    end_at=DateTimeOffset.FromUnixTimeSeconds(x.EndAt),
                    recent_runs=runs.Where(r=>r.ScheduleId==x.Id).Take(3).Select(r=>new {
                        due_at=DateTimeOffset.FromUnixTimeSeconds(r.DueAt),status=r.Status=="executing"?"unconfirmed":r.Status,
                        receipt_id=r.ReceiptId}).ToArray()};
            }).ToArray();
            return new("ok",Data:JsonSerializer.SerializeToElement(data));
        }
        if(action=="manage_schedule")return await ManageAsync(job,args,superAdmin,ct);
        if(action=="cancel_schedule")
        {
            if(args.EnumerateObject().Any(x=>x.Name!="schedule_id")||!args.TryGetProperty("schedule_id",out var sid)||
                sid.ValueKind!=JsonValueKind.String||!Regex.IsMatch(sid.GetString()??"",@"^[a-f0-9]{64}$"))return new("invalid");
            var id=sid.GetString()!;
            var changed=await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "NpcDotScheduledTasks" SET "Status"='cancelled'
                WHERE "Id"={id} AND "AccountId"={job.AccountId} AND "GroupId"={job.ThreadId}
                  AND "Status" IN ('active','paused') AND ("ActorId"={job.SenderId} OR {superAdmin})
                """,ct);
            return changed==1?new("ok",id):new("rejected",Reason:"schedule_not_found_or_forbidden");
        }
        if(action!="create_schedule" || args.EnumerateObject().Any(x=>x.Name is not ("task" or "start_time" or "delay_seconds" or "repeat" or "end_time" or "native_action")) ||
            !args.TryGetProperty("task",out var taskValue)||taskValue.ValueKind!=JsonValueKind.String||
            !args.TryGetProperty("repeat",out var repeatValue)||repeatValue.ValueKind!=JsonValueKind.String)
            return new("invalid");
        var hasStart=args.TryGetProperty("start_time",out var startValue);
        var hasDelay=args.TryGetProperty("delay_seconds",out var delayValue);
        long start;
        if(hasStart==hasDelay)return new("invalid",Reason:"provide_one_start_time_or_delay");
        if(hasDelay)
        {
            if(delayValue.ValueKind!=JsonValueKind.Number||!delayValue.TryGetInt32(out var delay)||delay is <30 or >2592000)return new("invalid");
            start=job.CreatedAt+delay;
        }
        else if(!Time(startValue,out start))return new("invalid");
        var task=taskValue.GetString()!.Trim();
        if(task.Length is <1 or >1000||task.Contains('\0')||start<Now+5||start>Now+30*86400)return new("invalid",Reason:"start_time_elapsed_or_out_of_range");
        if(args.TryGetProperty("native_action",out var nativeValue))
        {
            var native=ParseNative(task,nativeValue);
            if(native is null)return new("invalid",Reason:"invalid_native_action");
            if(native.Type=="create_poll"&&!config.GetValue("NpcDot:PollEnabled",true))return new("unavailable");
            task=NativePrefix+JsonSerializer.Serialize(native);
        }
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
                AND "GroupId"={job.ThreadId} AND "Status" IN ('active','paused'))<10
            ON CONFLICT ("Id") DO NOTHING
            """,ct);
        return inserted==1?new("ok",scheduleId,Data:JsonSerializer.SerializeToElement(new {next_at=DateTimeOffset.FromUnixTimeSeconds(start),repeat_seconds=repeat,end_at=DateTimeOffset.FromUnixTimeSeconds(end),kind=DecodeNative(task)?.Type??"ai_task"})):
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
        var content=protector.Unprotect(task.TaskCipher);
        var native=DecodeNative(content);
        if(authorized&&now-task.NextAt<=300&&native is null)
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
        if(changed==1&&shouldRun&&native is not null)
        {
            var reserved=await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "NpcDotScheduledRuns" ("ScheduleId","DueAt","StartedAt","Status","ReceiptId")
                VALUES ({task.Id},{task.NextAt},{now},'executing',NULL)
                ON CONFLICT ("ScheduleId","DueAt") DO NOTHING
                """,ct);
            shouldRun=reserved==1;
        }
        else if(changed==1&&shouldRun)
        {
            var text="Tác vụ AI định kỳ đã được admin nhóm đặt lịch. Chỉ nghiên cứu, đọc dữ liệu nhóm được phép và gửi kết quả; không thực hiện thao tác thay đổi tài khoản/nhóm. Nội dung: "+content;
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
        if(changed==1&&shouldRun)
        {
            if(native is null)wake.Signal();
            else await RunNativeAsync(task,native,messageId,ct);
        }
        return true;
    }
    private static NativeTask? DecodeNative(string content)=>content.StartsWith(NativePrefix,StringComparison.Ordinal)
        ? JsonSerializer.Deserialize<NativeTask>(content[NativePrefix.Length..])??throw new InvalidDataException("Invalid stored action")
        : null;

    private static NativeTask? ParseNative(string label,JsonElement value)
    {
        if(value.ValueKind!=JsonValueKind.Object||!value.TryGetProperty("type",out var type)||type.ValueKind!=JsonValueKind.String)return null;
        if(type.GetString()=="create_poll")
        {
            if(value.EnumerateObject().Any(x=>x.Name is not ("type" or "question" or "options" or "allow_multi_choices"))||
                !value.TryGetProperty("question",out var question)||question.ValueKind!=JsonValueKind.String||
                !value.TryGetProperty("options",out var options)||options.ValueKind!=JsonValueKind.Array||
                options.GetArrayLength() is <2 or >10||options.EnumerateArray().Any(x=>x.ValueKind!=JsonValueKind.String))return null;
            var multi=false;
            if(value.TryGetProperty("allow_multi_choices",out var m))
            {
                if(m.ValueKind is not (JsonValueKind.True or JsonValueKind.False))return null;
                multi=m.GetBoolean();
            }
            if(!NpcPollAction.TryNormalize(new(null,question.GetString(),options.EnumerateArray().Select(x=>x.GetString()!).ToArray(),multi),out var q,out var opts))return null;
            return new("create_poll",label,q,opts,multi,null);
        }
        if(type.GetString()=="send_message"&&value.EnumerateObject().All(x=>x.Name is "type" or "text")&&
            value.TryGetProperty("text",out var msg)&&msg.ValueKind==JsonValueKind.String)
        {
            var text=msg.GetString()!.Trim();
            if(text.Length is >=1 and <=1800&&!text.Any(c=>char.IsControl(c)&&c!='\n'&&c!='\r'))
                return new("send_message",label,null,null,false,text);
        }
        return null;
    }

    private async Task RunNativeAsync(TaskRow task,NativeTask native,string messageId,CancellationToken ct)
    {
        var status="uncertain";
        string? receipt=null;
        try
        {
            // Reservation committed before provider call. Re-check live role, route,
            // connection and time after claiming; uncertain runs are never replayed.
            var access=await new NpcDotAccess(db,config).ResolveAsync(
                new("group",task.AccountId,task.GroupId,task.ActorId,messageId,""),ct);
            var deadline=Math.Min(task.NextAt+300,Now+60);
            var valid=Enabled&&deadline>Now&&access is not null&&access.Fingerprint==task.RouteFingerprint&&
                access.Route.Channel=="npc-group"&&access.Role is ("admin" or "super_admin")&&
                await db.ZaloConnections.AsNoTracking().AnyAsync(x=>x.AccountZaloId==task.AccountId&&x.Status==ZaloConnectionStatus.Connected,ct)&&
                await db.Database.SqlQuery<string>($"""
                    SELECT "Status" AS "Value" FROM "NpcDotScheduledTasks" WHERE "Id"={task.Id}
                    """).SingleAsync(ct) is ("active" or "completed");
            if(!valid)status="rejected";
            else if(native.Type=="create_poll")
            {
                if(!config.GetValue("NpcDot:PollEnabled",true))status="rejected";
                else
                {
                    var r=await zalo.CreateNpcGroupPollAsync(task.AccountId,task.GroupId,task.ActorId,native.Question!,native.Options!,native.Multi,deadline,ct);
                    if(r.Created&&!r.Mock&&Regex.IsMatch(r.PollId??"", @"^[1-9]\d{0,30}$")){status="delivered";receipt=r.PollId;}
                    else if(!r.Created&&!r.Mock)status="rejected";
                }
            }
            else if(native.Type=="send_message")
            {
                var r=await zalo.ExecuteNpcGroupActionAsync(task.AccountId,task.GroupId,task.ActorId,messageId,
                    "scheduled_text",JsonSerializer.SerializeToElement(new{text=native.Message}),true,deadline,ct);
                if(r.Status=="ok"&&Regex.IsMatch(r.ReceiptId??"", @"^[1-9]\d{0,159}$")){status="delivered";receipt=r.ReceiptId;}
                else if(r.Status=="rejected")status="rejected";
            }
        }
        catch(Exception){/* no retry after provider invocation or cancellation */}
        using var persist=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDotScheduledRuns" SET "Status"={status},"ReceiptId"={receipt}
            WHERE "ScheduleId"={task.Id} AND "DueAt"={task.NextAt} AND "Status"='executing'
            """,persist.Token);
        logger?.LogInformation("NPC scheduled action {Kind} due={DueAt} status={Status}",native.Type,task.NextAt,status);
    }

    private async Task<NpcGroupActionResult> ManageAsync(NpcDotJob job,JsonElement args,bool superAdmin,CancellationToken ct)
    {
        if(args.EnumerateObject().Any(x=>x.Name is not ("schedule_id" or "operation" or "start_time"))||
            !args.TryGetProperty("schedule_id",out var sid)||sid.ValueKind!=JsonValueKind.String||
            !Regex.IsMatch(sid.GetString()??"", @"^[a-f0-9]{64}$")||
            !args.TryGetProperty("operation",out var op)||op.ValueKind!=JsonValueKind.String)return new("invalid");
        var id=sid.GetString()!;
        var row=await db.Database.SqlQuery<TaskRow>($"""
            SELECT * FROM "NpcDotScheduledTasks" WHERE "Id"={id} AND "AccountId"={job.AccountId} AND "GroupId"={job.ThreadId}
                AND ("ActorId"={job.SenderId} OR {superAdmin}) AND "Status" IN ('active','paused')
            """).SingleOrDefaultAsync(ct);
        if(row is null)return new("rejected",Reason:"schedule_not_found_or_forbidden");
        var operation=op.GetString();
        var next=row.NextAt;var end=row.EndAt;var status=row.Status;
        if(operation=="pause"&&row.Status=="active"&&!args.TryGetProperty("start_time",out _))status="paused";
        else if(operation=="resume"&&row.Status=="paused"&&!args.TryGetProperty("start_time",out _))
        {
            if(next<Now+5)return new("rejected",Reason:"reschedule_past_time_first");
            status="active";
        }
        else if(operation=="reschedule"&&args.TryGetProperty("start_time",out var start)&&Time(start,out next)&&next>=Now+5&&next<=Now+30*86400)
        {
            end=row.RepeatSeconds==0?next:row.EndAt;
            if(next>end)return new("invalid",Reason:"start_after_recurrence_end");
            if(await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS "Value" FROM "NpcDotScheduledRuns" WHERE "ScheduleId"={id} AND "DueAt"={next}
                """).SingleAsync(ct)>0)return new("rejected",Reason:"occurrence_already_claimed");
        }
        else return new("invalid");
        var changed=await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDotScheduledTasks" SET "Status"={status},"NextAt"={next},"EndAt"={end}
            WHERE "Id"={id} AND "Status"={row.Status} AND "NextAt"={row.NextAt} AND "EndAt"={row.EndAt}
            """,ct);
        return changed==1?new("ok",id,Data:JsonSerializer.SerializeToElement(new {status,next_at=DateTimeOffset.FromUnixTimeSeconds(next)})):
            new("rejected",Reason:"schedule_changed");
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
