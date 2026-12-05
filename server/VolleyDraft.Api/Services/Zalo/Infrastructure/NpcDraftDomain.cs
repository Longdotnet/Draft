using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

// Domain selections are scoped to the live provider job. No model-supplied
// account, group, actor or website owner identity is accepted.
internal sealed class NpcDraftDomain(VolleyDraftDbContext db, NpcDotJob job, ZaloIntegrationService? integration)
{
    internal sealed record Prepared(MatchSession Session, string[] RequestedIds, TeamPreferencePreview Plan, string? ActorName);
    internal sealed record Evaluation(NpcGroupActionResult Result, Prepared? Proposal = null);

    internal async Task<NpcGroupActionResult> ReadAsync(string action, JsonElement args, CancellationToken ct) =>
        (await EvaluateAsync(action,args,ct)).Result;

    internal async Task<Evaluation> EvaluateAsync(string action, JsonElement args, CancellationToken ct)
    {
        if (args.ValueKind != JsonValueKind.Object ||
            args.EnumerateObject().Any(p => action == "get_session_roster" ? p.Name != "session_id" :
                p.Name is not ("session_id" or "player_ids" or "relation" or "operation")) ||
            !TryString(args, "session_id", out var sessionId)) return new(new("invalid"));
        var session = await db.MatchSessions.AsNoTracking().SingleOrDefaultAsync(s =>
            s.Id == sessionId && s.ZaloGroupId == job.ThreadId && s.BotEnabled &&
            s.ZaloConnection != null && s.ZaloConnection.AccountZaloId == job.AccountId &&
            s.ZaloConnection.Status == ZaloConnectionStatus.Connected && s.Status != SessionStatus.Cancelled, ct);
        if (session is null) return new(new("rejected", Reason: "session_not_verified_in_group"));

        var players = await db.SessionPlayers.AsNoTracking().Where(p => p.SessionId == session.Id)
            .OrderBy(p => p.Id).Take(101).Select(p => new {
                p.Id, p.DisplayName, p.IsPresent,
                ZaloUserId = p.PlayerProfile == null ? null : p.PlayerProfile.ZaloUserId
            }).ToListAsync(ct);
        if (players.Count > 100) return new(new("unavailable", Reason: "roster_limit_exceeded"));
        var actor = ZaloBotService.NormalizeId(job.SenderId);
        var self = players.Where(p => p.IsPresent && actor.Length > 0 && ZaloBotService.NormalizeId(p.ZaloUserId) == actor).ToArray();

        if (action == "get_session_roster")
        {
            var together = await db.TeamPreferenceGroupPlayers.AsNoTracking()
                .Where(p => p.TeamPreferenceGroup.SessionId == session.Id && p.SessionPlayer.SessionId == session.Id)
                .Select(p => new { p.TeamPreferenceGroupId, p.SessionPlayerId }).ToListAsync(ct);
            var apart = await db.TeamSeparationConstraints.AsNoTracking().Where(p => p.SessionId == session.Id)
                .Select(p => new { p.FirstSessionPlayerId, p.SecondSessionPlayerId }).ToListAsync(ct);
            var ids = players.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            return new(new("ok", Data: JsonSerializer.SerializeToElement(new {
                session_id = session.Id, name = session.Name, status = session.Status.ToString(),
                start_time = session.StartTime?.ToOffset(TimeSpan.FromHours(7)),
                players = players.Select(p => new { player_id = p.Id, name = p.DisplayName,
                    present = p.IsPresent, is_self = self.Length == 1 && self[0].Id == p.Id }),
                together = together.GroupBy(p => p.TeamPreferenceGroupId)
                    .Select(g => g.Select(p => p.SessionPlayerId).OrderBy(id => id).ToArray()),
                apart = apart.Where(p => ids.Contains(p.FirstSessionPlayerId) && ids.Contains(p.SecondSessionPlayerId))
                    .Select(p => new[] { p.FirstSessionPlayerId, p.SecondSessionPlayerId })
            })));
        }

        if (action != "preview_team_relationship" || !TryString(args, "relation", out var relationName) ||
            !TryString(args, "operation", out var operationName) ||
            !args.TryGetProperty("player_ids", out var requested) || requested.ValueKind != JsonValueKind.Array ||
            requested.GetArrayLength() is < 2 or > 12 || requested.EnumerateArray().Any(p => p.ValueKind != JsonValueKind.String))
            return new(new("invalid"));
        var relation = relationName switch { "together" => ZaloTeamRelationshipKind.Together,
            "apart" => ZaloTeamRelationshipKind.Apart, _ => ZaloTeamRelationshipKind.Unknown };
        var operation = operationName switch { "set" => ZaloTeamRelationshipOperation.Set,
            "clear" => ZaloTeamRelationshipOperation.Clear, "change" => ZaloTeamRelationshipOperation.Change,
            _ => ZaloTeamRelationshipOperation.Unknown };
        var playerIds = requested.EnumerateArray().Select(p => p.GetString()!).ToArray();
        if (relation == ZaloTeamRelationshipKind.Unknown || operation == ZaloTeamRelationshipOperation.Unknown ||
            playerIds.Distinct(StringComparer.Ordinal).Count() != playerIds.Length ||
            ((relation == ZaloTeamRelationshipKind.Apart || operation != ZaloTeamRelationshipOperation.Set) && playerIds.Length != 2))
            return new(new("invalid"));
        if (playerIds.Any(id => !players.Any(p => p.Id == id && p.IsPresent)))
            return new(new("rejected", Reason: "player_not_present_in_session"));
        // The legacy self-service policy permits an actor to request a relation
        // involving themself. All other requests require Draft operator rights.
        if (!(self.Length == 1 && playerIds.Contains(self[0].Id)) &&
            !ZaloBotService.ParseOperatorIds(session.BotOperatorZaloUserIdsJson).Contains(actor))
        {
            var role = integration is null ? null : await integration.GetGroupRoleAuthorizationAsync(session.AdminUserId, session.Id, job.SenderId);
            if (role is null || !role.IsSuccess || role.Value?.CanOperateBot != true)
                return new(new("forbidden", Reason: "draft_operator_required"));
        }
        var result = await new SessionDraftService(db).PreviewTeamRelationshipByIdsAsync(session.AdminUserId, session.Id, playerIds, relation, operation);
        if (!result.IsSuccess || result.Value is null) return new(new("rejected", Reason: result.Error));
        var plan = result.Value;
        // A preview is not an authorization to apply. No state token or owner
        // ID is handed to the model, and this tool never writes a pending action.
        return new(new("ok", Data: JsonSerializer.SerializeToElement(new {
            session_id = session.Id, relation = relationName, operation = operationName,
            player_ids = plan.SessionPlayerIds, player_names = plan.PlayerNames,
            feasible = plan.IsFeasible, already_applied = plan.AlreadyApplied,
            requires_confirmation = !plan.AlreadyApplied && plan.IsFeasible,
            effective_slots = plan.EffectiveSlotCount, team_size = plan.TeamSize,
            warnings = plan.Warnings, blocking_reason = plan.BlockingReason, applied = false
        })), new(session,playerIds,plan,self.Length==1?self[0].DisplayName:null));
    }

    private static bool TryString(JsonElement args, string key, out string value)
    {
        value = args.TryGetProperty(key, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : "";
        return !string.IsNullOrWhiteSpace(value) && value.Length <= 100;
    }
}
