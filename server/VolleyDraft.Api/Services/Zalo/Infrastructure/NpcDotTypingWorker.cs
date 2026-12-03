using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

// Presence is best effort, independent of the relay and AI response lifecycle.
// No user-facing message, no tool call, no new subscription, no durable side effect.
public sealed class NpcDotTypingWorker(IServiceScopeFactory scopes,IConfiguration config,ILogger<NpcDotTypingWorker> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if(!NpcDotRouting.Enabled(config)||!NpcDotRouting.GroupOnly(config)||!config.GetValue("NpcDot:TypingEnabled",true))return;
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            do
            {
                try
                {
                    await using var scope=scopes.CreateAsyncScope();
                    var db=scope.ServiceProvider.GetRequiredService<VolleyDraftDbContext>();
                    var schema=scope.ServiceProvider.GetRequiredService<NpcDotSchema>();
                    var zalo=scope.ServiceProvider.GetRequiredService<ZaloBridgeClient>();
                    await PulseAsync(db,schema,zalo,config,ct);
                }
                catch(OperationCanceledException)when(ct.IsCancellationRequested){break;}
                catch(Exception){logger.LogDebug("NPC typing presence unavailable");}
            }while(await timer.WaitForNextTickAsync(ct));
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
    }

    internal static async Task<int> PulseAsync(VolleyDraftDbContext db,NpcDotSchema schema,ZaloBridgeClient zalo,
        IConfiguration config,CancellationToken ct)
    {
        if(!NpcDotRouting.Enabled(config)||!NpcDotRouting.GroupOnly(config)||!config.GetValue("NpcDot:TypingEnabled",true))return 0;
        await schema.EnsureAsync(db,ct);
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var maxAge=Math.Clamp(config.GetValue("NpcDot:GroupDeadlineSeconds",180),30,1800);
        var account=config["NpcDot:AccountId"];
        if(string.IsNullOrEmpty(account))return 0;
        // Only jobs accepted by the actual group Dot. Queued jobs have not yet
        // proven subscription/group binding; completed/failed jobs never pulse.
        var jobs=await db.NpcDotJobs.AsNoTracking()
            .Where(x=>x.Scope=="group"&&x.AccountId==account&&x.Status=="waiting"&&x.RequestId!=null&&
                x.LastError==null&&x.CreatedAt>now-maxAge&&x.ExpiresAt>now&&
                !x.MessageId.StartsWith("schedule:")&&!x.RouteFingerprint.StartsWith("local:"))
            .OrderBy(x=>x.CreatedAt).Take(32).ToListAsync(ct);
        if(jobs.Count==0)return 0;
        if(!await db.ZaloConnections.AsNoTracking().AnyAsync(x=>x.AccountZaloId==account&&x.Status==ZaloConnectionStatus.Connected,ct))return 0;
        var groups=new HashSet<string>(StringComparer.Ordinal);
        var access=new NpcDotAccess(db,config);
        var sent=0;
        foreach(var job in jobs)
        {
            if(groups.Contains(job.ThreadId))continue;
            var grant=await access.ResolveAsync(new NpcDotEvent("group",job.AccountId,job.ThreadId,job.SenderId,job.MessageId,""),ct);
            if(grant?.Route.Channel!="npc-group"||grant.Fingerprint!=job.RouteFingerprint)continue;
            now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var deadline=Math.Min(now+5,Math.Min(job.ExpiresAt,job.CreatedAt+maxAge));
            if(deadline<=now||!await db.NpcDotJobs.AsNoTracking().AnyAsync(x=>x.Id==job.Id&&x.Status=="waiting"&&x.LastError==null,ct))continue;
            groups.Add(job.ThreadId);
            try
            {
                using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(TimeSpan.FromSeconds(2));
                if(await zalo.SendNpcGroupTypingAsync(job.AccountId,job.ThreadId,job.SenderId,job.MessageId,deadline,budget.Token))sent++;
            }
            catch(Exception)when(!ct.IsCancellationRequested){/* No retry: next ordinary pulse may succeed. */}
        }
        return sent;
    }
}
