using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;

namespace VolleyDraft.Api.Services;

// Identity and grants live in Draft, never in the model's memory or user-supplied display name.
public sealed class NpcDotAccess(VolleyDraftDbContext db, IConfiguration configuration)
{
    public const string GroupHelp = "Super Admin có thể quản lý quyền NPC trực tiếp trong nhóm.\nCấp Member: /dot cấp quyền member cho @Tên\nCấp Admin: /dot cấp quyền admin cho @Tên\nGỡ quyền: /dot gỡ quyền @Tên\nXem quyền: /dot danh sách quyền hoặc /dot danh sách cấp quyền member\nCấp hàng loạt: /dot cấp quyền member cho trưởng/phó nhóm (xem trước rồi xác nhận).\nHãy chọn tag thật từ danh sách Zalo, không nhập UID. Cấp lại Member để hạ quyền Admin. Quyền NPC hiện áp dụng theo tài khoản NPC, không thay đổi vai trò quản trị nhóm Zalo.";
    public sealed record PermissionDirectory(IReadOnlyDictionary<string,string> Names,bool Complete,string[] Leaders,bool RolesVerified);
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
        IReadOnlyDictionary<string,string>? memberNames = null,PermissionDirectory? directory=null)
    {
        if ((scope != "private" && scope != "group") || (scope == "private" && threadId != senderId) ||
            !NpcDotRouting.IsOwner(configuration, accountId, senderId))
            return "Không có quyền quản trị NPC.";
        var fields = text.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        memberNames=directory?.Names??memberNames;
        if (fields.Length == 2 && fields[1].Equals("self", StringComparison.OrdinalIgnoreCase))
            return "Bạn đã là Super Admin duy nhất của NPC. Không cần tự cấp quyền.";
        if (fields.Length == 2 && fields[1].Equals("help", StringComparison.OrdinalIgnoreCase))
            return GroupHelp;
        if (fields.Length == 2 && fields[1].Equals("bot", StringComparison.OrdinalIgnoreCase))
            return "Bott là tài khoản NPC, không cần cấp quyền như một thành viên.";
        if (fields.Length is 2 or 3 && fields[1].Equals("permissions", StringComparison.OrdinalIgnoreCase) &&
            (fields.Length==2||fields[2] is "member" or "admin"))
        {
            var grants = await db.Database.SqlQuery<Grant>($"""
                SELECT "UserId", "Role", "Version" FROM "NpcDotGrants" WHERE "AccountId"={accountId}
                ORDER BY "UserId"
                """).ToListAsync(ct);
            if(fields.Length==3)grants=grants.Where(g=>g.Role==fields[2]).ToList();
            if (memberNames is null)
                return $"Bạn là Super Admin. Có {grants.Count} quyền NPC đã lưu theo tài khoản bot; chưa xác minh được danh bạ nhóm nên chưa thể liệt kê tên.";
            var visible = grants.Where(g => memberNames.ContainsKey(g.UserId)).ToList();
            var unknown=grants.Count-visible.Count;
            var ownerName=Name(senderId,memberNames);
            return "Super Admin: " + (ownerName=="thành viên được chọn"?"Bạn":ownerName) + "\n" +
                (visible.Count == 0 ? grants.Count==0?"Chưa có quyền NPC nào khác được cấp ở vai trò đang xem.":"Chưa xác minh được thành viên có quyền trong danh bạ nhóm." :
                string.Join("\n", visible.Select(g => Name(g.UserId, memberNames) + ": " + g.Role)))+
                (unknown>0?$"\nCó {unknown} quyền đã lưu chưa đối chiếu được với thành viên nhóm này.": "")+
                (directory?.Complete==false?"\nDanh bạ nhóm chưa đầy đủ.":"");
        }
        if(fields.Length is 3 or 4 && fields[1]=="leaders" && fields[2] is "member" or "admin")
        {
            if(scope!="group"||directory is null||!directory.RolesVerified)return "Chưa xác minh được danh sách trưởng/phó nhóm. Không thay đổi quyền.";
            var targets=directory.Leaders.Where(u=>u!=senderId&&u!=accountId).Distinct(StringComparer.Ordinal).OrderBy(u=>u,StringComparer.Ordinal).ToArray();
            if(targets.Length==0)return "Không có trưởng/phó nhóm nào khác cần cấp quyền NPC.";
            if(targets.Length>20||targets.Any(u=>!NpcDotRouting.ValidId(u)||!u.All(char.IsAsciiDigit)||Name(u,memberNames)=="thành viên được chọn"))
                return "Chưa xác minh đủ tên hoặc số lượng trưởng/phó nhóm vượt giới hạn 20. Không thay đổi quyền.";
            var roleName=fields[2];
            var token=NpcDotRouting.Hash(accountId,threadId,senderId,roleName,string.Join(",",targets),
                string.Join("|",targets.Select(u=>Name(u,memberNames))))[..12];
            if(fields.Length==3||fields[3]!=token)
                return $"Dự kiến cấp quyền {roleName} cho: {string.Join(", ",targets.Select(u=>Name(u,memberNames)))}.\nChưa thay đổi quyền. Để xác nhận, nhắn: /dot xác nhận cấp quyền {roleName} trưởng/phó nhóm {token}";
            // Re-read provider roles on confirmation; changed targets/names invalidate the preview.
            fields=["/npc","grant",string.Join(",",targets),roleName];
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
