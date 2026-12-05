using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

// Resolve stable roster IDs before calling the original name-based engine.
// Both pre- and post-draft writes and the confirmation receipt are atomic.
internal sealed class NpcShareSlotWorkflow(VolleyDraftDbContext db, NpcDotJob job,
    ZaloBridgeClient zalo, IConfiguration config, ZaloIntegrationService? integration,
    ZaloBotActionHistoryService? history)
{
    private const string Kind = "share_slot";
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private sealed record Plan(string AnchorId, string[] PartnerIds, string Fingerprint, string PollBinding, bool SelfService);
    private sealed record Selection(SessionPlayer Anchor, ShareSlotParticipantInput[] Inputs, bool SelfService);
    private NpcDraftDomainWorkflow Proposals => new(db,job,zalo,integration,history);
    private SessionDraftService Engine => new(db);
    private IQueryable<MatchSession> Sessions => db.MatchSessions.AsNoTracking().Where(s =>
        s.ZaloGroupId==job.ThreadId && s.BotEnabled && s.ZaloConnection!=null &&
        s.ZaloConnection.AccountZaloId==job.AccountId && s.ZaloConnection.Status==ZaloConnectionStatus.Connected &&
        s.Status!=SessionStatus.Cancelled);

    internal async Task<NpcGroupActionResult> ExecuteAsync(string action, JsonElement args,long deadline,CancellationToken ct)
    {
        if(history is null)return new("unavailable",Reason:"domain_audit_unavailable");
        if(action=="commit_share_slot")return await CommitAsync(args,deadline,ct);
        if(action!="prepare_share_slot" || args.ValueKind!=JsonValueKind.Object ||
            args.EnumerateObject().Any(p=>p.Name is not ("session_id" or "anchor_player_id" or "partner_player_ids")) ||
            !TryString(args,"session_id",out var sessionId) || !TryString(args,"anchor_player_id",out var anchorId) ||
            !args.TryGetProperty("partner_player_ids",out var values) || values.ValueKind!=JsonValueKind.Array ||
            values.GetArrayLength() is <1 or >2 ||
            values.EnumerateArray().Any(p=>p.ValueKind!=JsonValueKind.String || p.GetString() is not {Length:>0 and <=100}))
            return new("invalid");
        var ids=values.EnumerateArray().Select(p=>p.GetString()!).ToArray();
        if(ids.Contains(anchorId)||ids.Distinct(StringComparer.Ordinal).Count()!=ids.Length)return new("invalid");
        var session=await Sessions.SingleOrDefaultAsync(s=>s.Id==sessionId,ct);
        if(session is null)return new("rejected",Reason:"session_not_verified_in_group");
        var selected=await SelectAsync(session,anchorId,ids,deadline,ct);
        if(selected is null)return new("rejected",Reason:"share_actor_or_players_unverified");
        // The legacy share flow refreshes a linked poll before preview and confirmation.
        // Do not silently use a different poll or change the source options.
        var pollBinding=await PollBindingAsync(session,ct);
        var refreshed=await RefreshPollAsync(session,anchorId,ids,pollBinding,deadline,ct);
        if(!refreshed)return new("rejected",Reason:"linked_poll_refresh_failed");
        db.ChangeTracker.Clear();
        session=await Sessions.SingleOrDefaultAsync(s=>s.Id==sessionId,ct);
        if(session is null)return new("rejected");
        selected=await SelectAsync(session,anchorId,ids,deadline,ct);
        if(selected is null || !await SelfVoteAsync(session,selected,ct))
            return new("rejected",Reason:"share_actor_or_current_vote_unverified");
        var fingerprint=await history.CaptureShareStateHashAsync(session.Id,ct);
        var preview=await Engine.PreviewShareSlotAsync(session.AdminUserId,session.Id,selected.Anchor.DisplayName,selected.Inputs,ct);
        if(!preview.IsSuccess||preview.Value is null)return new("rejected",Reason:preview.Error);
        var plan=preview.Value;
        if(plan.AlreadyApplied)return new("rejected",Reason:"already_applied");
        if(selected.SelfService&&(!plan.AnchorIsPrimary||plan.MovesExistingDraftSlot))
            return new("forbidden",Reason:"primary_owner_or_operator_required");
        if(fingerprint!=await history.CaptureShareStateHashAsync(session.Id,ct)||
            pollBinding!=await PollBindingAsync(session,ct)||!await LiveAsync(deadline,ct))
            return new("rejected",Reason:"proposal_state_changed");
        var warnings=plan.Warnings.Count==0?"":"\n"+string.Join("\n",plan.Warnings);
        var placement=plan.IsPostDraft?$"Team: {plan.TeamName}; điểm {plan.CurrentTeamScore:0.##} → {plan.ProjectedTeamScore:0.##}.":
            $"Danh sách dự kiến {plan.PresentPlayerCount} người, {plan.EffectiveSlotCount} slot.";
        var prompt=$"Share/rotation slot {session.Name}: {plan.ProposedSlotDisplayName}. {placement}{warnings}\nChưa ghép slot. Nếu có poll liên kết trước draft, danh sách vote đã được kiểm tra lại. Reply trực tiếp tin này bằng ‘đồng ý’ để áp dụng hoặc ‘huỷ’. Hiệu lực tối đa 5 phút.";
        return await Proposals.SendProposalAsync(Kind,NpcDotRouting.Hash(Kind,job.Id),session.Id,
            JsonSerializer.Serialize(new Plan(anchorId,ids,fingerprint,pollBinding,selected.SelfService),JsonOptions),
            Math.Min(Now+300,session.StartTime?.ToUnixTimeSeconds()??long.MaxValue),prompt,deadline,ct);
    }

    private async Task<NpcGroupActionResult> CommitAsync(JsonElement args,long deadline,CancellationToken ct)
    {
        if(!NpcDraftDomainWorkflow.TryId(args,out var id))return new("invalid");
        var row=await Proposals.LoadAsync(id,ct);
        if(row is null||row.Kind!=Kind||row.ConfirmJobId!=job.Id)return new("rejected",Reason:"actual_confirmation_required");
        if(row.Status=="applied"&&row.ResultJson is not null)
            return JsonSerializer.Deserialize<NpcGroupActionResult>(row.ResultJson,JsonOptions)??new("uncertain");
        if(row.Status!="pending"||row.ExpiresAt<=Now)return new("rejected",Reason:"proposal_not_active");
        var plan=JsonSerializer.Deserialize<Plan>(row.PlanJson,JsonOptions);
        var session=await Sessions.SingleOrDefaultAsync(s=>s.Id==row.SessionId,ct);
        if(plan is null||session is null)return new("rejected");
        var selected=await SelectAsync(session,plan.AnchorId,plan.PartnerIds,deadline,ct);
        if(selected is null||selected.SelfService!=plan.SelfService)return new("forbidden");
        if(!await RefreshPollAsync(session,plan.AnchorId,plan.PartnerIds,plan.PollBinding,deadline,ct))
            return new("rejected",Reason:"linked_poll_refresh_failed_or_changed");
        db.ChangeTracker.Clear();
        await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        session=await Sessions.SingleOrDefaultAsync(s=>s.Id==row.SessionId,ct);
        if(session is null||session.BotActionLeaseUntil>=DateTimeOffset.UtcNow)return new("rejected",Reason:"session_busy_or_unavailable");
        selected=await SelectAsync(session,plan.AnchorId,plan.PartnerIds,deadline,ct);
        if(selected is null||selected.SelfService!=plan.SelfService||!await SelfVoteAsync(session,selected,ct))
            return new("forbidden");
        if(plan.Fingerprint!=await history!.CaptureShareStateHashAsync(session.Id,ct)||
            plan.PollBinding!=await PollBindingAsync(session,ct))
            return new("rejected",Reason:"proposal_state_changed");
        var preview=await Engine.PreviewShareSlotAsync(session.AdminUserId,session.Id,selected.Anchor.DisplayName,selected.Inputs,ct);
        if(!preview.IsSuccess||preview.Value is null)return new("rejected",Reason:preview.Error);
        if(preview.Value.AlreadyApplied||selected.SelfService&&(!preview.Value.AnchorIsPrimary||preview.Value.MovesExistingDraftSlot))
            return new("rejected",Reason:"share_no_longer_valid");
        if(!await LiveAsync(deadline,ct))return new("forbidden");
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftProposals" SET "Status"='applying' WHERE "Id"={id} AND "Status"='pending'
                AND "ConfirmJobId"={job.Id} AND "ExpiresAt">{Now};
            """,ct)!=1)return new("rejected",Reason:"proposal_not_active");
        var before=await history.CaptureAsync(session.Id,ct);
        var lease="npc-domain:"+id;
        if(!preview.Value.IsPostDraft)
        {
            var leaseUntil=DateTimeOffset.UtcNow.AddMinutes(2);
            if(await db.MatchSessions.Where(s=>s.Id==session.Id&&s.BotActionLeaseToken==session.BotActionLeaseToken)
                .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.BotActionLeaseToken,lease).SetProperty(x=>x.BotActionLeaseName,"ShareSlot")
                    .SetProperty(x=>x.BotActionLeaseUntil,leaseUntil),ct)!=1)
                return new("rejected",Reason:"session_busy");
            var applied=await Engine.SharePreDraftSlotAsync(session.AdminUserId,session.Id,preview.Value.AnchorPlayerName,
                preview.Value.PartnerInputs,useCallerTransaction:true);
            if(!applied.IsSuccess||applied.Value is null)return new("rejected",Reason:applied.Error);
            if(await db.MatchSessions.Where(s=>s.Id==session.Id&&s.BotActionLeaseToken==lease)
                .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.BotActionLeaseToken,(string?)null).SetProperty(x=>x.BotActionLeaseName,(string?)null)
                    .SetProperty(x=>x.BotActionLeaseUntil,(DateTimeOffset?)null),ct)!=1)return new("uncertain",Reason:"session_lease_lost");
        }
        else
        {
            // Each original post-draft call owns its lease, but all partners
            // participate in this outer transaction: no partially applied +2.
            foreach(var input in preview.Value.PartnerInputs)
            {
                var applied=await Engine.SharePostDraftSlotAsync(session.AdminUserId,session.Id,preview.Value.AnchorPlayerName,input);
                if(!applied.IsSuccess||applied.Value is null)return new("rejected",Reason:applied.Error);
                db.ChangeTracker.Clear();
            }
        }
        var actual=await db.DraftSlots.AsNoTracking().Include(s=>s.Players)
            .Where(s=>s.SessionId==session.Id&&s.Type==DraftSlotType.Shared&&s.Players.Any(p=>p.SessionPlayerId==plan.AnchorId))
            .SingleOrDefaultAsync(ct);
        if(actual is null||plan.PartnerIds.Any(p=>!actual.Players.Any(l=>l.SessionPlayerId==p)))
            return new("uncertain",Reason:"share_save_unverified");
        var actorName=await db.ZaloGroupMessages.AsNoTracking().Where(m=>m.ZaloConnectionId==session.ZaloConnectionId&&
            m.GroupId==job.ThreadId&&m.MessageId==job.MessageId&&m.SenderId==job.SenderId)
            .Select(m=>m.SenderName).FirstOrDefaultAsync(ct)??"Zalo member";
        var audit=await history.RecordAsync(session.Id,job.SenderId,actorName,"ShareSlot",$"Ghép share slot {actual.DisplayName} trong {session.Name}",before,ct);
        if(audit is null)return new("rejected",Reason:"domain_audit_missing");
        var result=new NpcGroupActionResult("ok",id,Data:JsonSerializer.SerializeToElement(new {
            proposal_id=id,session_id=session.Id,applied=true,slot_id=actual.Id,name=actual.DisplayName,
            player_ids=actual.Players.OrderBy(p=>p.RotationOrder).Select(p=>p.SessionPlayerId),
            team_id=actual.AssignedTeamId,score=actual.AverageScore,audit_id=audit.Id}));
        var json=JsonSerializer.Serialize(result,JsonOptions);
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftProposals" SET "Status"='applied',"ResultJson"={json} WHERE "Id"={id} AND "Status"='applying';
            """,ct)!=1)return new("uncertain");
        await tx.CommitAsync(ct);
        return result;
    }

    private async Task<Selection?> SelectAsync(MatchSession session,string anchorId,string[] ids,long deadline,CancellationToken ct)
    {
        if(session.Status==SessionStatus.Drafting||session.StartTime<=DateTimeOffset.UtcNow||!await LiveAsync(deadline,ct))return null;
        var players=await db.SessionPlayers.AsNoTracking().Include(p=>p.PlayerProfile).Where(p=>p.SessionId==session.Id).ToListAsync(ct);
        var anchor=players.SingleOrDefault(p=>p.Id==anchorId&&p.IsPresent);
        if(anchor is null)return null;
        var actor=ZaloBotService.NormalizeId(job.SenderId);
        var self=actor.Length>0&&ZaloBotService.NormalizeId(anchor.PlayerProfile?.ZaloUserId)==actor &&
            players.Count(p=>ZaloBotService.NormalizeId(p.PlayerProfile?.ZaloUserId)==actor)==1;
        var permitted=ZaloBotService.ParseOperatorIds(session.BotOperatorZaloUserIdsJson).Contains(actor);
        if(!permitted&&integration is not null)
        {
            var role=await integration.GetGroupRoleAuthorizationAsync(session.AdminUserId,session.Id,job.SenderId);
            permitted=role.IsSuccess&&role.Value?.CanOperateBot==true;
        }
        if(!permitted&&!self)return null;
        // Reject ambiguous name references rather than allow the original engine's
        // fuzzy selector to resolve a different player from the verified ID.
        bool Unique(SessionPlayer p)=>!string.IsNullOrWhiteSpace(ZaloBotIntelligence.Normalize(p.DisplayName))&&
            players.Count(x=>ZaloBotIntelligence.Normalize(x.DisplayName)==ZaloBotIntelligence.Normalize(p.DisplayName))==1;
        if(!Unique(anchor))return null;
        if(session.Status==SessionStatus.Finished)
        {
            var assigned=await db.DraftSlots.AsNoTracking().Where(s=>s.SessionId==session.Id&&s.AssignedTeamId!=null)
                .SelectMany(s=>s.Players.Select(p=>p.SessionPlayerId)).ToListAsync(ct);
            if(assigned.Count(p=>p==anchorId)!=1||ids.Any(id=>assigned.Count(p=>p==id)!=1))return null;
        }
        var inputs=new List<ShareSlotParticipantInput>();
        foreach(var id in ids)
        {
            var p=players.SingleOrDefault(x=>x.Id==id);
            if(p is null||!Unique(p)||session.Status==SessionStatus.Finished&&!p.IsPresent)return null;
            var normalized=ZaloBotIntelligence.Normalize(p.DisplayName);
            if(normalized.StartsWith("ban cua ",StringComparison.Ordinal)||normalized.StartsWith("ban share cung ",StringComparison.Ordinal))
                return null;
            // Existing roster identity only; never create or link a guessed UID.
            inputs.Add(new(p.DisplayName));
        }
        return new(anchor,inputs.ToArray(),!permitted);
    }

    private async Task<PollImport?> LatestPollAsync(MatchSession session,CancellationToken ct)
    {
        var imports=await db.PollImports.AsNoTracking().Where(p=>p.SessionId==session.Id&&p.ZaloGroupId==job.ThreadId).ToListAsync(ct);
        return imports.OrderByDescending(p=>p.ImportedAt).ThenBy(p=>p.Id).FirstOrDefault();
    }
    private static string PollBinding(PollImport? poll)=>poll is null?"":NpcDotRouting.Hash(poll.PollId,poll.SelectedOptionIdsJson);
    private async Task<string> PollBindingAsync(MatchSession session,CancellationToken ct)=>PollBinding(await LatestPollAsync(session,ct));
    private async Task<bool> RefreshPollAsync(MatchSession session,string anchorId,string[] ids,string binding,long deadline,CancellationToken ct)
    {
        var latest=await LatestPollAsync(session,ct);
        if(PollBinding(latest)!=binding)return false;
        if(session.Status==SessionStatus.Finished)return true;
        if(latest is null)return true;
        var options=JsonSerializer.Deserialize<string[]>(latest.SelectedOptionIdsJson);
        if(integration is null||options is not {Length:>0})return false;
        var result=await integration.SyncLatestPollAsync(session.AdminUserId,session.Id,
            expectedPollId:latest.PollId,expectedOptionIds:options,authorizeBeforeImport:async()=>{
                var fresh=await Sessions.SingleOrDefaultAsync(s=>s.Id==session.Id,ct);
                return fresh is not null&&fresh.Status==session.Status&&
                    binding==await PollBindingAsync(fresh,ct)&&
                    await SelectAsync(fresh,anchorId,ids,deadline,ct) is not null;
            });
        return result.IsSuccess;
    }
    private async Task<bool> SelfVoteAsync(MatchSession session,Selection selected,CancellationToken ct)
    {
        if(!selected.SelfService||session.Status==SessionStatus.Finished)return true;
        var latest=await LatestPollAsync(session,ct);
        return latest is not null&&ZaloBotService.HasCurrentPollVote(selected.Anchor.SourcePollId,selected.Anchor.SourceOptionIdsJson,latest.PollId,latest.SelectedOptionIdsJson);
    }
    private async Task<bool> LiveAsync(long deadline,CancellationToken ct)
    {
        if(deadline<=Now)return false;
        var access=await new NpcDotAccess(db,config).ResolveAsync(new(job.Scope,job.AccountId,job.ThreadId,job.SenderId,job.MessageId,""),ct);
        return access?.Route.Channel=="npc-group"&&access.Fingerprint==job.RouteFingerprint&&
            await db.NpcDotJobs.AsNoTracking().AnyAsync(j=>j.Id==job.Id&&j.Status=="waiting"&&j.ExpiresAt>Now,ct);
    }
    private static bool TryString(JsonElement args,string key,out string value)
    {
        value=args.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        return !string.IsNullOrWhiteSpace(value)&&value.Length<=100;
    }
}
