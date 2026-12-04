using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

// Reuse the existing session/assigned-slot/player-profile contracts. The model
// supplies only a session/team selection; provider IDs stay inside the backend.
internal sealed class NpcMentionRoster(VolleyDraftDbContext db, NpcDotJob job)
{
    private IQueryable<MatchSession> Sessions => db.MatchSessions.AsNoTracking().Where(s =>
        s.ZaloGroupId == job.ThreadId && s.ZaloConnection != null &&
        s.ZaloConnection.AccountZaloId == job.AccountId &&
        s.ZaloConnection.Status == ZaloConnectionStatus.Connected &&
        s.Status != SessionStatus.Cancelled);

    internal async Task<NpcGroupActionResult> ListAsync(JsonElement args, CancellationToken ct)
    {
        if (args.EnumerateObject().Any(p => p.Name != "local_date") ||
            !args.TryGetProperty("local_date", out var value) || value.ValueKind != JsonValueKind.String ||
            !DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return new("invalid", Reason: "invalid_local_date");
        var rows = await Sessions.Where(s => s.StartTime != null)
            .Select(s => new { s.Id, s.Name, s.StartTime, s.Status }).ToListAsync(ct);
        var matches = rows.Where(s => DateOnly.FromDateTime(s.StartTime!.Value.ToOffset(TimeSpan.FromHours(7)).DateTime) == date)
            .OrderBy(s => s.StartTime).Take(31).ToArray();
        var selected = matches.Take(30).ToArray();
        var sessionIds = selected.Select(s => s.Id).ToArray();
        var teams = await db.Teams.AsNoTracking().Where(t => sessionIds.Contains(t.SessionId))
            .Select(t => new { t.Id, t.SessionId, t.Name }).ToListAsync(ct);
        return new("ok", Data: JsonSerializer.SerializeToElement(new {
            local_date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            complete = matches.Length <= 30,
            sessions = selected.Select(s => new { session_id = s.Id, name = s.Name,
                start_time = s.StartTime!.Value.ToOffset(TimeSpan.FromHours(7)), status = s.Status.ToString(),
                teams = teams.Where(t => t.SessionId == s.Id).Select(t => new { team_id = t.Id, name = t.Name }) })
        }));
    }

    internal async Task<(JsonElement Args, string? Error)> ResolveAsync(JsonElement args, CancellationToken ct)
    {
        if (!args.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.Object ||
            !target.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String)
            return (args, "invalid_targets");
        if (kind.GetString() != "roster") return (args, null);
        if (target.EnumerateObject().Any(p => p.Name is not ("kind" or "session_id" or "team_id")) ||
            !target.TryGetProperty("session_id", out var sessionValue) || sessionValue.ValueKind != JsonValueKind.String)
            return (args, "invalid_roster");
        var sessionId = sessionValue.GetString();
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 100 ||
            !await Sessions.AnyAsync(s => s.Id == sessionId, ct)) return (args, "session_not_verified_in_group");
        var players = db.SessionPlayers.AsNoTracking().Where(p => p.SessionId == sessionId);
        if (target.TryGetProperty("team_id", out var teamValue))
        {
            if (teamValue.ValueKind != JsonValueKind.String) return (args, "invalid_roster");
            var teamId = teamValue.GetString();
            if (string.IsNullOrWhiteSpace(teamId) || teamId.Length > 100 ||
                !await db.Teams.AnyAsync(t => t.Id == teamId && t.SessionId == sessionId, ct))
                return (args, "team_not_verified_in_session");
            players = players.Where(p => p.DraftSlotPlayers.Any(x => x.DraftSlot.SessionId == sessionId &&
                x.DraftSlot.AssignedTeamId == teamId));
        }
        var memberIds = await players.Select(p => p.PlayerProfile != null ? p.PlayerProfile.ZaloUserId : null).ToListAsync(ct);
        if (memberIds.Count == 0) return (args, "empty_roster");
        if (memberIds.Any(x => x == null || !Regex.IsMatch(x, @"^[1-9]\d{0,159}$")))
            return (args, "roster_member_identity_incomplete");
        var ids = memberIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length > 100) return (args, "too_many_targets");
        var forwarded = args.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
        forwarded["target"] = JsonSerializer.SerializeToElement(new { kind = "roster", member_ids = ids });
        return (JsonSerializer.SerializeToElement(forwarded), null);
    }
}
