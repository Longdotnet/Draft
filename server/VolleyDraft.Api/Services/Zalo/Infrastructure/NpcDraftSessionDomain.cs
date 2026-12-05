using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

// Menu parity: use actual session and linked poll data, not inferred identities.
internal sealed class NpcDraftSessionDomain(VolleyDraftDbContext db, NpcDotJob job,
    IConfiguration config, ZaloIntegrationService? integration, ZaloBotActionHistoryService? history,
    SessionWaitlistService? waitlists)
{
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private IQueryable<MatchSession> Sessions => db.MatchSessions.AsNoTracking().Where(s =>
        s.ZaloGroupId == job.ThreadId && s.BotEnabled && s.ZaloConnection != null &&
        s.ZaloConnection.AccountZaloId == job.AccountId &&
        s.ZaloConnection.Status == ZaloConnectionStatus.Connected && s.Status != SessionStatus.Cancelled);

    internal async Task<NpcGroupActionResult> ExecuteAsync(string action, JsonElement args, long deadline, CancellationToken ct)
    {
        if (args.ValueKind != JsonValueKind.Object) return new("invalid");
        if (action == "list_upcoming_sessions")
        {
            if (args.EnumerateObject().Any(p => p.Name != "days") ||
                !args.TryGetProperty("days", out var d) || d.ValueKind != JsonValueKind.Number ||
                !d.TryGetInt32(out var days) || days is < 1 or > 30) return new("invalid");
            var now = DateTimeOffset.UtcNow;
            var until = now.AddDays(days);
            var query = Sessions.Where(s => s.StartTime != null);
            // SQLite test databases do not support DateTimeOffset comparisons.
            if (!db.Database.IsSqlite()) query = query.Where(s => s.StartTime >= now && s.StartTime < until);
            var rows = await query.Select(s => new { s.Id, s.Name, s.StartTime, s.Status, s.Location }).ToListAsync(ct);
            var selected = rows.Where(s => s.StartTime >= now && s.StartTime < until)
                .OrderBy(s => s.StartTime).ThenBy(s => s.Id).Take(31).ToArray();
            return new("ok", Data: JsonSerializer.SerializeToElement(new {
                from = now.ToOffset(TimeSpan.FromHours(7)), until = until.ToOffset(TimeSpan.FromHours(7)),
                complete = selected.Length <= 30, sessions = selected.Take(30).Select(s => new {
                    session_id = s.Id, name = s.Name, start_time = s.StartTime!.Value.ToOffset(TimeSpan.FromHours(7)),
                    status = s.Status.ToString(), location = s.Location
                })
            }));
        }
        if (args.EnumerateObject().Any(p => p.Name != "session_id" &&
                !(action == "sync_session_poll" && p.Name is "poll_id" or "option_ids") &&
                !(action == "get_action_history" && p.Name == "limit") &&
                !(action == "manage_my_waitlist" && p.Name == "operation") &&
                !(action == "update_player_profile" && p.Name is "player_id" or "gender" or "role" or "level")) ||
            !TryString(args, "session_id", out var sessionId))
            return new("invalid");
        var session = await Sessions.SingleOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session is null) return new("rejected", Reason: "session_not_verified_in_group");
        if (action == "get_waitlist")
        {
            if (waitlists is null) return new("unavailable", Reason:"waitlist_service_unavailable");
            var entries = await waitlists.LoadResponsesAsync(session.Id, ct);
            var actor = ZaloBotService.NormalizeId(job.SenderId);
            return new("ok", Data: JsonSerializer.SerializeToElement(new {
                session_id = session.Id, name = session.Name, count = entries.Count,
                entries = entries.Select(e => new { entry_id = e.Id, name = e.DisplayName,
                    is_self = ZaloBotService.NormalizeId(e.ZaloUserId) == actor, status = e.Status.ToString(),
                    position = e.Position, invite_expires_at = e.InviteExpiresAt })
            }));
        }
        if (action == "get_shared_slots")
        {
            var slots = await new SessionDraftService(db).GetSharedSlotsAsync(session.AdminUserId, session.Id);
            if (!slots.IsSuccess || slots.Value is null) return new("rejected", Reason:slots.Error);
            return new("ok", Data:JsonSerializer.SerializeToElement(new {
                session_id = session.Id, slots = slots.Value.Select(s => new { slot_id = s.Id, name = s.DisplayName,
                    player_ids = s.SessionPlayerIds, player_names = s.PlayerNames, role = s.Role.ToString(), score = s.AverageScore })
            }));
        }
        if (action == "get_action_history")
        {
            if (!args.TryGetProperty("limit", out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out var limit) ||
                limit is < 1 or > 30) return new("invalid");
            if (!await CanOperateAsync(session)) return new("forbidden", Reason:"draft_operator_required");
            if (history is null) return new("unavailable", Reason:"domain_audit_unavailable");
            var result = await history.GetHistoryAsync(session.AdminUserId,session.Id,limit,ct);
            if (!result.IsSuccess || result.Value is null) return new("rejected", Reason:result.Error);
            return new("ok", Data:JsonSerializer.SerializeToElement(new {
                session_id=session.Id, actions=result.Value.Select(a=>new { action_id=a.Id, actor_name=a.ActorName,
                    type=a.ActionType, summary=a.Summary, created_at=a.CreatedAt, undoable=a.IsUndoable, undone_at=a.UndoneAt })
            }));
        }
        if (action == "manage_my_waitlist")
        {
            if (waitlists is null) return new("unavailable",Reason:"waitlist_service_unavailable");
            if (!TryString(args,"operation",out var operation) || operation is not ("join" or "leave" or "accept" or "decline"))
                return new("invalid");
            var actor = ZaloBotService.NormalizeId(job.SenderId);
            if (actor.Length == 0 || !await LiveAsync(deadline,ct)) return new("forbidden");
            if (session.Status == SessionStatus.Drafting || session.StartTime <= DateTimeOffset.UtcNow)
                return new("rejected",Reason:"session_not_open_for_waitlist");
            var name = await db.ZaloGroupMessages.AsNoTracking().Where(m => m.ZaloConnectionId == session.ZaloConnectionId &&
                m.GroupId == job.ThreadId && m.MessageId == job.MessageId && m.SenderId == job.SenderId)
                .Select(m => m.SenderName).FirstOrDefaultAsync(ct);
            if (string.IsNullOrWhiteSpace(name))
                name = await db.ZaloGroupMembers.AsNoTracking().Where(m=>m.ZaloConnectionId==session.ZaloConnectionId &&
                    m.GroupId==job.ThreadId && m.ZaloUserId==actor && m.IsCurrentMember).Select(m=>m.DisplayName).SingleOrDefaultAsync(ct);
            if (string.IsNullOrWhiteSpace(name)) return new("rejected",Reason:"actor_name_not_verified");
            if (operation is "accept" or "decline")
            {
                var invite = await db.SessionWaitlistEntries.AsNoTracking().SingleOrDefaultAsync(
                    e=>e.SessionId==session.Id && e.ZaloUserId==actor,ct);
                if (invite?.Status != SessionWaitlistStatus.Invited || invite.InviteExpiresAt is null ||
                    invite.InviteExpiresAt <= DateTimeOffset.UtcNow)
                    return new("rejected",Reason:"no_active_waitlist_invite");
            }
            if (!await LiveAsync(deadline,ct)) return new("forbidden");
            // Never let the model register or accept on behalf of someone else.
            // Existing waitlist engine owns queue order and invitation capacity.
            var result = operation switch {
                "join" => await waitlists.JoinAsync(session.Id,actor,name,actor,name,ct,allowAiRewrite:false),
                "leave" => await waitlists.LeaveAsync(session.Id,actor,actor,name,ct,allowAiRewrite:false),
                "accept" => await waitlists.AcceptAsync(session.Id,actor,name,ct,allowAiRewrite:false),
                _ => await waitlists.DeclineAsync(session.Id,actor,name,ct,allowAiRewrite:false)
            };
            if (!result.IsSuccess || result.Value is null) return new("rejected",Reason:result.Error);
            var actual = await db.SessionWaitlistEntries.AsNoTracking().SingleOrDefaultAsync(
                e=>e.SessionId==session.Id && e.ZaloUserId==actor,ct);
            if (actual is null || actual.Id!=result.Value.Entry.Id || actual.Status!=result.Value.Entry.Status)
                return new("uncertain",Reason:"waitlist_save_unverified");
            if (operation == "accept" && (actual.Status != SessionWaitlistStatus.Accepted ||
                !await db.SessionPlayers.AsNoTracking().AnyAsync(p=>p.Id==actual.SessionPlayerId && p.SessionId==session.Id &&
                    p.IsPresent && p.PlayerProfile!=null && p.PlayerProfile.ZaloUserId==actor,ct)))
                return new("uncertain",Reason:"accepted_roster_unverified");
            return new("ok",NpcDotRouting.Hash(action,job.Id),Data:JsonSerializer.SerializeToElement(new {
                applied=true, session_id=session.Id, entry_id=actual.Id, status=actual.Status.ToString(),
                name=actual.DisplayName, position=result.Value.Entry.Position, invite_expires_at=actual.InviteExpiresAt,
                // Stored invitation state is not proof of Zalo message delivery.
                invitation_delivery_verified=false
            }));
        }
        if (action == "update_player_profile")
        {
            if (history is null) return new("unavailable",Reason:"domain_audit_unavailable");
            if (!TryString(args,"player_id",out var playerId) ||
                !ReadEnum<PlayerGender>(args,"gender",out var gender) ||
                gender == PlayerGender.Unknown ||
                !ReadEnum<PlayerRole>(args,"role",out var role) ||
                !ReadEnum<PlayerLevel>(args,"level",out var level) ||
                (gender is null && role is null && level is null))
                return new("invalid");
            if (!await CanOperateAsync(session) || !await LiveAsync(deadline,ct))
                return new("forbidden",Reason:"draft_operator_required");
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var fresh = await Sessions.SingleOrDefaultAsync(s=>s.Id==session.Id,ct);
            if (fresh is null || fresh.Status == SessionStatus.Drafting || !await CanOperateAsync(fresh) || !await LiveAsync(deadline,ct))
                return new("rejected",Reason:"session_not_authorized_or_drafting");
            var player = await db.SessionPlayers.AsNoTracking().SingleOrDefaultAsync(p=>p.Id==playerId && p.SessionId==session.Id && p.IsPresent,ct);
            if (player is null) return new("rejected",Reason:"player_not_verified_in_session");
            var now=DateTimeOffset.UtcNow;
            if (fresh.BotActionLeaseUntil>=now) return new("rejected",Reason:"session_busy");
            var lease="npc-domain:"+job.Id;
            if(await db.MatchSessions.Where(s=>s.Id==fresh.Id && s.BotActionLeaseToken==fresh.BotActionLeaseToken)
                .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.BotActionLeaseToken,lease).SetProperty(x=>x.BotActionLeaseName,"UpdatePlayerProfile")
                    .SetProperty(x=>x.BotActionLeaseUntil,now.AddMinutes(2)),ct)!=1)return new("rejected",Reason:"session_busy");
            var before = await history.CaptureAsync(session.Id,ct);
            var updated = await new SessionDraftService(db).UpdatePlayerProfileFromBotAsync(fresh.AdminUserId,session.Id,
                player.DisplayName,gender,role,level,sessionPlayerId:player.Id);
            if (!updated.IsSuccess || updated.Value is null) return new("rejected",Reason:updated.Error);
            var saved = await db.SessionPlayers.AsNoTracking().SingleAsync(p=>p.Id==player.Id && p.SessionId==session.Id,ct);
            if ((gender is not null && saved.Gender!=gender) || (role is not null && saved.Role!=role) ||
                (level is not null && saved.Level!=level)) return new("uncertain",Reason:"profile_save_unverified");
            var name = await db.ZaloGroupMessages.AsNoTracking().Where(m=>m.ZaloConnectionId==fresh.ZaloConnectionId &&
                m.GroupId==job.ThreadId && m.MessageId==job.MessageId && m.SenderId==job.SenderId)
                .Select(m=>m.SenderName).FirstOrDefaultAsync(ct) ?? "Zalo operator";
            var audit = await history.RecordAsync(session.Id,job.SenderId,name,"UpdatePlayerProfile",
                $"Cập nhật hồ sơ {saved.DisplayName} trong {fresh.Name}",before,ct);
            if(await db.MatchSessions.Where(s=>s.Id==fresh.Id && s.BotActionLeaseToken==lease)
                .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.BotActionLeaseToken,(string?)null).SetProperty(x=>x.BotActionLeaseName,(string?)null)
                    .SetProperty(x=>x.BotActionLeaseUntil,(DateTimeOffset?)null),ct)!=1)return new("uncertain",Reason:"session_lease_lost");
            await tx.CommitAsync(ct);
            return new("ok",NpcDotRouting.Hash(action,job.Id),Data:JsonSerializer.SerializeToElement(new {
                applied=true, player_id=saved.Id, name=saved.DisplayName, gender=saved.Gender.ToString(),
                role=saved.Role.ToString(), level=saved.Level.ToString(), score=saved.Score, audit_id=audit?.Id
            }));
        }
        if (action == "get_session_details")
        {
            var imports = await db.PollImports.AsNoTracking().Where(p => p.SessionId == session.Id &&
                p.ZaloGroupId == job.ThreadId).ToListAsync(ct);
            var linked = imports.OrderByDescending(p => p.ImportedAt).FirstOrDefault();
            var options = linked is null ? Array.Empty<string>() :
                JsonSerializer.Deserialize<string[]>(linked.SelectedOptionIdsJson) ?? [];
            return new("ok", Data: JsonSerializer.SerializeToElement(new {
                session_id = session.Id, name = session.Name, status = session.Status.ToString(),
                start_time = session.StartTime?.ToOffset(TimeSpan.FromHours(7)), location = session.Location,
                parking_instructions = session.ParkingInstructions, location_image_url = session.LocationImageUrl,
                capacity = session.TeamCount * session.TeamSize, team_count = session.TeamCount, team_size = session.TeamSize,
                linked_poll = linked is null ? null : new {
                    poll_id = linked.PollId, question = linked.PollQuestion, option_ids = options,
                    imported_at = linked.ImportedAt.ToOffset(TimeSpan.FromHours(7))
                }
            }));
        }
        if (action == "get_payment_qr")
        {
            return new("ok", Data: JsonSerializer.SerializeToElement(new {
                session_id = session.Id, name = session.Name,
                configured = !string.IsNullOrWhiteSpace(session.PaymentQrImageUrl),
                image_url = session.PaymentQrImageUrl, instructions = session.PaymentInstructions
            }));
        }
        if (action == "get_incomplete_profiles")
        {
            var result = await new SessionDraftService(db).GetIncompletePlayerProfilesAsync(session.AdminUserId, session.Id);
            if (!result.IsSuccess || result.Value is null) return new("rejected", Reason: result.Error);
            return new("ok", Data: JsonSerializer.SerializeToElement(new {
                session_id = session.Id, name = session.Name, players = result.Value.Select(p => new {
                    player_id = p.SessionPlayerId, name = p.DisplayName, missing_gender = p.MissingGender,
                    missing_role = p.MissingRole, missing_level = p.MissingLevel
                })
            }));
        }
        if (action != "sync_session_poll") return new("invalid");
        if (!TryString(args, "poll_id", out var pollId) ||
            !args.TryGetProperty("option_ids", out var optionValue) || optionValue.ValueKind != JsonValueKind.Array ||
            optionValue.GetArrayLength() is < 1 or > 30 ||
            optionValue.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.String ||
                v.GetString() is not { Length: > 0 and <= 100 })) return new("invalid");
        var optionIds = optionValue.EnumerateArray().Select(v => v.GetString()!).ToArray();
        if (optionIds.Distinct(StringComparer.Ordinal).Count() != optionIds.Length) return new("invalid");
        if (integration is null || history is null || waitlists is null)
            return new("unavailable", Reason: "sync_services_unavailable");
        if (!await CanOperateAsync(session) || !await LiveAsync(deadline, ct))
            return new("forbidden", Reason: "draft_operator_required");
        if (session.Status is SessionStatus.Drafting or SessionStatus.Finished)
            return new("rejected", Reason: "draft_already_started");
        var syncBefore = await history.CaptureAsync(session.Id, ct);
        // Reuse the same import, session lease, roster removal and shared-slot cleanup as command 8.
        // Explicit sources must match current group poll and existing link; no fallback to another poll.
        var synced = await integration.SyncLatestPollAsync(session.AdminUserId, session.Id,
            expectedPollId: pollId, expectedOptionIds: optionIds,
            authorizeBeforeImport: async () => {
                var fresh = await Sessions.SingleOrDefaultAsync(s => s.Id == session.Id, ct);
                return fresh is not null && await CanOperateAsync(fresh) && await LiveAsync(deadline, ct);
            });
        if (!synced.IsSuccess || synced.Value is null) return new("rejected", Reason: synced.Error);
        var syncActorName = await db.ZaloGroupMessages.AsNoTracking().Where(m => m.ZaloConnectionId == session.ZaloConnectionId &&
            m.GroupId == job.ThreadId && m.MessageId == job.MessageId && m.SenderId == job.SenderId)
            .Select(m => m.SenderName).FirstOrDefaultAsync(ct) ?? "Zalo operator";
        var syncAudit = await history.RecordAsync(session.Id, job.SenderId, syncActorName, "SyncPoll",
            $"Đồng bộ poll lên danh sách {session.Name}", syncBefore, ct);
        await waitlists.ProcessVacanciesAsync(session.Id, ct, allowAiRewrite: false);
        var readiness = await new ZaloDraftReadinessService(db).BuildAsync(session.Id, cancellationToken: ct);
        return new("ok", NpcDotRouting.Hash(action, job.Id), Data: JsonSerializer.SerializeToElement(new {
            applied = true, session_id = session.Id, poll_id = pollId, option_ids = optionIds,
            present_players = readiness?.PresentPlayerCount, effective_slots = readiness?.EffectiveSlotCount,
            missing_profiles = readiness?.MissingProfileNames, audit_id = syncAudit?.Id, message = synced.Value.Message
        }));
    }

    private static bool TryString(JsonElement args, string key, out string value)
    {
        value = args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        return !string.IsNullOrWhiteSpace(value) && value.Length <= 100;
    }
    private static bool ReadEnum<T>(JsonElement args,string key,out T? result) where T:struct,Enum
    {
        result=null;
        if(!args.TryGetProperty(key,out var v))return true;
        if(v.ValueKind!=JsonValueKind.String || !Enum.GetNames<T>().Contains(v.GetString(),StringComparer.OrdinalIgnoreCase)
            || !Enum.TryParse<T>(v.GetString(),true,out var parsed))return false;
        result=parsed;return true;
    }
    private async Task<bool> CanOperateAsync(MatchSession session)
    {
        var actor = ZaloBotService.NormalizeId(job.SenderId);
        if (actor.Length == 0) return false;
        if (ZaloBotService.ParseOperatorIds(session.BotOperatorZaloUserIdsJson).Contains(actor)) return true;
        var role = integration is null ? null : await integration.GetGroupRoleAuthorizationAsync(session.AdminUserId, session.Id, job.SenderId);
        return role?.IsSuccess == true && role.Value?.CanOperateBot == true;
    }
    private async Task<bool> LiveAsync(long deadline, CancellationToken ct)
    {
        if (deadline <= Now) return false;
        var access = await new NpcDotAccess(db, config).ResolveAsync(new(job.Scope, job.AccountId, job.ThreadId, job.SenderId, job.MessageId, ""), ct);
        return access?.Route.Channel == "npc-group" && access.Fingerprint == job.RouteFingerprint &&
            await db.NpcDotJobs.AsNoTracking().AnyAsync(j => j.Id == job.Id && j.Status == "waiting" && j.ExpiresAt > Now, ct);
    }
}
