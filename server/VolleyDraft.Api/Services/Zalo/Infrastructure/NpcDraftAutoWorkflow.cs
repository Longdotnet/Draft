using System.Text.Json;
using System.Globalization;
using System.Data;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Contracts;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

// Dot selects a session and operation. The real actor confirms a server-bound
// proposal; the existing readiness, poll and draft engine remain authoritative.
internal sealed class NpcDraftAutoWorkflow(VolleyDraftDbContext db, NpcDotJob job,
    ZaloBridgeClient zalo, IConfiguration config, ZaloIntegrationService? integration,
    ZaloBotActionHistoryService? history, ZaloTeamCardService? cards)
{
    private const string Kind = "auto_draft";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private sealed record DraftPlan(string Fingerprint);
    private NpcDraftDomainWorkflow Proposals => new(db,job,zalo,integration,history);

    internal async Task<NpcGroupActionResult> ExecuteAsync(string action,JsonElement args,long deadline,CancellationToken ct)
    {
        if(action=="commit_auto_draft")return await CommitAsync(args,deadline,ct);
        if(args.ValueKind!=JsonValueKind.Object || args.EnumerateObject().Any(p=>p.Name!="session_id"&&
            !(action=="get_draft_result"&&p.Name=="local_date")))return new("invalid");
        string sessionId;
        if(args.TryGetProperty("session_id",out var value))
        {
            if(value.ValueKind!=JsonValueKind.String||value.GetString() is not {Length:>0 and <=100} selected||
                args.TryGetProperty("local_date",out _))return new("invalid");
            sessionId=selected;
        }
        else if(action=="get_draft_result")
        {
            var vietnamNow=DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7));
            var date=DateOnly.FromDateTime(vietnamNow.DateTime);
            if(args.TryGetProperty("local_date",out var d)&&
                (d.ValueKind!=JsonValueKind.String||!DateOnly.TryParseExact(d.GetString(),"yyyy-MM-dd",
                    CultureInfo.InvariantCulture,DateTimeStyles.None,out date)))return new("invalid");
            if(date==DateOnly.MaxValue||date==DateOnly.MinValue)return new("invalid");
            var from=new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue),TimeSpan.FromHours(7));
            var until=from.AddDays(1);
            var query=db.MatchSessions.AsNoTracking().Where(s=>s.ZaloGroupId==job.ThreadId&&s.BotEnabled&&
                s.ZaloConnection!=null&&s.ZaloConnection.AccountZaloId==job.AccountId&&
                s.ZaloConnection.Status==ZaloConnectionStatus.Connected&&s.Status!=SessionStatus.Cancelled&&s.StartTime!=null);
            if(!db.Database.IsSqlite())query=query.Where(s=>s.StartTime>=from.ToUniversalTime()&&s.StartTime<until.ToUniversalTime());
            var rows=await query.Select(s=>new{s.Id,s.Name,s.StartTime,s.Status}).ToListAsync(ct);
            var matches=rows.Where(s=>s.StartTime>=from&&s.StartTime<until).OrderBy(s=>s.StartTime).ThenBy(s=>s.Id).Take(31).ToArray();
            if(matches.Length!=1)return new("ok",Data:JsonSerializer.SerializeToElement(new{
                local_date=date.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
                selection_status=matches.Length==0?"no_session":"ambiguous",
                complete=matches.Length<=30,sessions=matches.Take(30).Select(s=>new{session_id=s.Id,name=s.Name,
                    start_time=s.StartTime!.Value.ToOffset(TimeSpan.FromHours(7)),status=s.Status.ToString()})}));
            sessionId=matches[0].Id;
        }
        else return new("invalid");
        var session=await LoadSessionAsync(sessionId,ct);
        if(session is null)return new("rejected",Reason:"session_not_verified_in_group");
        var readiness=await new ZaloDraftReadinessService(db).BuildAsync(session.Id,cancellationToken:ct);
        if(readiness is null)return new("unavailable",Reason:"draft_readiness_unavailable");
        if(action=="get_draft_readiness")return new("ok",Data:JsonSerializer.SerializeToElement(new{
            session_id=session.Id,name=session.Name,status=readiness.State.ToString(),reason=readiness.ReasonCode,
            present_players=readiness.PresentPlayerCount,effective_slots=readiness.EffectiveSlotCount,capacity=readiness.Capacity,
            missing_profiles=readiness.MissingProfileNames,linked_poll=readiness.HasLinkedPoll,
            active_pass_slots=readiness.ActivePassSlotRiskCount,ready=readiness.CanEscalate
        }));
        if(action=="get_draft_result")
        {
            var state=await ReadCompletedAsync(session,ct,readiness);
            if(state is null)
            {
                var roster=await db.SessionPlayers.AsNoTracking().Where(p=>p.SessionId==session.Id&&p.IsPresent)
                    .OrderBy(p=>p.DisplayName).ThenBy(p=>p.Id).Take(101).Select(p=>new{player_id=p.Id,name=p.DisplayName}).ToListAsync(ct);
                return new("ok",Data:JsonSerializer.SerializeToElement(new{
                    session_id=session.Id,name=session.Name,status=session.Status.ToString(),draft_completed=false,
                    result_state=session.Status==SessionStatus.Finished?"unverified":session.Status==SessionStatus.Drafting?"in_progress":"not_drafted",
                    present_players=readiness.PresentPlayerCount,effective_slots=readiness.EffectiveSlotCount,capacity=readiness.Capacity,
                    roster=roster.Take(100),roster_complete=roster.Count<=100,teams=Array.Empty<object>()}));
            }
            var latest=await NpcDraftCardQueue.LatestAsync(db,job,session.Id,ct);
            var currentCard=latest is not null&&history is not null&&latest.Fingerprint==await NpcDraftCardQueue.FingerprintAsync(history,session,ct);
            return new("ok",Data:JsonSerializer.SerializeToElement(new{session_id=session.Id,name=session.Name,teams=state.TeamPreview,status="Finished",draft_completed=true,
                image_delivery_status=currentCard?latest!.Status:"not_verified_for_current_result",
                provider_message_id=currentCard?latest!.ProviderMessageId:null}));
        }
        if(action=="publish_draft_card")
        {
            if(!await LiveAsync(deadline,ct))return new("rejected",Reason:"request_no_longer_authorized");
            var state=await ReadCompletedAsync(session,ct,readiness);
            if(state is null)return new("rejected",Reason:"draft_result_not_complete");
            if(cards is null||history is null)return new("unavailable",Reason:"card_delivery_unavailable");
            if(!await LiveAsync(deadline,ct))return new("rejected",Reason:"request_no_longer_authorized");
            var card=await NpcDraftCardQueue.EnqueueAsync(db,job,session,history,ct);
            return new("ok",card.Id,Data:JsonSerializer.SerializeToElement(new{session_id=session.Id,card_job_id=card.Id,
                image_delivery_status=card.Status,provider_message_id=card.ProviderMessageId}));
        }
        if(action!="prepare_auto_draft")return new("invalid");
        if(!await CanOperateAsync(session)||!await LiveAsync(deadline,ct))return new("forbidden",Reason:"draft_operator_required");
        if(readiness.State==ZaloDraftReadinessState.AlreadyDrafted)return new("rejected",Reason:"draft_already_exists");
        if(readiness.HasLinkedPoll)
        {
            if(integration is null)return new("unavailable",Reason:"poll_sync_unavailable");
            var synced=await integration.SyncLatestPollAsync(session.AdminUserId,session.Id);
            if(!synced.IsSuccess)return new("rejected",Reason:"poll_sync_failed");
            readiness=await new ZaloDraftReadinessService(db).BuildAsync(session.Id,cancellationToken:ct);
        }
        if(readiness is null||!readiness.CanEscalate||string.IsNullOrWhiteSpace(readiness.Fingerprint))
            return new("rejected",Reason:readiness?.ReasonCode??"draft_readiness_unavailable");
        if(await LoadSessionAsync(session.Id,ct) is not { } fresh||!await CanOperateAsync(fresh)||!await LiveAsync(deadline,ct))
            return new("rejected",Reason:"request_no_longer_authorized");
        var expires=Math.Min(Now+300,session.StartTime!.Value.ToUnixTimeSeconds());
        var prompt=$"Chốt chia đội {session.Name}: {readiness.EffectiveSlotCount}/{readiness.Capacity} slot, {session.TeamCount} team x {session.TeamSize} slot. "+
            "Mình sẽ đồng bộ vote lần cuối, dùng engine Draft hiện có. Sau khi lưu đội hình, ảnh Court Index được xử lý riêng. Chưa chia đội. "+
            "Reply trực tiếp tin này bằng ‘đồng ý’ để chạy, hoặc ‘huỷ’. Hiệu lực tối đa 5 phút.";
        return await Proposals.SendProposalAsync(Kind,NpcDotRouting.Hash(Kind,job.Id),session.Id,
            JsonSerializer.Serialize(new DraftPlan(readiness.Fingerprint),JsonOptions),expires,prompt,deadline,ct);
    }

    private async Task<NpcGroupActionResult> CommitAsync(JsonElement args,long deadline,CancellationToken ct)
    {
        if(!NpcDraftDomainWorkflow.TryId(args,out var id))return new("invalid");
        if(history is null)return new("unavailable",Reason:"domain_audit_unavailable");
        var row=await Proposals.LoadAsync(id,ct);
        if(row is null||row.Kind!=Kind||row.ConfirmJobId!=job.Id)return new("rejected",Reason:"actual_confirmation_required");
        if(row.Status=="applied"&&row.ResultJson is not null)
            return JsonSerializer.Deserialize<NpcGroupActionResult>(row.ResultJson,JsonOptions)??new("uncertain");
        if(row.Status!="pending"||row.ExpiresAt<=Now)return new("rejected",Reason:"proposal_not_active");
        var session=await LoadSessionAsync(row.SessionId,ct);
        if(session is null||!await CanOperateAsync(session)||!await LiveAsync(deadline,ct))return new("forbidden",Reason:"draft_operator_required");
        var plan=JsonSerializer.Deserialize<DraftPlan>(row.PlanJson,JsonOptions);
        if(plan is null||string.IsNullOrEmpty(plan.Fingerprint))return new("rejected",Reason:"proposal_invalid");
        var readiness=await new ZaloDraftReadinessService(db).BuildAsync(session.Id,cancellationToken:ct);
        if(readiness?.State==ZaloDraftReadinessState.AlreadyDrafted)return new("rejected",Reason:"draft_already_exists");
        if(readiness?.HasLinkedPoll==true)
        {
            if(integration is null)return new("unavailable",Reason:"poll_sync_unavailable");
            var synced=await integration.SyncLatestPollAsync(session.AdminUserId,session.Id);
            if(!synced.IsSuccess)return new("rejected",Reason:"poll_sync_failed");
            readiness=await new ZaloDraftReadinessService(db).BuildAsync(session.Id,cancellationToken:ct);
        }
        if(readiness is null||!readiness.CanEscalate||readiness.Fingerprint!=plan.Fingerprint)
            return new("rejected",Reason:"proposal_state_changed");
        if(await LoadSessionAsync(session.Id,ct) is not { } fresh||!await CanOperateAsync(fresh)||!await LiveAsync(deadline,ct))
            return new("rejected",Reason:"request_no_longer_authorized");
        var before=await history.CaptureAsync(session.Id,ct);
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftProposals" SET "Status"='applying'
            WHERE "Id"={id} AND "Status"='pending' AND "ConfirmJobId"={job.Id} AND "ExpiresAt">{Now};
            """,ct)!=1)return new("rejected",Reason:"proposal_not_active");
        // Claim is durable before the existing engine enters its own session lease.
        // Never retry a partially executed draft just because the image send failed.
        var drafted=await new SessionDraftService(db).AutoRunDraftAsync(session.AdminUserId,session.Id,false,plan.Fingerprint);
        // Once the approved engine has executed, a disconnected MCP caller
        // must not cancel the authoritative readback/audit/receipt transaction.
        // This bounded finalization performs no additional draft operation.
        using var finalize=new CancellationTokenSource(TimeSpan.FromSeconds(25));
        ct=finalize.Token;
        await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        var current=await LoadSessionAsync(session.Id,ct);
        var completed=current is null?null:await ReadCompletedAsync(current,ct);
        if(!drafted.IsSuccess||drafted.Value?.SessionStatus!=SessionStatus.Finished||completed is null||
            JsonSerializer.Serialize(drafted.Value.TeamPreview,JsonOptions)!=JsonSerializer.Serialize(completed.TeamPreview,JsonOptions))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "NpcDraftProposals" SET "Status"='uncertain' WHERE "Id"={id} AND "Status"='applying';
                """,ct);
            await tx.CommitAsync(ct);
            return new("uncertain",Reason:"draft_execution_unconfirmed");
        }
        session=current!;
        var actorName=await db.ZaloGroupMessages.AsNoTracking().Where(m=>m.ZaloConnectionId==session.ZaloConnectionId&&
            m.GroupId==job.ThreadId&&m.MessageId==job.MessageId&&m.SenderId==job.SenderId)
            .Select(m=>m.SenderName).FirstOrDefaultAsync(ct)??"Zalo operator";
        var audit=await history.RecordAsync(session.Id,job.SenderId,actorName,"AutoDraft",$"Tự draft đội hình {session.Name}",before,ct);
        // Queue delivery and persist the actual draft result in the same
        // transaction. Rendering/uploading never occupies this tool request.
        var card=cards is null?null:await NpcDraftCardQueue.EnqueueAsync(db,job,session,history,ct);
        var result=new NpcGroupActionResult("ok",id,Data:JsonSerializer.SerializeToElement(new{
            proposal_id=id,kind=Kind,session_id=session.Id,applied=true,status="Finished",audit_id=audit?.Id,
            card_job_id=card?.Id,image_delivery_status=card?.Status??"render_unavailable",
            provider_message_id=card?.ProviderMessageId,teams=completed.TeamPreview}));
        var json=JsonSerializer.Serialize(result,JsonOptions);
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftProposals" SET "Status"='applied',"ResultJson"={json} WHERE "Id"={id} AND "Status"='applying';
            """,ct)!=1)return new("uncertain");
        await tx.CommitAsync(ct);
        return result;
    }

    private Task<MatchSession?> LoadSessionAsync(string id,CancellationToken ct)=>db.MatchSessions.AsNoTracking()
        .SingleOrDefaultAsync(s=>s.Id==id&&s.ZaloGroupId==job.ThreadId&&s.BotEnabled&&s.ZaloConnection!=null&&
            s.ZaloConnection.AccountZaloId==job.AccountId&&s.ZaloConnection.Status==ZaloConnectionStatus.Connected&&s.Status!=SessionStatus.Cancelled,ct);

    private async Task<bool> CanOperateAsync(MatchSession session)
    {
        var actor=ZaloBotService.NormalizeId(job.SenderId);
        if(actor.Length==0)return false;
        if(ZaloBotService.ParseOperatorIds(session.BotOperatorZaloUserIdsJson).Contains(actor))return true;
        var role=integration is null?null:await integration.GetGroupRoleAuthorizationAsync(session.AdminUserId,session.Id,job.SenderId);
        return role?.IsSuccess==true&&role.Value?.CanOperateBot==true;
    }

    private async Task<bool> LiveAsync(long deadline,CancellationToken ct)
    {
        if(deadline<=Now)return false;
        var access=await new NpcDotAccess(db,config).ResolveAsync(new(job.Scope,job.AccountId,job.ThreadId,job.SenderId,job.MessageId,""),ct);
        return access?.Route.Channel=="npc-group"&&access.Fingerprint==job.RouteFingerprint&&
            await db.NpcDotJobs.AsNoTracking().AnyAsync(j=>j.Id==job.Id&&j.Status=="waiting"&&j.ExpiresAt>Now,ct);
    }

    private async Task<DraftStateResponse?> ReadCompletedAsync(MatchSession session,CancellationToken ct,ZaloDraftReadinessSnapshot? readiness=null)
    {
        readiness??=await new ZaloDraftReadinessService(db).BuildAsync(session.Id,cancellationToken:ct);
        if(readiness?.State!=ZaloDraftReadinessState.AlreadyDrafted)return null;
        var state=await new SessionDraftService(db).GetDraftStateAsync(session.AdminUserId,session.Id);
        return state.IsSuccess&&state.Value?.SessionStatus==SessionStatus.Finished?state.Value:null;
    }

}
