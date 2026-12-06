using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Contracts;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;
using VolleyDraft.Api.Services.Zalo.Conversation;

namespace VolleyDraft.Api.Services;

// Durable domain proposals bind a canonical server-sent preview to a real
// subsequent provider reply. The model chooses a workflow, never its authority.
internal sealed class NpcDraftDomainWorkflow(VolleyDraftDbContext db, NpcDotJob job,
    ZaloBridgeClient zalo, ZaloIntegrationService? integration, ZaloBotActionHistoryService? history)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string Kind = "team_relationship";
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal sealed record ProposalRow(string Id, string JobId, string Kind, string SessionId, string PlanJson, long ExpiresAt,
        string Status, string? PromptMessageId, string? ConfirmJobId, string? ResultJson);
    private sealed record PlanPayload(string[] RequestedIds, TeamPreferencePreview Plan);

    internal async Task<NpcGroupActionResult> PrepareAsync(JsonElement args, long deadline, CancellationToken ct)
    {
        var evaluation = await new NpcDraftDomain(db,job,integration).EvaluateAsync("preview_team_relationship",args,ct);
        if (evaluation.Proposal is not { } prepared) return evaluation.Result;
        var plan = prepared.Plan;
        if (!plan.IsFeasible || plan.AlreadyApplied)
            return new("rejected",Reason:plan.AlreadyApplied?"already_applied":"infeasible",Data:evaluation.Result.Data);
        if (deadline<=Now) return new("rejected",Reason:"request_expired");
        var id=NpcDotRouting.Hash(Kind,job.Id);
        var expires=Now+300;
        var payload=JsonSerializer.Serialize(new PlanPayload(prepared.RequestedIds,plan),JsonOptions);
        var preview=ZaloTeamPreferenceReplyText.Preview(ZaloReplyLanguage.Vietnamese,prepared.Session.Name,plan);
        var instruction=preview.LastIndexOf("Mình chưa đổi dữ liệu.",StringComparison.Ordinal);
        if(instruction>=0)preview=preview[..instruction];
        var action=plan.Operation==ZaloTeamRelationshipOperation.Change?"Đổi sang":plan.Operation==ZaloTeamRelationshipOperation.Clear?"Bỏ yêu cầu":"Ghi nhận yêu cầu";
        var relation=plan.Relation==ZaloTeamRelationshipKind.Apart?"khác team":"chung team";
        var prompt=$"{action} {relation}: {prepared.Session.Name}\n{preview}Mình chưa đổi dữ liệu. Reply trực tiếp tin này bằng ‘đồng ý’ để áp dụng, hoặc ‘huỷ’. Hiệu lực 5 phút.";
        return await SendProposalAsync(Kind,id,prepared.Session.Id,payload,expires,prompt,deadline,ct);
    }

    internal async Task<NpcGroupActionResult> SendProposalAsync(string kind,string id,string sessionId,string payload,long expires,string prompt,long deadline,CancellationToken ct)
    {
        if(deadline<=Now)return new("rejected",Reason:"request_expired");
        var inserted=await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "NpcDraftProposals" ("Id","JobId","Kind","SessionId","PlanJson","ExpiresAt","Status")
            VALUES ({id},{job.Id},{kind},{sessionId},{payload},{expires},'sending')
            ON CONFLICT ("Id") DO NOTHING;
            """,ct);
        if(inserted!=1)return new("uncertain",Reason:"proposal_already_attempted");
        var sent=await zalo.SendNpcQuoteAsync(job.AccountId,job.ThreadId,job.SenderId,job.MessageId,prompt,deadline,ct);
        if(sent.Status!="ok"||!Regex.IsMatch(sent.ReceiptId??"",@"^[1-9]\d{0,159}$"))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "NpcDraftProposals" SET "Status"='uncertain' WHERE "Id"={id} AND "Status"='sending';
                """,ct);
            return new("uncertain",Reason:"confirmation_prompt_unverified");
        }
        // Only a real, verified provider receipt makes a proposal confirmable.
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftProposals" SET "Status"='pending',"PromptMessageId"={sent.ReceiptId}
            WHERE "Id"={id} AND "Status"='sending';
            """,ct)!=1)return new("uncertain");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftProposals" SET "Status"='superseded'
            WHERE "Id"<>{id} AND "Status"='pending' AND "JobId" IN
            (SELECT "Id" FROM "NpcDotJobs" WHERE "AccountId"={job.AccountId} AND "ThreadId"={job.ThreadId} AND "SenderId"={job.SenderId});
            """,ct);
        await tx.CommitAsync(ct);
        return new("ok",id,Data:JsonSerializer.SerializeToElement(new{proposal_id=id,kind,status="awaiting_confirmation", prompt_delivered=true, applied=false, expires_at=expires}));
    }

    internal async Task<NpcGroupActionResult> StatusAsync(JsonElement args,CancellationToken ct)
    {
        if(!TryId(args,out var id))return new("invalid");
        var row=await LoadAsync(id,ct);
        if(row is null)return new("rejected",Reason:"proposal_not_found");
        if(row.Status=="applied"&&row.ResultJson is not null)
            return await NpcDraftCardQueue.WithCurrentDeliveryAsync(db,
                JsonSerializer.Deserialize<NpcGroupActionResult>(row.ResultJson,JsonOptions)??new("uncertain"),ct);
        return new("ok",Data:JsonSerializer.SerializeToElement(new{proposal_id=id,kind=row.Kind,status=row.Status=="pending"&&row.ExpiresAt<=Now?"expired":row.Status,
            confirmed=row.ConfirmJobId==job.Id,applied=false}));
    }

    internal async Task<NpcGroupActionResult> CommitAsync(JsonElement args,CancellationToken ct)
    {
        if(!TryId(args,out var id))return new("invalid");
        if(history is null)return new("unavailable",Reason:"domain_audit_unavailable");
        await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        var row=await LoadAsync(id,ct);
        if(row is null || row.Kind!=Kind || row.ConfirmJobId!=job.Id)return new("rejected",Reason:"actual_confirmation_required");
        if(row.Status=="applied"&&row.ResultJson is not null)
            return JsonSerializer.Deserialize<NpcGroupActionResult>(row.ResultJson,JsonOptions)??new("uncertain");
        if(row.Status!="pending"||row.ExpiresAt<=Now)return new("rejected",Reason:"proposal_not_active");
        var payload=JsonSerializer.Deserialize<PlanPayload>(row.PlanJson,JsonOptions);
        if(payload is null||payload.Plan.SessionId!=row.SessionId)return new("rejected",Reason:"proposal_invalid");
        var plan=payload.Plan;
        var current=await new NpcDraftDomain(db,job,integration).EvaluateAsync("preview_team_relationship",JsonSerializer.SerializeToElement(new{
            session_id=row.SessionId,player_ids=payload.RequestedIds,relation=plan.Relation.ToString().ToLowerInvariant(),operation=plan.Operation.ToString().ToLowerInvariant()}),ct);
        if(current.Proposal is not { } prepared)return current.Result;
        if(!prepared.Plan.IsFeasible||prepared.Plan.AlreadyApplied||prepared.Plan.StateToken!=plan.StateToken)
            return new("rejected",Reason:"proposal_state_changed",Data:current.Result.Data);
        var session=prepared.Session;
        var now=DateTimeOffset.UtcNow;
        if(session.BotActionLeaseUntil>=now)return new("rejected",Reason:"session_busy");
        var lease="npc-domain:"+id;
        if(await db.MatchSessions.Where(s=>s.Id==session.Id&&s.BotActionLeaseToken==session.BotActionLeaseToken)
            .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.BotActionLeaseToken,lease).SetProperty(x=>x.BotActionLeaseName,"TeamPreference")
                .SetProperty(x=>x.BotActionLeaseUntil,now.AddMinutes(2)),ct)!=1)return new("rejected",Reason:"session_busy");
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftProposals" SET "Status"='applying' WHERE "Id"={id} AND "Status"='pending' AND "ConfirmJobId"={job.Id} AND "ExpiresAt">{Now};
            """,ct)!=1)return new("rejected",Reason:"proposal_not_active");
        var before=await history.CaptureAsync(session.Id,ct);
        var applied=await new SessionDraftService(db).ApplyTeamRelationshipPreviewAsync(session.AdminUserId,plan);
        if(!applied.IsSuccess||applied.Value is null)return new("rejected",Reason:applied.Error);
        var actual=applied.Value;
        var actorName=await db.ZaloGroupMessages.AsNoTracking().Where(m=>m.ZaloConnectionId==session.ZaloConnectionId&&m.GroupId==job.ThreadId&&m.MessageId==job.MessageId&&m.SenderId==job.SenderId)
            .Select(m=>m.SenderName).FirstOrDefaultAsync(ct)??prepared.ActorName??"Zalo operator";
        var audit=await history.RecordAsync(session.Id,job.SenderId,actorName,"TeamPreference",
            $"{actual.Operation} {actual.Relation}: {string.Join(", ",actual.PlayerNames)}",before,ct);
        if(actual.Changed&&audit is null)return new("rejected",Reason:"domain_audit_missing");
        if(await db.MatchSessions.Where(s=>s.Id==session.Id&&s.BotActionLeaseToken==lease)
            .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.BotActionLeaseToken,(string?)null).SetProperty(x=>x.BotActionLeaseName,(string?)null)
                .SetProperty(x=>x.BotActionLeaseUntil,(DateTimeOffset?)null),ct)!=1)return new("uncertain",Reason:"session_lease_lost");
        var result=new NpcGroupActionResult("ok",id,Data:JsonSerializer.SerializeToElement(new{proposal_id=id,session_id=session.Id,
            applied=true,changed=actual.Changed,relation=actual.Relation.ToString().ToLowerInvariant(),operation=actual.Operation.ToString().ToLowerInvariant(),
            player_names=actual.PlayerNames,audit_id=audit?.Id}));
        var json=JsonSerializer.Serialize(result,JsonOptions);
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftProposals" SET "Status"='applied',"ResultJson"={json} WHERE "Id"={id} AND "Status"='applying';
            """,ct)!=1)return new("uncertain");
        await tx.CommitAsync(ct);
        return result;
    }

    internal Task<ProposalRow?> LoadAsync(string id,CancellationToken ct)=>db.Database.SqlQuery<ProposalRow>($"""
        SELECT p."Id",p."JobId",p."Kind",p."SessionId",p."PlanJson",p."ExpiresAt",p."Status",p."PromptMessageId",p."ConfirmJobId",p."ResultJson"
        FROM "NpcDraftProposals" p JOIN "NpcDotJobs" j ON j."Id"=p."JobId"
        WHERE p."Id"={id} AND j."AccountId"={job.AccountId} AND j."ThreadId"={job.ThreadId}
          AND j."SenderId"={job.SenderId} AND j."RouteFingerprint"={job.RouteFingerprint}
        """).SingleOrDefaultAsync(ct);

    internal static async Task<bool> HasAnchorAsync(VolleyDraftDbContext db,ZaloIncomingMessageEvent original,CancellationToken ct)
    {
        if(original.Quote is not {MessageId:{Length:>0} promptId} quote||quote.SenderId!=original.BotId)return false;
        return (await db.Database.SqlQuery<string>($"""
            SELECT p."Id" AS "Value" FROM "NpcDraftProposals" p JOIN "NpcDotJobs" j ON j."Id"=p."JobId"
            WHERE p."PromptMessageId"={promptId} AND j."AccountId"={original.AccountId} AND j."ThreadId"={original.GroupId} LIMIT 1;
            """).ToListAsync(ct)).Count==1;
    }

    internal static async Task BindConfirmationAsync(VolleyDraftDbContext db,ZaloIncomingMessageEvent original,string jobId,CancellationToken ct)
    {
        if(original.Quote is not {MessageId:{Length:>0} promptId} quote||quote.SenderId!=original.BotId)return;
        var question=ZaloBotService.ExtractQuestion(original);
        var confirm=ZaloConfirmationPolicy.IsExactConfirmation(question);
        var cancel=ZaloBotIntelligence.IsCancel(question);
        if(!confirm&&!cancel)return;
        var status=cancel?"cancelled":"pending";
        var confirmation=jobId;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftProposals" SET "Status"={status},"ConfirmJobId"={confirmation}
            WHERE "PromptMessageId"={promptId} AND "Status"='pending' AND "ConfirmJobId" IS NULL AND "ExpiresAt">{Now}
              AND "JobId" IN (SELECT src."Id" FROM "NpcDotJobs" src JOIN "NpcDotJobs" dst ON dst."Id"={jobId}
                WHERE src."Id"<>dst."Id" AND src."AccountId"={original.AccountId} AND src."ThreadId"={original.GroupId}
                  AND src."SenderId"={original.SenderId} AND dst."AccountId"=src."AccountId" AND dst."ThreadId"=src."ThreadId"
                  AND dst."SenderId"=src."SenderId" AND dst."RouteFingerprint"=src."RouteFingerprint");
            """,ct);
    }

    internal static async Task AddBoundMetadataAsync(VolleyDraftDbContext db,NpcDotJob job,
        Dictionary<string,object> metadata,CancellationToken ct)
    {
        var rows=await db.Database.SqlQuery<ProposalRow>($"""
            SELECT p."Id",p."JobId",p."Kind",p."SessionId",p."PlanJson",p."ExpiresAt",p."Status",p."PromptMessageId",p."ConfirmJobId",p."ResultJson"
            FROM "NpcDraftProposals" p JOIN "NpcDotJobs" j ON j."Id"=p."JobId"
            WHERE p."ConfirmJobId"={job.Id} AND j."AccountId"={job.AccountId} AND j."ThreadId"={job.ThreadId}
              AND j."SenderId"={job.SenderId} AND j."RouteFingerprint"={job.RouteFingerprint} LIMIT 2
            """).ToListAsync(ct);
        if(rows.Count!=1)return;
        var row=rows[0];
        metadata["draft_proposal_id"]=row.Id;
        metadata["draft_proposal_kind"]=row.Kind;
        metadata["draft_proposal_status"]=row.Status=="pending"&&row.ExpiresAt>Now?"confirmed":row.Status=="pending"?"expired":row.Status;
    }

    internal static bool TryId(JsonElement args,out string id)
    {
        id="";
        if(args.ValueKind!=JsonValueKind.Object||args.EnumerateObject().Any(p=>p.Name!="proposal_id")||
            !args.TryGetProperty("proposal_id",out var value)||value.ValueKind!=JsonValueKind.String)return false;
        id=value.GetString()??"";
        return Regex.IsMatch(id,@"^[a-f0-9]{64}$");
    }
}
