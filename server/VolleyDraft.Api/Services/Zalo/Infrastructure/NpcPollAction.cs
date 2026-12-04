using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;

namespace VolleyDraft.Api.Services;

// Per-process key shared only with the supervised loopback child. Not the public
// MCP OAuth token, not a model tool argument, and never persisted or logged.
internal static class NpcPollActionGate
{
    internal static string Key { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal static bool Allows(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress;
        if (ip is null || !IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip)) return false;
        var supplied = context.Request.Headers["x-npc-action-key"];
        return supplied.Count == 1 && supplied.ToString().Length == Key.Length &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Key), Encoding.UTF8.GetBytes(supplied.ToString()));
    }
}

public sealed record NpcPollActionRequest(string? RequestId, string? Question, string[]? Options, bool AllowMultiChoices = false);
public sealed record NpcPollActionResult(string Status, string? PollId = null, string? Reason = null);
internal sealed record NpcPollProviderReceipt(bool Created, bool Mock, string? PollId, string? Reason = null);

public sealed class NpcPollAction(
    VolleyDraftDbContext db, IConfiguration config, NpcDotSchema schema, ZaloBridgeClient zalo,
    ILogger<NpcPollAction> logger)
{
    public sealed record Receipt(string PayloadHash, string Status, string? PollId);
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    internal static bool TryNormalize(NpcPollActionRequest request, out string question, out string[] options)
    {
        question = (request.Question ?? "").Normalize().Trim();
        options = request.Options?.Select(x => (x ?? "").Normalize().Trim()).ToArray() ?? [];
        return question.Length is >= 1 and <= 200 && !question.Any(char.IsControl) &&
            options.Length is >= 2 and <= 10 &&
            options.All(x => x.Length is >= 1 and <= 100 && !x.Any(char.IsControl)) &&
            options.Distinct(StringComparer.OrdinalIgnoreCase).Count() == options.Length;
    }

    public async Task<NpcPollActionResult> ExecuteAsync(NpcPollActionRequest request, CancellationToken ct)
    {
        if (!NpcDotRouting.Enabled(config) || !NpcDotRouting.GroupOnly(config) ||
            !config.GetValue("NpcDot:PollEnabled", true))
            return new("unavailable");
        if (!Regex.IsMatch(request.RequestId ?? "", @"^req_[a-f0-9]{32}$") ||
            !TryNormalize(request, out var question, out var options))
            return new("invalid");

        await schema.EnsureAsync(db, ct);
        var job = await db.NpcDotJobs.AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == request.RequestId, ct);
        var deadline = Math.Clamp(config.GetValue("NpcDot:GroupDeadlineSeconds", 180), 30, 1800);
        if (job is null || job.Scope != "group" || job.Status != "waiting" ||
            job.ExpiresAt <= Now || job.CreatedAt + deadline <= Now)
            return new("inactive");
        if(job.MessageId.StartsWith("schedule:",StringComparison.Ordinal))return new("forbidden");
        var incoming = new NpcDotEvent(job.Scope, job.AccountId, job.ThreadId, job.SenderId, job.MessageId, "");
        var accessService = new NpcDotAccess(db, config);
        async Task<bool> AuthorizedAsync()
        {
            var access = await accessService.ResolveAsync(incoming, ct);
            return access is not null && access.Route.Channel == "npc-group" &&
                access.Fingerprint == job.RouteFingerprint && access.Role is ("super_admin" or "admin") &&
                await db.ZaloConnections.AsNoTracking().AnyAsync(x => x.AccountZaloId == job.AccountId &&
                    x.Status == ZaloConnectionStatus.Connected, ct);
        }
        if (!await AuthorizedAsync()) return new("forbidden");

        // One native poll per original request. Durable reservation before any
        // provider call prevents duplicates across retries and process restarts.
        var payloadHash = NpcDotRouting.Hash([question, request.AllowMultiChoices ? "multi" : "single", .. options]);
        async Task<Receipt?> FindAsync() => await db.Database.SqlQuery<Receipt>($"""
            SELECT "PayloadHash", "Status", "PollId" FROM "NpcDotPollReceipts" WHERE "JobId"={job.Id}
            """).SingleOrDefaultAsync(ct);
        NpcPollActionResult Existing(Receipt? receipt) =>
            receipt is null ? new("inactive") :
            receipt.PayloadHash != payloadHash ? new("conflict") :
            receipt.Status == "created" ? new("created", receipt.PollId) :
            receipt.Status == "rejected" ? new("rejected", Reason: "provider_rejected") :
            receipt.Status.StartsWith("rejected:", StringComparison.Ordinal) ? new("rejected", Reason: receipt.Status[9..]) : new("uncertain");

        var existing = await FindAsync();
        if (existing is not null) return Existing(existing);
        if(await NpcConversationContext.BlockedMutationAsync(db,job.Id,"create_poll",payloadHash,ct) is { } previous)
            return previous.Status=="uncertain" ? new("uncertain",Reason:"previous_action_outcome_unknown")
                : new("conflict",previous.ReceiptId,"previous_action_already_completed");
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "NpcDotPollReceipts" ("JobId","PayloadHash","Status","PollId")
            SELECT {job.Id},{payloadHash},'creating',NULL
            WHERE EXISTS (SELECT 1 FROM "NpcDotJobs" WHERE "Id"={job.Id}
                AND "Status"='waiting' AND "RouteFingerprint"={job.RouteFingerprint}
                AND "ExpiresAt">{Now} AND "CreatedAt">{Now - deadline})
            ON CONFLICT ("JobId") DO NOTHING;
            """, ct);
        if (inserted != 1) return Existing(await FindAsync());

        var status = "uncertain";
        string? pollId = null;
        try
        {
            if (Math.Min(job.ExpiresAt, job.CreatedAt + deadline) <= Now || !await AuthorizedAsync() ||
                !await db.NpcDotJobs.AsNoTracking().AnyAsync(x => x.Id == job.Id && x.Status == "waiting", ct))
                status = "rejected:request_no_longer_authorized";
            else
            {
                var provider = await zalo.CreateNpcGroupPollAsync(job.AccountId, job.ThreadId,
                    job.SenderId, question, options, request.AllowMultiChoices,
                    Math.Min(job.ExpiresAt, job.CreatedAt + deadline), ct);
                if (provider.Created && !provider.Mock && Regex.IsMatch(provider.PollId ?? "", @"^[1-9]\d{0,30}$"))
                {
                    status = "created";
                    pollId = provider.PollId;
                }
                else if (!provider.Created && !provider.Mock)
                    status = "rejected:" + (provider.Reason is "deadline_expired" or "group_info_unavailable" or
                        "membership_directory_unavailable" or "actor_membership_unverified"
                        ? provider.Reason : "provider_rejected");
            }
        }
        catch (Exception)
        {
            // A timeout or transport failure might be after Zalo committed the
            // poll. Never automatically retry or report success without receipt.
            logger.LogWarning("NPC native poll outcome unavailable for job {JobId}", job.Id);
        }
        try
        {
            using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var saved = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "NpcDotPollReceipts" SET "Status"={status}, "PollId"={pollId}
                WHERE "JobId"={job.Id} AND "Status"='creating';
                """, persist.Token);
            if (saved != 1) return new("uncertain");
        }
        catch (Exception)
        {
            logger.LogWarning("NPC native poll receipt persistence unavailable for job {JobId}", job.Id);
            return new("uncertain");
        }
        logger.LogInformation("NPC native poll result job={JobId} status={Status}", job.Id, status);
        return Existing(new Receipt(payloadHash, status, pollId));
    }
}
