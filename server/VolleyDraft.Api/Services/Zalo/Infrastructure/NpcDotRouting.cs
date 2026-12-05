using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VolleyDraft.Api.Contracts;

namespace VolleyDraft.Api.Services;

public sealed record NpcDotEvent(string Scope, string AccountId, string ThreadId, string SenderId,
    string MessageId, string Text, string? ImageUrl = null, bool AdminCommand = false, bool Continuation = false,
    bool ContextFollow = false, ZaloIncomingMessageEvent? Original = null);

public sealed record NpcDotRoute(Uri BaseUrl, string ApiKey, string Channel, string? SubscriptionId)
{
    public string Fingerprint => NpcDotRouting.Hash(BaseUrl.AbsoluteUri, Channel, SubscriptionId ?? "auto-single");
}

public static class NpcDotRouting
{
    public static bool Enabled(IConfiguration configuration) => configuration.GetValue("NpcDot:Enabled", false);
    // The existing embedded production host is repurposed, not shared with
    // the personal AI lane. Explicit false is the legacy rollback switch.
    public static bool GroupOnly(IConfiguration configuration) =>
        configuration.GetValue("NpcDot:GroupOnly", configuration.GetValue("NpcDot:HostEnabled", false));
    public static bool DynamicAccess(IConfiguration configuration) =>
        GroupOnly(configuration) || configuration.GetValue("NpcDot:DynamicAccess", true);
    public static bool StrictGroup(IConfiguration configuration) =>
        GroupOnly(configuration) || (DynamicAccess(configuration) && configuration.GetValue("NpcDot:StrictGroup", true));
    public static bool GroupPilotEnabled(IConfiguration configuration) =>
        DynamicAccess(configuration) && configuration.GetValue("NpcDot:GroupPilotEnabled", true);
    public const string LocalGroupChannel = "npc-group-local";
    public static NpcDotRoute LocalGroupRoute => new(new Uri("http://127.0.0.1/"), "", LocalGroupChannel, "local");
    public const string LocalPrivateChannel = "npc-private-local";
    public static NpcDotRoute LocalPrivateRoute => new(new Uri("http://127.0.0.1/"), "", LocalPrivateChannel, "local");
    public static NpcDotRoute? EmbeddedGroupRoute(IConfiguration configuration)
    {
        var key = configuration["NPC_DOT_API_KEY"];
        return GroupOnly(configuration) && configuration.GetValue("NpcDot:HostEnabled", false) &&
            !string.IsNullOrWhiteSpace(key) && key.Length >= 32
            ? new(new Uri("http://127.0.0.1:8765/"), key, "npc-group", null) : null;
    }
    public static bool IsOwner(IConfiguration configuration, string accountId, string senderId) =>
        ValidId(senderId) && accountId == configuration["NpcDot:AccountId"] &&
        senderId == configuration["NpcDot:OwnerId"] && senderId != accountId;

    public static NpcDotRoute? Resolve(IConfiguration configuration, NpcDotEvent incoming, bool authorizedGroupActor = false)
    {
        if (!Enabled(configuration) || !ValidId(incoming.AccountId) || !ValidId(incoming.ThreadId) ||
            !ValidId(incoming.SenderId) || !ValidId(incoming.MessageId) ||
            incoming.AccountId != configuration["NpcDot:AccountId"] ||
            incoming.SenderId == incoming.AccountId) return null;
        if (incoming.Scope == "private")
        {
            var owner = configuration["NpcDot:OwnerId"];
            return ValidId(owner) && incoming.SenderId == owner && incoming.ThreadId == owner
                ? GroupOnly(configuration) ? LocalPrivateRoute : ReadRoute(configuration, "Personal", "npc-personal") : null;
        }
        if (incoming.Scope != "group") return null;
        if (DynamicAccess(configuration))
        {
            if (!IsOwner(configuration, incoming.AccountId, incoming.SenderId) && !authorizedGroupActor) return null;
        }
        else
        {
            var groups = (configuration["NpcDot:GroupIds"] ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (!groups.Contains(incoming.ThreadId, StringComparer.Ordinal)) return null;
        }
        if (GroupPilotEnabled(configuration) && (incoming.Text.Equals("/npc ping", StringComparison.OrdinalIgnoreCase) ||
            incoming.AdminCommand && IsOwner(configuration, incoming.AccountId, incoming.SenderId) && NpcDotAccess.IsCommand(incoming.Text)))
            return LocalGroupRoute;
        if (incoming.AdminCommand) return null;
        if (GroupOnly(configuration)) return EmbeddedGroupRoute(configuration) ?? LocalGroupRoute;
        if (!configuration.GetValue("NpcDot:GroupEnabled", false)) return StrictGroup(configuration) ? LocalGroupRoute : null;
        var personal = ReadRoute(configuration, "Personal", "npc-personal");
        var group = ReadRoute(configuration, "Group", "npc-group");
        // Use a separately provisioned, group-only Dot and credential. Channel names
        // alone are not a security boundary for a Dot's personal memory.
        return personal is not null && group is not null &&
            personal.BaseUrl != group.BaseUrl && personal.ApiKey != group.ApiKey &&
            personal.SubscriptionId != group.SubscriptionId ? group : StrictGroup(configuration) ? LocalGroupRoute : null;
    }

    public static bool ValidText(string? text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 16000 && !text.Contains('\0');
    public static bool ValidImageUrl(string? value) => value is not null && value.Length <= 4096 &&
        !value.Any(c => char.IsWhiteSpace(c) || c == '\\') &&
        Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme == "https" && url.IsDefaultPort &&
        url.UserInfo.Length == 0 && (url.Host == "photo.talk.zdn.vn" ||
            System.Text.RegularExpressions.Regex.IsMatch(url.Host, @"^photo[-a-z0-9]*\.(?:talk\.)?(?:zdn\.vn|zadn\.vn)$"));
    public static bool ValidId(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 160 && value == value.Trim();
    public static string Hash(params string[] fields) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(fields)))).ToLowerInvariant();

    private static NpcDotRoute? ReadRoute(IConfiguration configuration, string scope, string channel)
    {
        var prefix = $"NpcDot:{scope}:";
        var key = configuration[prefix + "ApiKey"];
        var id = configuration[prefix + "SubscriptionId"];
        var url = configuration[prefix + "BaseUrl"];
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != "https" && !(parsed.Scheme == "http" && parsed.IsLoopback)) ||
            parsed.UserInfo.Length != 0 || parsed.Query.Length != 0 || parsed.Fragment.Length != 0 ||
            string.IsNullOrWhiteSpace(key) || key.Length < 32 || !ValidId(id)) return null;
        return new NpcDotRoute(new Uri(parsed.AbsoluteUri.TrimEnd('/') + "/"), key, channel, id!);
    }
}
