using System.Text.Json;
using System.Text.RegularExpressions;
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
    private sealed record Delivery(string Status,string? ProviderMessageId=null);
    private NpcDraftDomainWorkflow Proposals => new(db,job,zalo,integration,history);

    internal async Task<NpcGroupActionResult> ExecuteAsync(string action,JsonElement args,long deadline,CancellationToken ct)
    {
        if(action=="commit_auto_draft")return await CommitAsync(args,deadline,ct);
        if(args.ValueKind!=JsonValueKind.Object || args.EnumerateObject().Any(p=>p.Name!="session_id") ||
            !args.TryGetProperty("session_id",out var value) || value.ValueKind!=JsonValueKind.String ||
            value.GetString() is not {Length:>0 and <=100} sessionId)return new("invalid");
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
            var state=await ReadCompletedAsync(session,ct);
            return state is null ? new("rejected",Reason:"draft_result_not_complete") :
                new("ok",Data:JsonSerializer.SerializeToElement(new{session_id=session.Id,name=session.Name,teams=state.TeamPreview,status="Finished"}));
        }
        if(action=="publish_draft_card")
        {
            if(!await LiveAsync(deadline,ct))return new("rejected",Reason:"request_no_longer_authorized");
            var state=await ReadCompletedAsync(session,ct);
            if(state is null)return new("rejected",Reason:"draft_result_not_complete");
            var delivery=await PublishAsync(session,job.Id,deadline,ct);
            return new(delivery.Status=="delivered"?"ok":delivery.Status=="unconfirmed"?"uncertain":"rejected",
                delivery.Status=="delivered"?NpcDotRouting.Hash("draft_card",job.Id):null,
                delivery.Status=="delivered"?null:delivery.Status,JsonSerializer.SerializeToElement(new{session_id=session.Id,image_delivery_status=delivery.Status,provider_message_id=delivery.ProviderMessageId}));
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
            "Mình sẽ đồng bộ vote lần cuối, dùng engine Draft hiện có và gửi ảnh Court Index. Chưa chia đội. "+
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
        var completed=await ReadCompletedAsync(session,ct);
        if(!drafted.IsSuccess||drafted.Value?.SessionStatus!=SessionStatus.Finished||completed is null)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "NpcDraftProposals" SET "Status"='uncertain' WHERE "Id"={id} AND "Status"='applying';
                """,ct);
            return new("uncertain",Reason:"draft_execution_unconfirmed");
        }
        var actorName=await db.ZaloGroupMessages.AsNoTracking().Where(m=>m.ZaloConnectionId==session.ZaloConnectionId&&
            m.GroupId==job.ThreadId&&m.MessageId==job.MessageId&&m.SenderId==job.SenderId)
            .Select(m=>m.SenderName).FirstOrDefaultAsync(ct)??"Zalo operator";
        var audit=await history.RecordAsync(session.Id,job.SenderId,actorName,"AutoDraft",$"Tự draft đội hình {session.Name}",before,ct);
        NpcGroupActionResult Result(Delivery delivery)=>new("ok",id,Data:JsonSerializer.SerializeToElement(new{
            proposal_id=id,kind=Kind,session_id=session.Id,applied=true,status="Finished",audit_id=audit?.Id,
            image_delivery_status=delivery.Status,provider_message_id=delivery.ProviderMessageId,teams=completed.TeamPreview}));
        // Persist the actual draft result before rendering/uploading. A lost image
        // response must never cause a repeat of the already committed draft.
        var result=Result(new("unconfirmed"));
        var json=JsonSerializer.Serialize(result,JsonOptions);
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftProposals" SET "Status"='applied',"ResultJson"={json} WHERE "Id"={id} AND "Status"='applying';
            """,ct)!=1)return new("uncertain");
        result=Result(await PublishAsync(session,id,deadline,ct));
        json=JsonSerializer.Serialize(result,JsonOptions);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftProposals" SET "ResultJson"={json} WHERE "Id"={id} AND "Status"='applied';
            """,ct);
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

    private async Task<DraftStateResponse?> ReadCompletedAsync(MatchSession session,CancellationToken ct)
    {
        var readiness=await new ZaloDraftReadinessService(db).BuildAsync(session.Id,cancellationToken:ct);
        if(readiness?.State!=ZaloDraftReadinessState.AlreadyDrafted)return null;
        var state=await new SessionDraftService(db).GetDraftStateAsync(session.AdminUserId,session.Id);
        return state.IsSuccess&&state.Value?.SessionStatus==SessionStatus.Finished?state.Value:null;
    }

    private async Task<Delivery> PublishAsync(MatchSession session,string key,long deadline,CancellationToken ct)
    {
        if(cards is null)return new("render_unavailable");
        try
        {
            var image=await cards.GenerateCourtIndexAsync(session.Id,ct);
            if(image is null)return new("render_unavailable");
            if(await LoadSessionAsync(session.Id,ct) is null||!await LiveAsync(deadline,ct))return new("request_expired_before_send");
            var send=await zalo.SendGroupMessageAsync(job.AccountId,job.ThreadId,$"Đội hình {session.Name}",[],
                idempotencyKey:$"npc-draft-card:{key}",imageBase64:Convert.ToBase64String(image.Data),
                imageContentType:image.ContentType,imageFileName:"court-index.png");
            return send.Sent&&!send.Mock&&send.ImageDelivered==true&&Regex.IsMatch(send.MessageId??"",@"^[1-9]\d{0,159}$")
                ?new("delivered",send.MessageId):new("unconfirmed");
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch{return new("unconfirmed");}
    }
}
