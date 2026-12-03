using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;

namespace VolleyDraft.Api.Services;

// Identity and grants live in Draft, never in the model's memory or user-supplied display name.
public sealed class NpcDotAccess(VolleyDraftDbContext db, IConfiguration configuration)
{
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
        string threadId, string commandId, string text, CancellationToken ct)
    {
        if ((scope != "private" && scope != "group") || (scope == "private" && threadId != senderId) ||
            !NpcDotRouting.IsOwner(configuration, accountId, senderId))
            return "Không có quyền quản trị NPC.";
        var fields = text.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length == 2 && fields[1].Equals("self", StringComparison.OrdinalIgnoreCase))
            return "Bạn đã là Super Admin duy nhất của NPC. Không cần tự cấp quyền.";
        if (fields.Length == 2 && fields[1].Equals("help", StringComparison.OrdinalIgnoreCase))
            return "Bạn hãy tag trực tiếp người cần cấp hoặc thu hồi quyền trong group nhé.";
        if (fields.Length == 2 && fields[1].Equals("bot", StringComparison.OrdinalIgnoreCase))
            return "Bott là tài khoản NPC, không cần cấp quyền như một thành viên.";
        if (fields.Length == 2 && fields[1].Equals("permissions", StringComparison.OrdinalIgnoreCase))
        {
            var grants = await db.Database.SqlQuery<Grant>($"""
                SELECT "UserId", "Role", "Version" FROM "NpcDotGrants" WHERE "AccountId"={accountId}
                ORDER BY "UserId"
                """).ToListAsync(ct);
            return "Super Admin: " + senderId + "\n" + (grants.Count == 0 ? "Chưa cấp quyền cho ai." :
                string.Join("\n", grants.Select(g => g.UserId + ": " + g.Role)));
        }
        var verb = fields.ElementAtOrDefault(1)?.ToLowerInvariant();
        var uids = (fields.ElementAtOrDefault(2) ?? "").Split(',').Distinct(StringComparer.Ordinal).ToArray();
        var role = fields.ElementAtOrDefault(3)?.ToLowerInvariant() ?? "member";
        if (uids.Length is < 1 or > 20 || uids.Any(uid => !NpcDotRouting.ValidId(uid) || uid == senderId || uid == accountId ||
            uid[0] == '0' || !uid.All(char.IsAsciiDigit)) ||
            !((verb == "grant" && fields.Length is 3 or 4 && role is "member" or "admin") ||
              (verb == "revoke" && fields.Length == 3)))
            return "Cú pháp: /npc grant <Zalo UID> [member|admin]; /npc revoke <Zalo UID>; /npc permissions. Không thể thay đổi Super Admin.";
        var result = verb == "grant" ? $"Đã cấp quyền {role} cho UID {string.Join(", ", uids)}." : $"Đã thu hồi quyền UID {string.Join(", ", uids)}.";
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
            return previous;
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
}
