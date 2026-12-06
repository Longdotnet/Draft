using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

// Durable, bounded delivery work, not an AI agent. Render and send outside
// the request/tool deadline; never replay a possibly successful provider send.
internal sealed class NpcDraftCardQueue(VolleyDraftDbContext db, IConfiguration config,
    ZaloBridgeClient zalo, ZaloTeamCardService cards, ZaloBotActionHistoryService history,
    ILogger<NpcDraftCardQueue> logger)
{
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal sealed record CardRow(string Id,string JobId,string SessionId,string Fingerprint,
        string Status,long CreatedAt,long ExpiresAt,long LeaseUntil,string? ProviderMessageId,string? Reason);
    internal static async Task<string> FingerprintAsync(ZaloBotActionHistoryService history,MatchSession session,CancellationToken ct) =>
        NpcDotRouting.Hash(await history.CaptureShareStateHashAsync(session.Id,ct),session.Name,session.Location??"");

    internal static async Task<CardRow> EnqueueAsync(VolleyDraftDbContext db,NpcDotJob job,MatchSession session,
        ZaloBotActionHistoryService history,CancellationToken ct)
    {
        var key=NpcDotRouting.Hash("draft-card",job.Id,session.Id);
        var hash=await FingerprintAsync(history,session,ct);
        var now=Now;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "NpcDraftCardJobs" ("Id","JobId","SessionId","Fingerprint","Status","CreatedAt","ExpiresAt","LeaseUntil")
            VALUES ({key},{job.Id},{session.Id},{hash},'queued',{now},{now+600},0)
            ON CONFLICT ("Id") DO NOTHING;
            """,ct);
        return (await ReadAsync(db,key,ct))!;
    }

    internal static Task<CardRow?> ReadAsync(VolleyDraftDbContext db,string id,CancellationToken ct) =>
        db.Database.SqlQuery<CardRow>($"""
            SELECT "Id","JobId","SessionId","Fingerprint","Status","CreatedAt","ExpiresAt","LeaseUntil","ProviderMessageId","Reason"
            FROM "NpcDraftCardJobs" WHERE "Id"={id}
            """).SingleOrDefaultAsync(ct);

    internal static Task<CardRow?> LatestAsync(VolleyDraftDbContext db,NpcDotJob job,string sessionId,CancellationToken ct) =>
        db.Database.SqlQuery<CardRow>($"""
            SELECT c."Id",c."JobId",c."SessionId",c."Fingerprint",c."Status",c."CreatedAt",c."ExpiresAt",c."LeaseUntil",c."ProviderMessageId",c."Reason"
            FROM "NpcDraftCardJobs" c JOIN "NpcDotJobs" j ON j."Id"=c."JobId"
            WHERE c."SessionId"={sessionId} AND j."AccountId"={job.AccountId} AND j."ThreadId"={job.ThreadId}
            ORDER BY c."CreatedAt" DESC,c."Id" DESC LIMIT 1
            """).SingleOrDefaultAsync(ct);

    internal static async Task<NpcGroupActionResult> WithCurrentDeliveryAsync(VolleyDraftDbContext db,
        NpcGroupActionResult result,CancellationToken ct)
    {
        if(result.Data is not JsonElement data||!data.TryGetProperty("card_job_id",out var id)||
            id.ValueKind!=JsonValueKind.String)return result;
        var card=await ReadAsync(db,id.GetString()!,ct);
        if(card is null)return result;
        var fields=data.EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.Clone(),StringComparer.Ordinal);
        fields["image_delivery_status"]=JsonSerializer.SerializeToElement(card.Status);
        fields["provider_message_id"]=JsonSerializer.SerializeToElement(card.ProviderMessageId);
        fields["image_delivery_reason"]=JsonSerializer.SerializeToElement(card.Reason);
        return result with{Data=JsonSerializer.SerializeToElement(fields)};
    }

    internal async Task<bool> RunOneAsync(CancellationToken ct)
    {
        var now=Now;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftCardJobs" SET "Status"='uncertain',"Reason"='provider_outcome_unknown'
            WHERE "Status"='sending' AND "LeaseUntil"<={now};
            """,ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftCardJobs" SET "Status"='failed',"Reason"='card_expired'
            WHERE ("Status"='queued' AND "ExpiresAt"<={now}) OR ("Status"='rendering' AND "LeaseUntil"<={now});
            """,ct);
        var row=await db.Database.SqlQuery<CardRow>($"""
            SELECT "Id","JobId","SessionId","Fingerprint","Status","CreatedAt","ExpiresAt","LeaseUntil","ProviderMessageId","Reason"
            FROM "NpcDraftCardJobs" WHERE "Status"='queued' AND "ExpiresAt">{now}
            ORDER BY "CreatedAt","Id" LIMIT 1
            """).SingleOrDefaultAsync(ct);
        if(row is null)return false;
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftCardJobs" SET "Status"='rendering',"LeaseUntil"={now+300}
            WHERE "Id"={row.Id} AND "Status"='queued' AND "ExpiresAt">{now};
            """,ct)!=1)return true;
        var timer=Stopwatch.StartNew();
        var sending=false;
        var status="failed";
        string? reason="card_unavailable",receipt=null;
        try
        {
            var job=await db.NpcDotJobs.AsNoTracking().SingleOrDefaultAsync(j=>j.Id==row.JobId,ct);
            var session=job is null?null:await AuthorizedSessionAsync(job,row,ct);
            if(job is null||session is null){reason="card_scope_or_state_changed";return true;}
            using var renderBudget=CancellationTokenSource.CreateLinkedTokenSource(ct);
            renderBudget.CancelAfter(TimeSpan.FromSeconds(120));
            var image=await cards.GenerateCourtIndexAsync(session.Id,renderBudget.Token);
            logger.LogInformation("NPC draft card job={CardId} stage=rendered elapsed_ms={Elapsed}",row.Id,timer.ElapsedMilliseconds);
            if(image is null){reason="render_unavailable";return true;}
            renderBudget.Token.ThrowIfCancellationRequested();
            db.ChangeTracker.Clear();
            session=await AuthorizedSessionAsync(job,row,ct);
            if(session is null){reason="card_scope_or_state_changed";return true;}
            var membership=await zalo.ExecuteNpcGroupActionAsync(job.AccountId,job.ThreadId,job.SenderId,job.MessageId,
                "verify_membership",JsonSerializer.SerializeToElement(new{}),false,Math.Min(Now+30,row.ExpiresAt),ct);
            if(membership.Status!="ok"){reason="card_membership_unverified";return true;}
            if(await AuthorizedSessionAsync(job,row,ct) is null){reason="card_scope_or_state_changed";return true;}
            var claimAt=Now;
            if(await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "NpcDraftCardJobs" SET "Status"='sending',"LeaseUntil"={claimAt+180}
                WHERE "Id"={row.Id} AND "Status"='rendering' AND "LeaseUntil">{claimAt} AND "ExpiresAt">{claimAt};
                """,ct)!=1){reason="card_send_claim_lost";return true;}
            sending=true;
            var sent=await zalo.SendGroupMessageAsync(job.AccountId,job.ThreadId,$"Đội hình đã lưu: {session.Name}",[],
                idempotencyKey:$"npc-draft-card:{row.Id}",imageBase64:Convert.ToBase64String(image.Data),
                imageContentType:image.ContentType,imageFileName:"court-index.png");
            if(sent.Sent&&!sent.Mock&&sent.ImageDelivered==true&&Regex.IsMatch(sent.MessageId??"",@"^[1-9]\d{0,159}$"))
            {status="delivered";receipt=sent.MessageId;reason=null;}
            else {status="uncertain";reason="image_delivery_unverified";}
            return true;
        }
        catch(Exception ex)
        {
            status=sending?"uncertain":"failed";
            reason=sending?"provider_outcome_unknown":ex is OperationCanceledException?"render_cancelled":"render_failed";
            logger.LogWarning("NPC draft card job={CardId} error={ErrorType}",row.Id,ex.GetType().Name);
            if(ct.IsCancellationRequested)throw;
            return true;
        }
        finally
        {
            using var persist=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var expected=sending?"sending":"rendering";
            try
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "NpcDraftCardJobs" SET "Status"={status},"ProviderMessageId"={receipt},"Reason"={reason},"LeaseUntil"=0
                    WHERE "Id"={row.Id} AND "Status"={expected};
                    """,persist.Token);
            }
            catch(Exception){logger.LogWarning("NPC draft card job={CardId} receipt persistence unavailable",row.Id);}
            logger.LogInformation("NPC draft card job={CardId} status={Status} elapsed_ms={Elapsed}",row.Id,status,timer.ElapsedMilliseconds);
        }
    }

    private async Task<MatchSession?> AuthorizedSessionAsync(NpcDotJob job,CardRow row,CancellationToken ct)
    {
        if(row.ExpiresAt<=Now||job.ExpiresAt<=Now||job.Scope!="group"||
            !NpcDotRouting.Enabled(config)||!NpcDotRouting.GroupOnly(config)||
            !config.GetValue("NpcDot:ActionsEnabled",true)||!config.GetValue("NpcDot:DraftDomainWritesEnabled",false))return null;
        var access=await new NpcDotAccess(db,config).ResolveAsync(new(job.Scope,job.AccountId,job.ThreadId,job.SenderId,job.MessageId,""),ct);
        if(access?.Route.Channel!="npc-group"||access.Fingerprint!=job.RouteFingerprint)return null;
        var session=await db.MatchSessions.AsNoTracking().SingleOrDefaultAsync(s=>s.Id==row.SessionId&&
            s.ZaloGroupId==job.ThreadId&&s.BotEnabled&&s.Status==SessionStatus.Finished&&
            s.ZaloConnection!=null&&s.ZaloConnection.AccountZaloId==job.AccountId&&
            s.ZaloConnection.Status==ZaloConnectionStatus.Connected,ct);
        if(session is null||row.Fingerprint!=await FingerprintAsync(history,session,ct))return null;
        return session;
    }
}

internal sealed class NpcDraftCardWorker(IServiceScopeFactory scopes,IConfiguration config,
    ILogger<NpcDraftCardWorker> logger):BackgroundService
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
                    var db=scope.ServiceProvider.GetRequiredService<VolleyDraftDbContext>();
                    await scope.ServiceProvider.GetRequiredService<NpcDotSchema>().EnsureAsync(db,ct);
                    if(await scope.ServiceProvider.GetRequiredService<NpcDraftCardQueue>().RunOneAsync(ct))continue;
                }
            }
            catch(OperationCanceledException)when(ct.IsCancellationRequested){break;}
            catch(Exception){logger.LogWarning("NPC draft card worker unavailable");}
            await Task.Delay(TimeSpan.FromSeconds(2),ct);
        }
    }
}
