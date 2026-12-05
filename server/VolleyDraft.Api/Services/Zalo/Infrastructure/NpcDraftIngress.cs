using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Contracts;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Services.Zalo.AI;

namespace VolleyDraft.Api.Services;

// One provider turn, one durable owner. Domain execution is never a fallback
// after a Dot mutation or timeout. Original provider metadata stays in Draft.
public sealed class NpcDraftIngress(
    VolleyDraftDbContext db, IConfiguration config, NpcDotSchema schema,
    NpcDotRelay relay, NpcDotWake wake, ZaloInboundCoordinator coordinator,
    ZaloOverbookService overbook, IServiceProvider services, ILogger<NpcDraftIngress> logger)
{
    private static readonly Regex Verification = new(@"(\b(?:xác\s+minh|xac\s+minh)\s+)[a-z0-9]{6}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    internal static string RedactVerificationCode(string content) => Verification.Replace(content, "$1[ẩn]");

    internal static bool IsExplicitWebsiteApproval(string question) => Regex.IsMatch(
        ZaloBotIntelligence.Normalize(question).Trim().TrimEnd('.', '!', '?'),
        @"^(?:(?:ok|oke|dong y|dung roi|dung vay|chuan|xac nhan)\s*[, ]*\s+)?(?:tao(?: website| tran| lich)?(?: di| nha| nhe| luon)?|lam di|chot tao|trien)(?:\s+(?:nha|nhe|luon))?$",
        RegexOptions.CultureInvariant);

    internal static bool MatchesEnvelope(NpcDotEvent turn, ZaloIncomingMessageEvent original) =>
        turn.Scope == "group" && turn.AccountId == original.AccountId && turn.ThreadId == original.GroupId &&
        turn.MessageId == original.MessageId && turn.SenderId == original.SenderId &&
        NpcDotRouting.ValidId(original.BotId) && original.SenderId != original.BotId &&
        NpcDotRouting.ValidText(original.Content);

    internal static ZaloIncomingMessageEvent Address(ZaloIncomingMessageEvent original, NpcDotEvent turn)
    {
        if (original.MentionedBot || turn.Continuation || turn.AdminCommand) return original;
        // Textual vocative already admitted by the authenticated bridge, not an
        // invented actor. Preserve positions of any other native mentions.
        var prefix = Regex.Match(original.Content, @"^\s*(?:bott?|npc)(?:\s+ơi)?(?:\s*[:,!]\s*|\s+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return prefix.Success ? original with { MentionedBot = true,
            Mentions = original.Mentions.Concat([new ZaloBridgeMention(original.BotId, prefix.Index, prefix.Length)]).ToList() } : original;
    }

    internal static string? DirectOwner(ZaloIncomingMessageEvent original, NpcDotEvent turn)
    {
        if (!original.MentionedBot) return null;
        if (ZaloSettlementCommandParser.TryParseVerification(original) is not null) return "settlement";
        if (turn.AdminCommand || Regex.IsMatch(original.Content.Trim(), @"^/(?:dot|npc)(?:\s|$)", RegexOptions.IgnoreCase)) return null;
        var question = ZaloBotService.ExtractQuestion(original);
        var normalized = ZaloBotIntelligence.Normalize(question);
        if (Regex.IsMatch(normalized, @"^(?:(?:hay|giup tui|giup minh|vui long)\s+)?(?:tim|kiem|tao|ve|dich|doc|phan tich)\s+(?:mot\s+)?(?:video|anh|hinh|gif|meme|poll|binh chon|file|tai lieu)\b")) return null;
        if (ZaloSettlementCommandParser.TryParseView(original) is not null || ZaloSettlementCommandParser.TryParse(original) is not null)
            return "settlement";
        if (ZaloAutoSessionConversationService.IsCreateSelectionCommand(question)) return "auto-entry";
        if (ZaloGroupLeaveCommand.Parse(question, true) != ZaloGroupLeaveAction.None) return "legacy";
        // Compatibility ownership uses the existing authoritative draft policy,
        // not a second list of command phrases. Keep strong explicit confirmations
        // on the existing guarded path until the corresponding Dot tool is live.
        if (!ZaloDraftConversationPolicy.IsReadinessQuestion(question) &&
            ZaloDraftConversationPolicy.IsStrongDraftConfirmation(question)) return "legacy";
        var decision = ZaloBotIntelligence.ClassifyDeterministically(question);
        if (Regex.IsMatch(ZaloBotIntelligence.Normalize(question), @"^11(?:\s|$)")) return "legacy";
        if (decision.Intent is ZaloBotIntent.Unknown or ZaloBotIntent.GeneralChat or ZaloBotIntent.ModelInfo) return null;
        // Generic question words also occur in image/video/research requests.
        // Require a domain noun for the broad fact classifiers, unless the
        // existing parser identified an exact menu command.
        if (!decision.Reason.StartsWith("numeric_command", StringComparison.Ordinal) &&
            decision.Reason != "exact_numeric_command" &&
            decision.Intent is ZaloBotIntent.LocationParking or ZaloBotIntent.SessionSchedule or ZaloBotIntent.MissingSlots &&
            !Regex.IsMatch(normalized, @"\b(?:san|tran|bua|slot|gui xe|bai xe|lich danh)\b")) return null;
        return "legacy";
    }

    private async Task<string> SelectOwnerAsync(ZaloIncomingMessageEvent original, NpcDotEvent turn,
        ZaloProactiveTarget target, CancellationToken ct)
    {
        var direct = DirectOwner(original, turn);
        if (direct == "settlement" && ZaloSettlementCommandParser.TryParseVerification(original) is not null) return direct;
        if (turn.AdminCommand || Regex.IsMatch(original.Content.Trim(), @"^/(?:dot|npc)(?:\s|$)", RegexOptions.IgnoreCase)) return "dot";
        // A reply to a specific provider preview must not be redirected to a
        // different active poll, even if the quoted preview has since expired.
        if (original.Quote is { MessageId: { Length: > 0 } quotedId } quote && quote.SenderId == original.BotId)
        {
            if(await NpcDraftDomainWorkflow.HasAnchorAsync(db,original,ct))return "dot";
            var anchor = await HasAutoSessionAnchorAsync(db, original.AccountId, original.GroupId, quotedId, ct);
            if (anchor && direct is null or "auto-entry") return "auto-quote";
        }
        if(config.GetValue("NpcDot:DraftDomainWritesEnabled",false) &&
            direct=="legacy" && SupportsDotDomainIntent(ZaloBotService.ExtractQuestion(original)))
            return "dot";
        if (direct is not null) return direct;
        if (original.Quote is not null) return "dot";
        // A strongly addressed confirmation may continue a persisted legacy
        // command, but a pending row by itself never makes ambient chatter an action.
        if (original.MentionedBot || turn.Continuation)
        {
            using var scope = ZaloConversationStateScope.Push(target.ConnectionId);
            var pending = await new ZaloAmbientLeasePendingContinuationPolicy(db).TryResolveAsync(
                target.ConnectionId, original.GroupId, original.SenderId,
                ZaloBotService.ExtractQuestion(original), ct);
            if (pending is not null && (original.MentionedBot ||
                await new ZaloAmbientConversationLeaseResolver(db).IsActiveAsync(target.ConnectionId,
                    original.GroupId, original.SenderId, 180, ct))) return "legacy";
        }
        return "dot";
    }

    internal static bool SupportsDotDomainIntent(string question)
    {
        // Migrate only capabilities with a typed tool. Preserve legacy numeric,
        // approval and specialized exit workflows until their parity is verified.
        if(ZaloDraftConversationPolicy.IsStrongDraftConfirmation(question))return false;
        var decision=ZaloBotIntelligence.ClassifyDeterministically(question);
        if(decision.Reason.StartsWith("numeric_command",StringComparison.Ordinal)||
            decision.Reason=="exact_numeric_command")return false;
        return decision.Intent is ZaloBotIntent.AutoDraft or ZaloBotIntent.TeamLineup or
            ZaloBotIntent.TeamImage or ZaloBotIntent.Roster or ZaloBotIntent.MissingSlots or
            ZaloBotIntent.SelfMembership or ZaloBotIntent.SessionSchedule or
            ZaloBotIntent.LocationParking or ZaloBotIntent.UpcomingSessions or
            ZaloBotIntent.IncompleteProfiles or ZaloBotIntent.ActionHistory or ZaloBotIntent.WaitlistStatus or
            ZaloBotIntent.GetActivitySyncStatus ||
            decision.Intent==ZaloBotIntent.TeamPreference &&
            !ZaloTeamPreferenceExitSemanticInterpreter.LooksPotentialExitLanguage(question);
    }

    internal static async Task<bool> HasAutoSessionAnchorAsync(VolleyDraftDbContext db,
        string account, string group, string message, CancellationToken ct)
    {
        await new ZaloAutoSessionConversationStore(db).EnsureAsync(ct);
        // Ownership lookup is strictly read-only: do not hydrate or revise a draft
        // just because someone replied to a preview.
        var ids = await db.Database.SqlQuery<string>($"""
            SELECT c."Id" AS "Value"
            FROM "ZaloAutoSessionConversations" c
            JOIN "ZaloAutoSessionConversationTurns" t ON t."ConversationId"=c."Id"
            JOIN "ZaloTrackedGroups" g ON g."Id"=c."TrackedGroupId"
            JOIN "ZaloConnections" z ON z."Id"=g."ZaloConnectionId"
            WHERE c."GroupId"={group} AND g."GroupId"={group}
              AND z."AccountZaloId"={account} AND t."MessageId"={message} AND t."Direction"='Bot'
            LIMIT 2
            """).ToListAsync(ct);
        return ids.Count == 1;
    }

    public async Task<bool> RouteAsync(NpcDotEvent turn, CancellationToken ct)
    {
        if (!NpcDotRouting.Enabled(config) || !NpcDotRouting.ValidText(turn.Text)) return false;
        var original = turn.Original;
        if (original is null)
        {
            // Older bridge payloads cannot securely execute a domain action.
            // Do not forward verification credentials to the model.
            return await relay.EnqueueAsync(turn with { Text = RedactVerificationCode(turn.Text) }, ct);
        }
        if (!MatchesEnvelope(turn, original) || turn.AccountId != config["NpcDot:AccountId"] ||
            !NpcDotRouting.ValidText(turn.Text)) return false;
        original = Address(original, turn);
        var target = await new ZaloProactiveTargetResolver(db).ResolveTargetAsync(turn.AccountId, turn.ThreadId, ct);
        if (target is null)
        {
            if (ZaloSettlementCommandParser.TryParseVerification(original) is not null) return false;
            return await relay.EnqueueAsync(turn with { Text = RedactVerificationCode(turn.Text), Original = null }, ct);
        }
        await schema.EnsureAsync(db, ct);
        var id = NpcDotRouting.Hash(turn.Scope, turn.AccountId, turn.ThreadId, turn.SenderId, turn.MessageId);
        // Read-only classification precedes the short DB ownership transaction.
        // No Zalo provider call or external AI invocation occurs under this lock.
        var prior = await db.Database.SqlQuery<string>($"""
            SELECT "Owner" AS "Value" FROM "NpcInboundOwners" WHERE "Id"={id}
            """).SingleOrDefaultAsync(ct);
        var chosen = prior ?? await SelectOwnerAsync(original, turn, target, ct);
        string owner;
        bool dotAccepted = false;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // Existing jobs from before this migration are also terminal owners.
            if (await db.NpcDotJobs.AsNoTracking().AnyAsync(j => j.Id == id, ct)) chosen = "dot";
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "NpcInboundOwners" ("Id","Owner","CreatedAt")
                VALUES ({id},{chosen},{DateTimeOffset.UtcNow.ToUnixTimeSeconds()})
                ON CONFLICT ("Id") DO UPDATE SET "Owner"="NpcInboundOwners"."Owner"
                """, ct);
            owner = await db.Database.SqlQuery<string>($"""
                SELECT "Owner" AS "Value" FROM "NpcInboundOwners" WHERE "Id"={id}
                """).SingleAsync(ct);
            if (owner == "dot")
            {
                dotAccepted = await db.NpcDotJobs.AsNoTracking().AnyAsync(j => j.Id == id, ct) ||
                    await relay.EnqueueAsync(turn with { Text = RedactVerificationCode(turn.Text), Original = null }, ct);
                if(dotAccepted)
                    await NpcDraftDomainWorkflow.BindConfirmationAsync(db,original,id,ct);
                if (!dotAccepted)
                {
                    owner = turn.Continuation || !NpcDotRouting.StrictGroup(config) ? "ambient" : "ignored";
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE "NpcInboundOwners" SET "Owner"={owner} WHERE "Id"={id}
                        """, ct);
                }
            }
            await tx.CommitAsync(ct);
        }
        logger.LogInformation("NPC inbound owner={Owner} message={MessageHash}", owner, id);
        if (owner == "dot")
        {
            if (dotAccepted) wake.Signal();
            await coordinator.RecordDotIngressAsync(original with { Content = RedactVerificationCode(original.Content) }, ct);
            return true;
        }
        if (owner is "ambient" or "ignored") return false;
        // The existing handlers retain their own authorization, idempotency,
        // confirmation and provider receipts. Dot ACL is not a Draft operator grant.
        using var noLegacyAi = ZaloAiRequestBudget.Begin(0, 0);
        switch (owner)
        {
            case "settlement":
                await coordinator.HandleOwnedPreRouteAsync(original, overbook.TryHandleSettlementCommandPreRouteAsync, ct);
                break;
            case "auto-quote":
                await coordinator.HandleOwnedPreRouteAsync(original, (message, token) =>
                    ZaloAutoSessionConversationService.Create(services).TryHandleIncomingAsync(message, token, requireQuotedConversation: true), ct);
                break;
            case "auto-entry":
                await coordinator.HandleOwnedPreRouteAsync(original, async (message, token) =>
                {
                    await ZaloAutoSessionConversationService.Create(services).HandleCreateSelectionEntryAsync(message, token);
                    return true;
                }, ct);
                break;
            case "legacy":
                await coordinator.HandleAsync(original, ct, deterministicOnly: true);
                break;
            default: throw new InvalidOperationException("Unknown inbound owner.");
        }
        return true;
    }

    public async Task<bool> SuppressesLegacyAsync(ZaloIncomingMessageEvent original, CancellationToken ct)
    {
        if (!NpcDotRouting.Enabled(config) || original.AccountId != config["NpcDot:AccountId"]) return false;
        await schema.EnsureAsync(db, ct);
        var id = NpcDotRouting.Hash("group", original.AccountId, original.GroupId, original.SenderId, original.MessageId);
        var owner = await db.Database.SqlQuery<string>($"""
            SELECT "Owner" AS "Value" FROM "NpcInboundOwners" WHERE "Id"={id}
            """).SingleOrDefaultAsync(ct);
        return owner is not null and not "ambient" ||
            await db.NpcDotJobs.AsNoTracking().AnyAsync(j => j.Id == id, ct);
    }

    internal async Task<HashSet<string>> ConsumedIdsAsync(string account, string group,
        IEnumerable<(string Sender, string Message)> messages, CancellationToken ct)
    {
        if (!NpcDotRouting.Enabled(config) || account != config["NpcDot:AccountId"]) return [];
        var ids = messages.Select(m => NpcDotRouting.Hash("group", account, group, m.Sender, m.Message)).Distinct().ToArray();
        if (ids.Length == 0) return [];
        await schema.EnsureAsync(db, ct);
        var owners = await db.Database.SqlQueryRaw<string>("SELECT \"Id\" AS \"Value\" FROM \"NpcInboundOwners\" WHERE \"Owner\" <> 'ambient'")
            .Where(id => ids.Contains(id)).ToListAsync(ct);
        var jobs = await db.NpcDotJobs.AsNoTracking().Where(j => ids.Contains(j.Id)).Select(j => j.Id).ToListAsync(ct);
        return owners.Concat(jobs).ToHashSet(StringComparer.Ordinal);
    }
}
