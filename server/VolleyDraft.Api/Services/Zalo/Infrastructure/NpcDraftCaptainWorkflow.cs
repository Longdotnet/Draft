using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Contracts;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

internal sealed class NpcDraftCaptainWorkflow(VolleyDraftDbContext db, NpcDotJob job,
    ZaloBridgeClient zalo, IConfiguration config, ZaloIntegrationService? integration,
    ZaloBotActionHistoryService? history)
{
    private const string Kind = "manual_captains";
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private sealed record Plan(string[] PlayerIds, string Fingerprint);
    private NpcDraftDomainWorkflow Proposals => new(db,job,zalo,integration,history);
    private SessionDraftService Engine => new(db);

    internal async Task<NpcGroupActionResult> ExecuteAsync(string action, JsonElement args, long deadline, CancellationToken ct)
    {
        if (action == "commit_manual_captains") return await CommitAsync(args,deadline,ct);
        if (args.ValueKind != JsonValueKind.Object ||
            args.EnumerateObject().Any(p => p.Name != "session_id" && !(action == "prepare_manual_captains" && p.Name == "player_ids")) ||
            !args.TryGetProperty("session_id",out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not {Length:>0 and <=100} sessionId) return new("invalid");
        var session = await LoadAsync(sessionId,ct);
        if (session is null) return new("rejected",Reason:"session_not_verified_in_group");
        if (action == "get_captains")
        {
            var saved = await Engine.GetCaptainsAsync(session.AdminUserId,session.Id);
            if (!saved.IsSuccess || saved.Value is null) return new("rejected",Reason:saved.Error);
            var roster = await db.SessionPlayers.AsNoTracking().Where(p=>p.SessionId==sessionId && p.IsPresent).ToListAsync(ct);
            return new("ok",Data:JsonSerializer.SerializeToElement(new {
                session_id=session.Id, status=session.Status.ToString(), required_count=session.TeamCount,
                captains=saved.Value.Captains.Select(c=>new {team_id=c.TeamId,team_name=c.TeamName,player_id=c.SessionPlayerId,name=c.DisplayName,score=c.Score}),
                balance=saved.Value.Balance,
                eligible_players=roster.Where(SessionDraftService.IsValidCaptain).Select(p=>new {player_id=p.Id,name=p.DisplayName,score=p.Score})
            },JsonOptions));
        }
        if (action != "prepare_manual_captains") return new("invalid");
        if (history is null) return new("unavailable",Reason:"domain_audit_unavailable");
        if (!await CanOperateAsync(session) || !await LiveAsync(deadline,ct)) return new("forbidden",Reason:"draft_operator_required");
        if (!CanChoose(session)) return new("rejected",Reason:"draft_already_started");
        if (!args.TryGetProperty("player_ids",out var ids) || ids.ValueKind!=JsonValueKind.Array ||
            ids.GetArrayLength()!=session.TeamCount || ids.GetArrayLength()>12 ||
            ids.EnumerateArray().Any(p=>p.ValueKind!=JsonValueKind.String || p.GetString() is not {Length:>0 and <=100}))
            return new("invalid",Reason:"captain_count_mismatch");
        var selected=ids.EnumerateArray().Select(p=>p.GetString()!).ToArray();
        if (selected.Distinct(StringComparer.Ordinal).Count()!=selected.Length) return new("invalid",Reason:"duplicate_captain");
        // Bind a conservative full session snapshot to the preview. Existing engine
        // performs authoritative relationship, shared-slot and balance validation.
        var before=await history.CaptureAsync(session.Id,ct);
        var players=await db.SessionPlayers.AsNoTracking().Where(p=>p.SessionId==sessionId && selected.Contains(p.Id)).ToListAsync(ct);
        if (players.Count!=selected.Length || players.Any(p=>!SessionDraftService.IsValidCaptain(p)))
            return new("rejected",Reason:"captain_not_eligible");
        var names=selected.Select(id=>players.Single(p=>p.Id==id).DisplayName);
        if (!await LiveAsync(deadline,ct)) return new("forbidden",Reason:"request_no_longer_authorized");
        var prompt=$"Chọn đại diện {session.Name}: {string.Join(", ",names)} theo thứ tự đội. Chưa lưu, chưa chia đội; sẽ kiểm tra ràng buộc cùng/khác team và share slot bằng engine Draft. Reply trực tiếp tin này bằng ‘đồng ý’ để áp dụng, hoặc ‘huỷ’. Hiệu lực tối đa 5 phút.";
        return await Proposals.SendProposalAsync(Kind,NpcDotRouting.Hash(Kind,job.Id),session.Id,
            JsonSerializer.Serialize(new Plan(selected,before.Hash),JsonOptions),
            Math.Min(Now+300,session.StartTime?.ToUnixTimeSeconds()??long.MaxValue),prompt,deadline,ct);
    }

    private async Task<NpcGroupActionResult> CommitAsync(JsonElement args,long deadline,CancellationToken ct)
    {
        if (!NpcDraftDomainWorkflow.TryId(args,out var id)) return new("invalid");
        if (history is null) return new("unavailable",Reason:"domain_audit_unavailable");
        await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        var row=await Proposals.LoadAsync(id,ct);
        if (row is null || row.Kind!=Kind || row.ConfirmJobId!=job.Id) return new("rejected",Reason:"actual_confirmation_required");
        if (row.Status=="applied" && row.ResultJson is not null)
            return JsonSerializer.Deserialize<NpcGroupActionResult>(row.ResultJson,JsonOptions)??new("uncertain");
        if (row.Status!="pending" || row.ExpiresAt<=Now) return new("rejected",Reason:"proposal_not_active");
        var session=await LoadAsync(row.SessionId,ct);
        if (session is null || !await CanOperateAsync(session) || !await LiveAsync(deadline,ct))
            return new("forbidden",Reason:"draft_operator_required");
        if (!CanChoose(session)) return new("rejected",Reason:"draft_already_started");
        var plan=JsonSerializer.Deserialize<Plan>(row.PlanJson,JsonOptions);
        var before=await history.CaptureAsync(session.Id,ct);
        if (plan is null || before.Hash!=plan.Fingerprint) return new("rejected",Reason:"proposal_state_changed");
        var now=DateTimeOffset.UtcNow;
        if (session.BotActionLeaseUntil>=now) return new("rejected",Reason:"session_busy");
        var lease="npc-domain:"+id;
        if(await db.MatchSessions.Where(s=>s.Id==session.Id&&s.BotActionLeaseToken==session.BotActionLeaseToken)
            .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.BotActionLeaseToken,lease).SetProperty(x=>x.BotActionLeaseName,"ManualCaptains")
                .SetProperty(x=>x.BotActionLeaseUntil,now.AddMinutes(2)),ct)!=1)return new("rejected",Reason:"session_busy");
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftProposals" SET "Status"='applying' WHERE "Id"={id} AND "Status"='pending'
              AND "ConfirmJobId"={job.Id} AND "ExpiresAt">{Now};
            """,ct)!=1)return new("rejected",Reason:"proposal_not_active");
        var applied=await Engine.SetManualCaptainsAsync(session.AdminUserId,session.Id,new ManualCaptainsRequest(plan.PlayerIds));
        if(!applied.IsSuccess || applied.Value is null)return new("rejected",Reason:applied.Error);
        var saved=await Engine.GetCaptainsAsync(session.AdminUserId,session.Id);
        if(!saved.IsSuccess || saved.Value is null ||
            !saved.Value.Captains.Select(c=>c.SessionPlayerId).SequenceEqual(plan.PlayerIds) ||
            !await db.MatchSessions.AsNoTracking().AnyAsync(s=>s.Id==session.Id && s.Status==SessionStatus.CaptainSelection,ct))
            return new("uncertain",Reason:"captain_save_unverified");
        var actorName=await db.ZaloGroupMessages.AsNoTracking().Where(m=>m.ZaloConnectionId==session.ZaloConnectionId&&
            m.GroupId==job.ThreadId&&m.MessageId==job.MessageId&&m.SenderId==job.SenderId)
            .Select(m=>m.SenderName).FirstOrDefaultAsync(ct)??"Zalo operator";
        var audit=await history.RecordAsync(session.Id,job.SenderId,actorName,"ManualCaptains",
            $"Chọn đại diện: {string.Join(", ",saved.Value.Captains.Select(c=>c.DisplayName))}",before,ct);
        if(audit is null)return new("rejected",Reason:"domain_audit_missing");
        if(await db.MatchSessions.Where(s=>s.Id==session.Id&&s.BotActionLeaseToken==lease)
            .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.BotActionLeaseToken,(string?)null).SetProperty(x=>x.BotActionLeaseName,(string?)null)
                .SetProperty(x=>x.BotActionLeaseUntil,(DateTimeOffset?)null),ct)!=1)return new("uncertain",Reason:"session_lease_lost");
        var result=new NpcGroupActionResult("ok",id,Data:JsonSerializer.SerializeToElement(new {
            proposal_id=id,session_id=session.Id,applied=true,status="CaptainSelection",captains=saved.Value.Captains,
            balance=saved.Value.Balance,audit_id=audit.Id},JsonOptions));
        var json=JsonSerializer.Serialize(result,JsonOptions);
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftProposals" SET "Status"='applied',"ResultJson"={json} WHERE "Id"={id} AND "Status"='applying';
            """,ct)!=1)return new("uncertain");
        await tx.CommitAsync(ct);
        return result;
    }

    private static bool CanChoose(MatchSession session) =>
        session.Status is SessionStatus.Setup or SessionStatus.CaptainSelection &&
        (session.StartTime is null || session.StartTime>DateTimeOffset.UtcNow);
    private Task<MatchSession?> LoadAsync(string id,CancellationToken ct)=>db.MatchSessions.AsNoTracking()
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
}
