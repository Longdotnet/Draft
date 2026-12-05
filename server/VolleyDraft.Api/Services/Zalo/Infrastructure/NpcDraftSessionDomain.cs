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
                !(action == "sync_session_poll" && p.Name is "poll_id" or "option_ids")) ||
            !TryString(args, "session_id", out var sessionId))
            return new("invalid");
        var session = await Sessions.SingleOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session is null) return new("rejected", Reason: "session_not_verified_in_group");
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
        var before = await history.CaptureAsync(session.Id, ct);
        // Reuse the same import, session lease, roster removal and shared-slot cleanup as command 8.
        // Explicit sources must match current group poll and existing link; no fallback to another poll.
        var synced = await integration.SyncLatestPollAsync(session.AdminUserId, session.Id,
            expectedPollId: pollId, expectedOptionIds: optionIds,
            authorizeBeforeImport: async () => {
                var fresh = await Sessions.SingleOrDefaultAsync(s => s.Id == session.Id, ct);
                return fresh is not null && await CanOperateAsync(fresh) && await LiveAsync(deadline, ct);
            });
        if (!synced.IsSuccess || synced.Value is null) return new("rejected", Reason: synced.Error);
        var name = await db.ZaloGroupMessages.AsNoTracking().Where(m => m.ZaloConnectionId == session.ZaloConnectionId &&
            m.GroupId == job.ThreadId && m.MessageId == job.MessageId && m.SenderId == job.SenderId)
            .Select(m => m.SenderName).FirstOrDefaultAsync(ct) ?? "Zalo operator";
        var audit = await history.RecordAsync(session.Id, job.SenderId, name, "SyncPoll",
            $"Đồng bộ poll lên danh sách {session.Name}", before, ct);
        await waitlists.ProcessVacanciesAsync(session.Id, ct, allowAiRewrite: false);
        var readiness = await new ZaloDraftReadinessService(db).BuildAsync(session.Id, cancellationToken: ct);
        return new("ok", NpcDotRouting.Hash(action, job.Id), Data: JsonSerializer.SerializeToElement(new {
            applied = true, session_id = session.Id, poll_id = pollId, option_ids = optionIds,
            present_players = readiness?.PresentPlayerCount, effective_slots = readiness?.EffectiveSlotCount,
            missing_profiles = readiness?.MissingProfileNames, audit_id = audit?.Id, message = synced.Value.Message
        }));
    }

    private static bool TryString(JsonElement args, string key, out string value)
    {
        value = args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        return !string.IsNullOrWhiteSpace(value) && value.Length <= 100;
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
