using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

// Reuse existing activity analytics, including coverage and the legacy command 12 ranking.
// A tool request is not authorization to read another person's group data.
internal sealed class NpcMemberActivityDomain(VolleyDraftDbContext db, NpcDotJob job,
    IConfiguration config, ZaloIntegrationService? integration)
{
    internal async Task<NpcGroupActionResult> ExecuteAsync(string action, JsonElement args, CancellationToken ct)
    {
        if (args.ValueKind != JsonValueKind.Object ||
            args.EnumerateObject().Any(p => action == "get_activity_sync_status" ||
                (action == "get_my_activity" ? p.Name != "days" :
                    p.Name is not ("days" or "filter" or "page" or "page_size"))))
            return new("invalid");
        var sessions = await db.MatchSessions.AsNoTracking().Where(s => s.BotEnabled && s.ZaloGroupId == job.ThreadId &&
            s.ZaloConnection != null && s.ZaloConnection.AccountZaloId == job.AccountId &&
            s.ZaloConnection.Status == ZaloConnectionStatus.Connected).ToListAsync(ct);
        var connections = sessions.Select(s => s.ZaloConnectionId).Distinct().ToArray();
        if (connections.Length != 1 || connections[0] is not { Length: > 0 } connectionId)
            return new("rejected", Reason: "group_connection_not_unique");
        var actor = ZaloBotService.NormalizeId(job.SenderId);
        if (actor.Length == 0) return new("forbidden");
        if (action != "get_my_activity")
        {
            var permitted = sessions.Any(s => ZaloBotService.ParseOperatorIds(s.BotOperatorZaloUserIdsJson).Contains(actor));
            if (!permitted && integration is not null)
            {
                var session = sessions.OrderBy(s => s.Id).First();
                var role = await integration.GetGroupRoleAuthorizationAsync(session.AdminUserId, session.Id, job.SenderId);
                permitted = role.IsSuccess && role.Value?.CanOperateBot == true;
            }
            if (!permitted) return new("forbidden", Reason: "activity_operator_required");
        }
        var sync = await db.ZaloActivityBackfillJobs.AsNoTracking().SingleOrDefaultAsync(
            j => j.ZaloConnectionId == connectionId && j.GroupId == job.ThreadId, ct);
        var syncInfo = new {
            status = sync?.Status.ToString() ?? "not_started", stage = sync?.Stage.ToString(),
            processed = sync?.ProcessedCount, discovered = sync?.DiscoveredTotal,
            completed_at = sync?.BackfillCompletedAt, oldest_poll_at = sync?.OldestRetrievablePollAt,
            oldest_message_at = sync?.OldestRetrievableMessageAt,
            history_capability = sync?.MessageHistoryCapability.ToString()
        };
        if (action == "get_activity_sync_status") return new("ok", Data: JsonSerializer.SerializeToElement(syncInfo));
        if (!ReadInt(args, "days", 1, 730, out var days)) return new("invalid");
        var filter = ZaloMemberActivityFilter.All;
        var page = 1;
        var size = 5000;
        if (action == "list_member_activity")
        {
            if (!ReadInt(args, "page", 1, 50, out page) || !ReadInt(args, "page_size", 1, 30, out size) ||
                !args.TryGetProperty("filter", out var f) || f.ValueKind != JsonValueKind.String)
                return new("invalid");
            filter = f.GetString() switch {
                "least_active" => ZaloMemberActivityFilter.AtRisk,
                "no_vote" => ZaloMemberActivityFilter.NoVote,
                "no_message" => ZaloMemberActivityFilter.NoMessage,
                "all" => ZaloMemberActivityFilter.All,
                _ => (ZaloMemberActivityFilter)(-1)
            };
            if ((int)filter < 0) return new("invalid");
        }
        else if (action != "get_my_activity") return new("invalid");
        if (sync?.Status is not (ZaloActivityBackfillStatus.Completed or ZaloActivityBackfillStatus.CompletedWithLimitations))
            return new("unavailable", Reason: "activity_sync_not_ready", Data: JsonSerializer.SerializeToElement(syncInfo));
        var now = DateTimeOffset.UtcNow;
        var period = new ZaloActivityPeriod(now.AddDays(-days), now, $"{days} ngày gần đây");
        var service = new ZaloMemberActivityService(db, config, NullLogger<ZaloMemberActivityService>.Instance);
        var result = await service.QueryGroupAsync(connectionId, job.ThreadId, period, filter, page, size, ct, job.MessageId);
        var items = action == "get_my_activity" ? result.Items.Where(i => ZaloBotService.NormalizeId(i.ZaloUserId) == actor).ToArray() : result.Items.ToArray();
        if (action == "get_my_activity" && items.Length != 1) return new("unavailable", Reason: "member_activity_not_verified");
        // Never send raw UIDs, private snapshots or inferred vote timestamps to the model.
        return new("ok", Data: JsonSerializer.SerializeToElement(new {
            period_start = result.PeriodStart, period_end = result.PeriodEnd,
            page = result.Page, page_size = action == "get_my_activity" ? 1 : result.PageSize,
            total_items = action == "get_my_activity" ? 1 : result.TotalItems,
            total_pages = action == "get_my_activity" ? 1 : result.TotalPages,
            coverage = result.Coverage,
            items = items.Select(i => new {
                name = i.DisplayName, is_self = ZaloBotService.NormalizeId(i.ZaloUserId) == actor,
                status = i.EngagementStatus.ToString(), confidence = i.DataConfidence,
                eligible_polls = i.EligiblePollCount, voted_polls = i.VotedPollCount,
                missed_polls = i.ConsecutiveEligiblePollsMissed, vote_rate = i.VoteParticipationRate,
                last_poll_question = i.LastVotedPollQuestion, last_poll_created_at = i.LastVotedPollCreatedAt,
                vote_first_observed_at = i.LastVotedPollFirstObservedAt,
                message_count = i.MessageCount, last_message_at = i.LastMessageAt,
                active_message_days = i.ActiveMessageDays, last_activity_at = i.LastActivityAt,
                activity_source = i.LastActivitySource, trend = i.Trend
            })
        }));
    }

    private static bool ReadInt(JsonElement args, string key, int min, int max, out int number)
    {
        number = 0;
        return args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number &&
            v.TryGetInt32(out number) && number >= min && number <= max;
    }
}
