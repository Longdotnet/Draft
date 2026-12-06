using System.Text.Json;
using System.Text.RegularExpressions;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

public sealed record NpcGroupActionRequest(string? RequestId, string? Action, JsonElement Args);
public sealed record NpcGroupActionResult(string Status, string? ReceiptId = null, string? Reason = null, JsonElement? Data = null);

// All destinations, authority and original message identity come from a live durable job.
// Never forward a model-selected account/group/actor. Each mutation type has one
// durable receipt per request; distinct types can be composed without replaying a mutation.
public sealed class NpcGroupAction(
    VolleyDraftDbContext db, IConfiguration config, NpcDotSchema schema, ZaloBridgeClient zalo,
    ILogger<NpcGroupAction> logger,NpcDotSchedule? schedules=null,ZaloIntegrationService? integration=null,
    ZaloBotActionHistoryService? history=null,ZaloTeamCardService? cards=null,SessionWaitlistService? waitlists=null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> HistoryQueries = ["group_history_search","group_history_coverage","group_history_thread"];
    private static readonly HashSet<string> ActivityReads = ["list_member_activity","get_my_activity","get_activity_sync_status"];
    private static readonly HashSet<string> SessionReads = ["get_session_details","list_upcoming_sessions","get_payment_qr","get_incomplete_profiles","get_waitlist","get_shared_slots","get_action_history"];
    private static readonly HashSet<string> DomainReads = ["get_session_roster","preview_team_relationship","get_draft_proposal","get_draft_readiness","get_draft_result","get_settlement","get_captains",..SessionReads,..ActivityReads];
    private static readonly HashSet<string> DomainWrites = ["prepare_team_relationship","commit_team_relationship","prepare_auto_draft","commit_auto_draft","publish_draft_card","create_settlement","publish_settlement_card","sync_session_poll","prepare_settlement_payment","commit_settlement_payment","prepare_manual_captains","commit_manual_captains","manage_my_waitlist","update_player_profile","prepare_share_slot","commit_share_slot"];
    private static readonly HashSet<string> ReadActions = ["list_polls", "read_poll", "list_reminders", "group_history","list_schedules","resolve_group_members","list_group_sessions","resolve_mention_targets",..HistoryQueries,..DomainReads];
    private static readonly HashSet<string> Mutations = ["react", "vote_poll", "create_reminder", "send_file", "send_video", "send_voice","create_schedule","cancel_schedule","manage_schedule","send_conditional_mentions",..DomainWrites];
    private static readonly HashSet<string> AdminActions = ["vote_poll", "create_reminder", "group_history","create_schedule","list_schedules","cancel_schedule","manage_schedule",..HistoryQueries];
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public sealed record Receipt(string PayloadHash, string Status, string? ResultJson);

    public async Task<NpcGroupActionResult> ExecuteAsync(NpcGroupActionRequest request, CancellationToken ct)
    {
        if (!NpcDotRouting.Enabled(config) || !NpcDotRouting.GroupOnly(config) ||
            !config.GetValue("NpcDot:ActionsEnabled", true)) return new("unavailable");
        var action = request.Action ?? "";
        var elapsed=Stopwatch.StartNew();
        if (!Regex.IsMatch(request.RequestId ?? "", @"^req_[a-f0-9]{32}$") ||
            !(ReadActions.Contains(action) || Mutations.Contains(action)) ||
            request.Args.ValueKind != JsonValueKind.Object ||
            request.Args.GetRawText().Length > (action == "send_video" ? 14_300_000 : 1_100_000))
            return new("invalid");
        await schema.EnsureAsync(db, ct);
        var job = await db.NpcDotJobs.AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == request.RequestId, ct);
        var deadline = Math.Clamp(config.GetValue("NpcDot:GroupDeadlineSeconds", 180), 30, 1800);
        if (job is null || job.Scope != "group" || job.Status != "waiting" ||
            Math.Min(job.ExpiresAt, job.CreatedAt + deadline) <= Now) return new("inactive");
        if(job.MessageId.StartsWith("schedule:",StringComparison.Ordinal)&&(Mutations.Contains(action)||DomainReads.Contains(action)||action is "resolve_group_members" or "resolve_mention_targets" or "list_group_sessions"))return new("forbidden");
        var incoming = new NpcDotEvent(job.Scope, job.AccountId, job.ThreadId, job.SenderId, job.MessageId, "");
        async Task<NpcDotAccess.RouteAccess?> AuthorizedAsync()
        {
            var access = await new NpcDotAccess(db, config).ResolveAsync(incoming, ct);
            if (access is null || access.Route.Channel != "npc-group" || access.Fingerprint != job.RouteFingerprint ||
                AdminActions.Contains(action) && access.Role is not ("admin" or "super_admin") ||
                !await db.ZaloConnections.AsNoTracking().AnyAsync(x => x.AccountZaloId == job.AccountId && x.Status == ZaloConnectionStatus.Connected, ct))
                return null;
            return access;
        }
        var access = await AuthorizedAsync();
        if (access is null) return new("forbidden");

        var roster = new NpcMentionRoster(db, job);
        async Task<NpcGroupActionResult> ForwardAsync(JsonElement args, bool allowAdmin)
        {
            if (action is "resolve_mention_targets" or "send_conditional_mentions")
            {
                var resolved = await roster.ResolveAsync(args, ct);
                if (resolved.Error is not null) return new("rejected", Reason: resolved.Error);
                args = resolved.Args;
            }
            return await zalo.ExecuteNpcGroupActionAsync(job.AccountId, job.ThreadId, job.SenderId, job.MessageId,
                action, args, allowAdmin, Math.Min(job.ExpiresAt, job.CreatedAt+deadline), ct);
        }

        if (ReadActions.Contains(action))
        {
            try
            {
                if (HistoryQueries.Contains(action))
                {
                    if(!config.GetValue("NpcDot:HistoryQueryEnabled",false)||
                       !(config["NpcDot:HistoryGroupIds"]??"").Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)
                           .Contains(job.ThreadId,StringComparer.Ordinal))return new("unavailable",Reason:"history_query_disabled");
                    var membership=await zalo.ExecuteNpcGroupActionAsync(job.AccountId,job.ThreadId,job.SenderId,job.MessageId,
                        "verify_membership",JsonSerializer.SerializeToElement(new{}),true,Math.Min(job.ExpiresAt,job.CreatedAt+deadline),ct);
                    if(membership.Status!="ok")return new("forbidden",Reason:"history_membership_unverified");
                    var readResult=await new NpcGroupHistoryQuery(db,job,access.Route.ApiKey,
                        config.GetValue("NpcDot:HistoryAllowPreJoin",false)).ExecuteAsync(action,request.Args,ct);
                    if(await AuthorizedAsync() is null||Math.Min(job.ExpiresAt,job.CreatedAt+deadline)<=Now||
                        !await db.NpcDotJobs.AsNoTracking().AnyAsync(x=>x.Id==job.Id&&x.Status=="waiting",ct))
                        return new("forbidden",Reason:"history_request_no_longer_authorized");
                    logger.LogInformation("NPC history read action={Action} status={Status} reason={Reason}",action,readResult.Status,readResult.Reason);
                    return readResult;
                }
                if (action == "group_history")
                {
                    var history=await zalo.ExecuteNpcGroupActionAsync(job.AccountId,job.ThreadId,job.SenderId,job.MessageId,
                        action,request.Args,true,Math.Min(job.ExpiresAt,job.CreatedAt+deadline),ct);
                    return history.Reason=="history_unavailable"?await ReadHistoryAsync(job,request.Args,ct):history;
                }
                if(action=="list_schedules")return schedules is null?new("unavailable"):await schedules.ExecuteAsync(job,action,request.Args,access.Role=="super_admin",ct);
                if(action=="list_group_sessions" || DomainReads.Contains(action))
                {
                    logger.LogInformation("NPC domain read request={RequestId} action={Action} stage=started",job.RequestId,action);
                    var membership=await zalo.ExecuteNpcGroupActionAsync(job.AccountId,job.ThreadId,job.SenderId,job.MessageId,
                        "verify_membership",JsonSerializer.SerializeToElement(new{}),false,Math.Min(job.ExpiresAt,job.CreatedAt+deadline),ct);
                    if(membership.Status!="ok")return new("forbidden",Reason:"membership_unverified");
                    var domainResult = action=="list_group_sessions" ? await roster.ListAsync(request.Args,ct)
                        : ActivityReads.Contains(action)
                        ? await new NpcMemberActivityDomain(db,job,config,integration).ExecuteAsync(action,request.Args,ct)
                        : SessionReads.Contains(action)
                        ? await new NpcDraftSessionDomain(db,job,config,integration,history,waitlists).ExecuteAsync(action,request.Args,Math.Min(job.ExpiresAt,job.CreatedAt+deadline),ct)
                        : action=="get_settlement"
                        ? await new NpcSettlementDomain(db,job,zalo,config,integration).ExecuteAsync(action,request.Args,Math.Min(job.ExpiresAt,job.CreatedAt+deadline),ct)
                        : action=="get_captains"
                        ? await new NpcDraftCaptainWorkflow(db,job,zalo,config,integration,history).ExecuteAsync(action,request.Args,Math.Min(job.ExpiresAt,job.CreatedAt+deadline),ct)
                        : action is "get_draft_readiness" or "get_draft_result"
                        ? await new NpcDraftAutoWorkflow(db,job,zalo,config,integration,history,cards).ExecuteAsync(action,request.Args,Math.Min(job.ExpiresAt,job.CreatedAt+deadline),ct)
                        : action=="get_draft_proposal"
                        ? await new NpcDraftDomainWorkflow(db,job,zalo,integration,history).StatusAsync(request.Args,ct)
                        : await new NpcDraftDomain(db,job,integration).ReadAsync(action,request.Args,ct);
                    if (await AuthorizedAsync() is null || Math.Min(job.ExpiresAt,job.CreatedAt+deadline)<=Now ||
                        !await db.NpcDotJobs.AsNoTracking().AnyAsync(x=>x.Id==job.Id&&x.Status=="waiting",ct))
                        return new("forbidden",Reason:"domain_request_no_longer_authorized");
                    logger.LogInformation("NPC domain read request={RequestId} action={Action} status={Status} reason={Reason} elapsed_ms={Elapsed}",
                        job.RequestId,action,domainResult.Status,domainResult.Reason,elapsed.ElapsedMilliseconds);
                    return domainResult;
                }
                return await ForwardAsync(request.Args,access.Role is "admin" or "super_admin");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) {
                logger.LogWarning("NPC native read request={RequestId} action={Action} error={ErrorType} elapsed_ms={Elapsed}",
                    job.RequestId,action,ex.GetType().Name,elapsed.ElapsedMilliseconds);
                return new("unavailable", Reason:"provider_read_unavailable");
            }
        }

        // Stable semantic hash, independent of the order of JSON object keys.
        var canonical = CanonicalJson(request.Args);
        var hash = NpcDotRouting.Hash(action, canonical);
        async Task<Receipt?> FindAsync() => await db.Database.SqlQuery<Receipt>($"""
            SELECT "PayloadHash","Status","ResultJson" FROM "NpcDotActionReceipts"
            WHERE "JobId"={job.Id} AND "Action"={action}
            """).SingleOrDefaultAsync(ct);
        NpcGroupActionResult Existing(Receipt? prior)
        {
            if (prior is null) return new("inactive");
            if (prior.PayloadHash != hash) return new("conflict");
            if (prior.Status == "executing" || prior.ResultJson is null) return new("uncertain");
            return JsonSerializer.Deserialize<NpcGroupActionResult>(prior.ResultJson, JsonOptions) ?? new("uncertain");
        }
        var existing = await FindAsync();
        if (existing is not null) return Existing(existing);
        if(await NpcConversationContext.BlockedMutationAsync(db,job.Id,action,hash,ct) is { } previous)
            return previous.Status=="uncertain" ? new("uncertain",Reason:"previous_action_outcome_unknown")
                : new("conflict",previous.ReceiptId,"previous_action_already_completed");
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "NpcDotActionReceipts" ("JobId","Action","PayloadHash","Status","ResultJson")
            SELECT {job.Id},{action},{hash},'executing',NULL
            WHERE EXISTS (SELECT 1 FROM "NpcDotJobs" WHERE "Id"={job.Id} AND "Status"='waiting'
                AND "RouteFingerprint"={job.RouteFingerprint} AND "ExpiresAt">{Now} AND "CreatedAt">{Now-deadline})
            ON CONFLICT ("JobId","Action") DO NOTHING;
            """,ct);
        if(inserted != 1) return Existing(await FindAsync());
        var result = new NpcGroupActionResult("uncertain");
        try
        {
            var latest = await AuthorizedAsync();
            if (latest is null || Math.Min(job.ExpiresAt,job.CreatedAt+deadline)<=Now ||
                !await db.NpcDotJobs.AsNoTracking().AnyAsync(x=>x.Id==job.Id&&x.Status=="waiting",ct))
                result = new("rejected",Reason:"request_no_longer_authorized");
            else
            {
                var scheduleAction=action is "create_schedule" or "cancel_schedule" or "manage_schedule";
                var domainAction=DomainWrites.Contains(action);
                if(domainAction)
                {
                    logger.LogInformation("NPC domain write request={RequestId} action={Action} stage=started",job.RequestId,action);
                    if(!config.GetValue("NpcDot:DraftDomainWritesEnabled",false))
                        result=new("unavailable",Reason:"draft_domain_writes_disabled");
                    else
                    {
                        var expires=Math.Min(job.ExpiresAt,job.CreatedAt+deadline);
                        var membership=await zalo.ExecuteNpcGroupActionAsync(job.AccountId,job.ThreadId,job.SenderId,job.MessageId,
                            "verify_membership",JsonSerializer.SerializeToElement(new{}),false,expires,ct);
                        if(membership.Status!="ok"||await AuthorizedAsync() is null||expires<=Now||
                            !await db.NpcDotJobs.AsNoTracking().AnyAsync(x=>x.Id==job.Id&&x.Status=="waiting",ct))
                            result=new("rejected",Reason:"domain_membership_or_request_unverified");
                        else
                        {
                            var workflow=new NpcDraftDomainWorkflow(db,job,zalo,integration,history);
                            result=action switch {
                                "prepare_team_relationship"=>await workflow.PrepareAsync(request.Args,expires,ct),
                                "commit_team_relationship"=>await workflow.CommitAsync(request.Args,ct),
                                "create_settlement" or "publish_settlement_card" or "prepare_settlement_payment" or "commit_settlement_payment"=>await new NpcSettlementDomain(db,job,zalo,config,integration).ExecuteAsync(action,request.Args,expires,ct),
                                "sync_session_poll" or "manage_my_waitlist" or "update_player_profile"=>await new NpcDraftSessionDomain(db,job,config,integration,history,waitlists).ExecuteAsync(action,request.Args,expires,ct),
                                "prepare_manual_captains" or "commit_manual_captains"=>await new NpcDraftCaptainWorkflow(db,job,zalo,config,integration,history).ExecuteAsync(action,request.Args,expires,ct),
                                "prepare_share_slot" or "commit_share_slot"=>await new NpcShareSlotWorkflow(db,job,zalo,config,integration,history).ExecuteAsync(action,request.Args,expires,ct),
                                _=>await new NpcDraftAutoWorkflow(db,job,zalo,config,integration,history,cards)
                                    .ExecuteAsync(action,request.Args,expires,ct)
                            };
                        }
                    }
                }
                else result=scheduleAction?(schedules is null?new("unavailable"):await schedules.ExecuteAsync(job,action,request.Args,latest.Role=="super_admin",ct)):
                    await ForwardAsync(request.Args,latest.Role is "admin" or "super_admin");
                if (result.Status == "ok" && !Regex.IsMatch(result.ReceiptId ?? "", scheduleAction||domainAction?@"^[a-f0-9]{64}$":@"^[1-9]\d{0,159}$"))
                    result = new("uncertain",Reason:"provider_receipt_missing");
                else if(domainAction&&result.Status=="forbidden")result=result with{Status="rejected"};
                else if(result.Status is not ("ok" or "rejected" or "uncertain" or "invalid" or "unavailable")) result=new("uncertain");
            }
        }
        catch (Exception ex) { logger.LogWarning("NPC action outcome unknown job={JobId} action={Action} error={ErrorType}",job.Id,action,ex.GetType().Name); }
        // An ambiguous provider outcome must survive process restart, not become a retry.
        try
        {
            using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var json = JsonSerializer.Serialize(result,JsonOptions);
            if (json.Length>16384) { result=new("uncertain");json=JsonSerializer.Serialize(result,JsonOptions); }
            if(await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "NpcDotActionReceipts" SET "Status"={result.Status}, "ResultJson"={json}
                WHERE "JobId"={job.Id} AND "Action"={action} AND "Status"='executing';
                """,persist.Token)!=1) return new("uncertain");
        }
        catch(Exception){return new("uncertain");}
        logger.LogInformation("NPC native action job={JobId} request={RequestId} action={Action} status={Status} reason={Reason} elapsed_ms={Elapsed}",
            job.Id,job.RequestId,action,result.Status,result.Reason,elapsed.ElapsedMilliseconds);
        return result;
    }

    // Only text observed in the original group and connected account. This is
    // deliberately a bounded local-history view, not a claim of complete Zalo history.
    private async Task<NpcGroupActionResult> ReadHistoryAsync(NpcDotJob job,JsonElement args,CancellationToken ct)
    {
        if(args.EnumerateObject().Any(p=>p.Name is not ("hours" or "limit")) ||
            !args.TryGetProperty("hours",out var h)||!h.TryGetInt32(out var hours)||hours is <1 or >24||
            !args.TryGetProperty("limit",out var l)||!l.TryGetInt32(out var limit)||limit is <1 or >50)
            return new("invalid");
        var connectionIds=await db.ZaloConnections.AsNoTracking().Where(x=>x.AccountZaloId==job.AccountId &&
            x.Status==ZaloConnectionStatus.Connected).Select(x=>x.Id).ToListAsync(ct);
        var since=DateTimeOffset.UtcNow.AddHours(-hours);
        var rows=await db.ZaloGroupMessages.AsNoTracking()
            .Where(x=>connectionIds.Contains(x.ZaloConnectionId)&&x.GroupId==job.ThreadId&&x.SentAt>=since&&
                !x.IsFromBot&&(x.MessageType=="chat"||x.MessageType=="chat.text"||x.MessageType=="webchat"))
            .OrderByDescending(x=>x.SentAt).ThenByDescending(x=>x.Id).Take(limit)
            .Select(x=>new{x.SenderName,x.Content,x.SentAt}).ToListAsync(ct);
        if(rows.Count==0)return new("unavailable",Reason:"history_not_observed");
        var result=new {source="observed_group_text_only",complete=false,
            messages=rows.AsEnumerable().Reverse().Select(x=>new {
                sender=Clip(x.SenderName,100),text=Clip(Regex.Replace(x.Content??"",@"https?://\S+","[link]"),1200),
                sent_at=x.SentAt}).ToArray()};
        return new("ok",Data:JsonSerializer.SerializeToElement(result,JsonOptions));
    }
    private static string Clip(string? text,int max)=>string.IsNullOrEmpty(text)?"":text.Length<=max?text:text[..max];
    private static string CanonicalJson(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "{"+string.Join(",",value.EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal)
            .Select(p=>JsonSerializer.Serialize(p.Name)+":"+CanonicalJson(p.Value)))+"}",
        JsonValueKind.Array => "["+string.Join(",",value.EnumerateArray().Select(CanonicalJson))+"]",
        _ => value.GetRawText()
    };
}
