using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;

namespace VolleyDraft.Api.Services;

// Identity and grants live in Draft, never in the model's memory or user-supplied display name.
public sealed class NpcDotAccess(VolleyDraftDbContext db, IConfiguration configuration)
{
    public const string GroupHelp = "Super Admin có thể quản lý quyền NPC trực tiếp trong nhóm.\nCấp Member: /dot cấp quyền member cho @Tên\nCấp Admin: /dot cấp quyền admin cho @Tên\nGỡ quyền: /dot gỡ quyền @Tên\nXem quyền: /dot danh sách quyền\nHãy chọn tag thật từ danh sách Zalo, không nhập UID. Cấp lại Member để hạ quyền Admin. Quyền NPC hiện áp dụng theo tài khoản NPC, không thay đổi vai trò quản trị nhóm Zalo.";
    public sealed record Grant(string UserId, string Role, string Version);
    public sealed record RouteAccess(NpcDotRoute Route, string Fingerprint, string Role);

    public async Task<RouteAccess?> ResolveAsync(NpcDotEvent incoming, CancellationToken ct)
    {
        var owner = NpcDotRouting.IsOwner(configuration, incoming.AccountId, incoming.SenderId);
        Grant? grant = null;
        if (incoming.Scope == "group" && NpcDotRouting.DynamicAccess(configuration) && !owner)
        {
            if (incoming.AccountId != configuration["NpcDot:AccountId"] ||
                !NpcDotRouting.ValidId(incoming.SenderId)) return null;
            grant = await db.Database.SqlQuery<Grant>($"""
                SELECT "UserId", "Role", "Version" FROM "NpcDotGrants"
                WHERE "AccountId"={incoming.AccountId} AND "UserId"={incoming.SenderId}
                """).SingleOrDefaultAsync(ct);
        }
        var route = NpcDotRouting.Resolve(configuration, incoming, grant is not null);
        if (route is null) return null;
        var fingerprint = grant is null ? route.Fingerprint : NpcDotRouting.Hash(route.Fingerprint, grant.Version);
        if (route.Channel == NpcDotRouting.LocalGroupChannel) fingerprint = "local:" + fingerprint;
        return new(route, fingerprint,
            owner ? "super_admin" : grant?.Role ?? "legacy_member");
    }

    public static bool IsCommand(string text) => text.StartsWith("/npc ", StringComparison.OrdinalIgnoreCase);

    // Only the authenticated owner can mutate grants in private or in a group.
    // The command receipt and mutation commit atomically, so a replay cannot restore a revoked grant.
    public async Task<string> ExecuteCommandAsync(string accountId, string senderId, string scope,
        string threadId, string commandId, string text, CancellationToken ct,
        IReadOnlyDictionary<string,string>? memberNames = null)
    {
        if ((scope != "private" && scope != "group") || (scope == "private" && threadId != senderId) ||
            !NpcDotRouting.IsOwner(configuration, accountId, senderId))
            return "Không có quyền quản trị NPC.";
        var fields = text.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length == 2 && fields[1].Equals("self", StringComparison.OrdinalIgnoreCase))
            return "Bạn đã là Super Admin duy nhất của NPC. Không cần tự cấp quyền.";
        if (fields.Length == 2 && fields[1].Equals("help", StringComparison.OrdinalIgnoreCase))
            return GroupHelp;
        if (fields.Length == 2 && fields[1].Equals("bot", StringComparison.OrdinalIgnoreCase))
            return "Bott là tài khoản NPC, không cần cấp quyền như một thành viên.";
        if (fields.Length == 2 && fields[1].Equals("permissions", StringComparison.OrdinalIgnoreCase))
        {
            var grants = await db.Database.SqlQuery<Grant>($"""
                SELECT "UserId", "Role", "Version" FROM "NpcDotGrants" WHERE "AccountId"={accountId}
                ORDER BY "UserId"
                """).ToListAsync(ct);
            if (memberNames is null)
                return "Bạn là Super Admin. Chưa thể đọc tên thành viên. Hãy xem danh sách quyền trong nhóm Zalo.";
            var visible = grants.Where(g => memberNames.ContainsKey(g.UserId)).ToList();
            return "Super Admin: " + Name(senderId, memberNames) + "\n" +
                (visible.Count == 0 ? "Không có quyền thành viên nào được ghi nhận trong danh bạ nhóm hiện có." :
                string.Join("\n", visible.Select(g => Name(g.UserId, memberNames) + ": " + g.Role)));
        }
        var verb = fields.ElementAtOrDefault(1)?.ToLowerInvariant();
        var uids = (fields.ElementAtOrDefault(2) ?? "").Split(',').Distinct(StringComparer.Ordinal).ToArray();
        var role = fields.ElementAtOrDefault(3)?.ToLowerInvariant() ?? "member";
        if (uids.Length is < 1 or > 20 || uids.Any(uid => !NpcDotRouting.ValidId(uid) || uid == senderId || uid == accountId ||
            uid[0] == '0' || !uid.All(char.IsAsciiDigit)) ||
            !((verb == "grant" && fields.Length is 3 or 4 && role is "member" or "admin") ||
              (verb == "revoke" && fields.Length == 3)))
            return GroupHelp;
        var names = string.Join(", ", uids.Select(uid => Name(uid, memberNames)));
        var result = verb == "grant" ? $"Đã cấp quyền {role} cho {names}." : $"Đã thu hồi quyền của {names}.";
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var claimed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "NpcDotGrantCommands" ("Id","AccountId","ActorId","Result")
            VALUES ({commandId},{accountId},{senderId},{result})
            ON CONFLICT ("Id") DO NOTHING
            """, ct);
        if (claimed == 0)
        {
            var previous = await db.Database.SqlQuery<string>($"""
                SELECT "Result" AS "Value" FROM "NpcDotGrantCommands"
                WHERE "Id"={commandId} AND "AccountId"={accountId} AND "ActorId"={senderId}
                """).SingleAsync(ct);
            await tx.CommitAsync(ct);
            return previous.Contains("UID", StringComparison.OrdinalIgnoreCase) ? "Yêu cầu này đã được xử lý trước đó." : previous;
        }
        foreach (var uid in uids)
        {
        if (verb == "grant")
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "NpcDotGrants" ("AccountId","UserId","Role","Version")
                VALUES ({accountId},{uid},{role},{commandId})
                ON CONFLICT ("AccountId","UserId") DO UPDATE
                SET "Role"=excluded."Role", "Version"=excluded."Version"
                """, ct);
        else
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM "NpcDotGrants" WHERE "AccountId"={accountId} AND "UserId"={uid}
                """, ct);
        }
        await tx.CommitAsync(ct);
        return result;
    }

    private static string Name(string uid, IReadOnlyDictionary<string,string>? names)
    {
        if (names is null || !names.TryGetValue(uid, out var value)) return "thành viên được chọn";
        var clean = new string(value.Where(c => !char.IsControl(c)).Take(100).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(clean) || clean.All(char.IsDigit) || clean.Contains(uid, StringComparison.Ordinal)
            ? "thành viên được chọn" : clean;
    }
}
