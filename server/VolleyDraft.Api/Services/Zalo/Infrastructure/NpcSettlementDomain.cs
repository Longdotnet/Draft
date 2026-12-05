using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VolleyDraft.Api.Contracts;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

// The original settlement service owns fees, shared slots and cash accounting.
// The Dot supplies typed selections, never a website owner or Zalo identity.
internal sealed class NpcSettlementDomain(VolleyDraftDbContext db, NpcDotJob job,
    ZaloBridgeClient bridge, IConfiguration config, ZaloIntegrationService? integration)
{
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private SettlementService Service => new(db, bridge, new SettlementSummaryCardRenderer(),
        NullLogger<SettlementService>.Instance);

    internal async Task<NpcGroupActionResult> ExecuteAsync(string action, JsonElement args, long deadline, CancellationToken ct)
    {
        if (args.ValueKind != JsonValueKind.Object ||
            args.EnumerateObject().Any(p => p.Name != "session_id" &&
                (action == "create_settlement" ? p.Name != "amount_per_full_slot" : p.Name != "view")) ||
            !args.TryGetProperty("session_id", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { Length: > 0 and <= 100 } sessionId)
            return new("invalid");
        var session = await LoadSessionAsync(sessionId, ct);
        if (session is null) return new("rejected", Reason: "session_not_verified_in_group");

        var view = "payments";
        if (args.TryGetProperty("view", out var viewValue))
        {
            if (viewValue.ValueKind != JsonValueKind.String ||
                viewValue.GetString() is not ("payments" or "summary")) return new("invalid");
            view = viewValue.GetString()!;
        }

        if (action == "create_settlement")
        {
            if (!args.TryGetProperty("amount_per_full_slot", out var amountValue) ||
                amountValue.ValueKind != JsonValueKind.Number || !amountValue.TryGetDecimal(out var amount) ||
                amount <= 0m || amount > 9_999_999_999_999_999.99m || decimal.Round(amount, 2) != amount)
                return new("invalid", Reason: "invalid_amount");
            if (!await CanOperateAsync(session) || !await LiveAsync(deadline, ct))
                return new("forbidden", Reason: "settlement_operator_required");
            // Create is deliberately create-only. A second request cannot silently
            // reopen a closed book or overwrite money already recorded.
            if (await db.MatchSettlements.AsNoTracking().AnyAsync(s => s.SessionId == sessionId, ct))
                return new("rejected", Reason: "settlement_already_exists");
            var fresh = await LoadSessionAsync(sessionId, ct);
            if (fresh is null || !await CanOperateAsync(fresh) || !await LiveAsync(deadline, ct))
                return new("forbidden", Reason: "request_no_longer_authorized");
            var result = await Service.CreateAsync(fresh.AdminUserId, sessionId, new CreateSettlementRequest(amount), ct);
            if (!result.IsSuccess || result.Value is null) return new("rejected", Reason: result.Error);
            var saved = await Service.GetAsync(fresh.AdminUserId, sessionId, ct);
            if (!saved.IsSuccess || saved.Value is null || saved.Value.Id != result.Value.Id)
                return new("uncertain", Reason: "settlement_save_unverified");
            return new("ok", NpcDotRouting.Hash(action, job.Id), Data: JsonSerializer.SerializeToElement(new {
                applied = true, settlement_id = saved.Value.Id, session_id = sessionId,
                name = saved.Value.SessionName, amount_per_full_slot = saved.Value.AmountPerFullSlot,
                total_due = saved.Value.TotalDue, total_count = saved.Value.TotalCount,
                link = new ZaloSettlementDeepLinkBuilder(config).Build(sessionId)
            }));
        }

        if (action is not ("get_settlement" or "publish_settlement_card")) return new("invalid");
        // Same visibility as the existing Zalo payment roster and financial card.
        if (view == "summary" && !await CanOperateAsync(session))
            return new("forbidden", Reason: "settlement_operator_required");
        var response = await Service.GetAsync(session.AdminUserId, sessionId, ct);
        if (!response.IsSuccess || response.Value is null)
            return new("rejected", Reason: "settlement_not_found");
        var book = response.Value;
        if (action == "get_settlement")
        {
            if (view == "summary")
                return new("ok", Data: JsonSerializer.SerializeToElement(new {
                    session_id = sessionId, name = book.SessionName, closed = book.IsClosed,
                    amount_per_full_slot = book.AmountPerFullSlot, total_due = book.TotalDue,
                    total_collected = book.TotalCollected, total_received = book.TotalReceived,
                    remaining_amount = book.RemainingAmount, fund_applied_amount = book.FundAppliedAmount,
                    group_fund_balance = book.GroupFundBalance, paid_count = book.PaidCount,
                    total_count = book.TotalCount, link = new ZaloSettlementDeepLinkBuilder(config).Build(sessionId)
                }));
            return new("ok", Data: JsonSerializer.SerializeToElement(new {
                session_id = sessionId, name = book.SessionName, closed = book.IsClosed,
                paid_count = book.PaidCount, total_count = book.TotalCount,
                entries = book.Entries.Select(e => new { name = e.DisplayName, paid = e.IsPaid,
                    amount_due = e.AmountDue, actual_paid_amount = e.ActualPaidAmount })
            }));
        }

        var settlement = await db.MatchSettlements.AsNoTracking().Include(s => s.Entries)
            .SingleOrDefaultAsync(s => s.Id == book.Id && s.SessionId == sessionId, ct);
        if (settlement is null) return new("rejected", Reason: "settlement_not_found");
        var renderer = new SettlementSummaryCardRenderer();
        var card = view == "summary" ? renderer.Render(session, settlement, book.GroupFundBalance, book.FundAppliedAmount)
            : renderer.RenderPaymentRoster(session, settlement);
        var current = await LoadSessionAsync(sessionId, ct);
        if (current is null || (view == "summary" && !await CanOperateAsync(current)) || !await LiveAsync(deadline, ct))
            return new("forbidden", Reason: "request_no_longer_authorized");
        var send = await bridge.SendGroupMessageAsync(job.AccountId, job.ThreadId,
            view == "summary" ? $"Tổng kết sổ tiền • {session.Name}" : $"Danh sách đóng tiền • {session.Name}", [],
            idempotencyKey: $"npc-settlement-card:{job.Id}", imageBase64: Convert.ToBase64String(card),
            imageContentType: "image/png", imageFileName: "settlement.png");
        var delivered = send.Sent && !send.Mock && send.ImageDelivered == true &&
            Regex.IsMatch(send.MessageId ?? "", @"^[1-9]\d{0,159}$");
        return new(delivered ? "ok" : "uncertain", delivered ? NpcDotRouting.Hash(action, job.Id) : null,
            delivered ? null : "image_delivery_unconfirmed", JsonSerializer.SerializeToElement(new {
                session_id = sessionId, image_delivery_status = delivered ? "delivered" : "unconfirmed",
                provider_message_id = delivered ? send.MessageId : null
            }));
    }

    private Task<MatchSession?> LoadSessionAsync(string id, CancellationToken ct) =>
        db.MatchSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id && s.ZaloGroupId == job.ThreadId &&
            s.BotEnabled && s.ZaloConnection != null && s.ZaloConnection.AccountZaloId == job.AccountId &&
            s.ZaloConnection.Status == ZaloConnectionStatus.Connected && s.Status != SessionStatus.Cancelled, ct);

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
