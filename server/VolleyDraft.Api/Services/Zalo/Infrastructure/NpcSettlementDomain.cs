using System.Data;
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
    private const string PaymentKind = "settlement_payment";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private sealed record PaymentPlan(string EntryId, bool Paid, decimal Amount, string Fingerprint);
    private static string Fingerprint(SettlementResponse book, SettlementEntryResponse entry) =>
        NpcDotRouting.Hash(JsonSerializer.Serialize(new { book.Id, book.UpdatedAt, book.IsClosed,
            book.AmountPerFullSlot, book.TotalDueOverride, EntryId = entry.Id, EntryUpdatedAt = entry.UpdatedAt, entry.SlotFactor,
            entry.DisplayName, entry.IsPaid, entry.ActualPaidAmount, entry.AmountDue }));
    private SettlementService Service => new(db, bridge, new SettlementSummaryCardRenderer(),
        NullLogger<SettlementService>.Instance);

    internal async Task<NpcGroupActionResult> ExecuteAsync(string action, JsonElement args, long deadline, CancellationToken ct)
    {
        if (action == "commit_settlement_payment") return await CommitPaymentAsync(args, deadline, ct);
        if (args.ValueKind != JsonValueKind.Object ||
            args.EnumerateObject().Any(p => p.Name != "session_id" &&
                (action == "prepare_settlement_payment" ? p.Name is not ("entry_id" or "paid" or "amount_received") :
                 action == "create_settlement" ? p.Name != "amount_per_full_slot" : p.Name != "view")) ||
            !args.TryGetProperty("session_id", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { Length: > 0 and <= 100 } sessionId)
            return new("invalid");
        var session = await LoadSessionAsync(sessionId, ct);
        if (session is null) return new("rejected", Reason: "session_not_verified_in_group");
        if (action == "prepare_settlement_payment") return await PreparePaymentAsync(session, args, deadline, ct);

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
                entries = book.Entries.Select(e => new { entry_id = e.Id, name = e.DisplayName, paid = e.IsPaid,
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

    private async Task<NpcGroupActionResult> PreparePaymentAsync(MatchSession session, JsonElement args, long deadline, CancellationToken ct)
    {
        if (!args.TryGetProperty("entry_id", out var entryValue) || entryValue.ValueKind != JsonValueKind.String ||
            entryValue.GetString() is not { Length: > 0 and <= 100 } entryId ||
            !args.TryGetProperty("paid", out var paidValue) || paidValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !args.TryGetProperty("amount_received", out var amountValue) || amountValue.ValueKind != JsonValueKind.Number ||
            !amountValue.TryGetDecimal(out var amount) || amount < 0 || amount > 9_999_999_999_999_999.99m ||
            decimal.Truncate(amount) != amount)
            return new("invalid");
        var paid = paidValue.GetBoolean();
        if (!paid && amount != 0) return new("invalid", Reason: "unpaid_requires_zero");
        if (!await CanOperateAsync(session) || !await LiveAsync(deadline, ct))
            return new("forbidden", Reason: "settlement_operator_required");
        var response = await Service.GetAsync(session.AdminUserId, session.Id, ct);
        var book = response.Value;
        if (!response.IsSuccess || book is null || book.IsClosed) return new("rejected", Reason: "settlement_missing_or_closed");
        var entry = book.Entries.SingleOrDefault(e => e.Id == entryId);
        if (entry is null) return new("rejected", Reason: "entry_not_found");
        if (paid && amount < entry.AmountDue) return new("rejected", Reason: "amount_below_due");
        if (paid == entry.IsPaid && amount == entry.ActualPaidAmount) return new("rejected", Reason: "already_recorded");
        var plan = new PaymentPlan(entry.Id, paid, amount, Fingerprint(book, entry));
        var prompt = $"Cập nhật sổ tiền {session.Name}: {entry.DisplayName}\n"
            + $"Hiện tại: {(entry.IsPaid ? "đã đóng" : "chưa đóng")}, thực nhận {entry.ActualPaidAmount:N0}đ.\n"
            + $"Dự kiến: {(paid ? "đã đóng" : "chưa đóng")}, thực nhận {amount:N0}đ. Phải đóng {entry.AmountDue:N0}đ.\n"
            + "Chưa ghi sổ, không thực hiện chuyển tiền. Reply trực tiếp tin này bằng ‘đồng ý’ để áp dụng, hoặc ‘huỷ’. Hiệu lực 5 phút.";
        if (!await LiveAsync(deadline, ct)) return new("forbidden", Reason: "request_no_longer_authorized");
        return await new NpcDraftDomainWorkflow(db, job, bridge, integration, null).SendProposalAsync(
            PaymentKind, NpcDotRouting.Hash(PaymentKind, job.Id), session.Id,
            JsonSerializer.Serialize(plan, JsonOptions), Now + 300, prompt, deadline, ct);
    }

    private async Task<NpcGroupActionResult> CommitPaymentAsync(JsonElement args, long deadline, CancellationToken ct)
    {
        if (!NpcDraftDomainWorkflow.TryId(args, out var id)) return new("invalid");
        var workflow = new NpcDraftDomainWorkflow(db, job, bridge, integration, null);
        var row = await workflow.LoadAsync(id, ct);
        if (row is null || row.Kind != PaymentKind || row.ConfirmJobId != job.Id)
            return new("rejected", Reason: "actual_confirmation_required");
        var session = await LoadSessionAsync(row.SessionId, ct);
        if (session is null || !await CanOperateAsync(session) || !await LiveAsync(deadline, ct))
            return new("forbidden", Reason: "settlement_operator_required");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        row = await workflow.LoadAsync(id, ct);
        if (row is null || row.Kind != PaymentKind || row.ConfirmJobId != job.Id)
            return new("rejected", Reason: "actual_confirmation_required");
        if (row.Status == "applied" && row.ResultJson is not null)
            return JsonSerializer.Deserialize<NpcGroupActionResult>(row.ResultJson, JsonOptions) ?? new("uncertain");
        if (row.Status != "pending" || row.ExpiresAt <= Now) return new("rejected", Reason: "proposal_not_active");
        var plan = JsonSerializer.Deserialize<PaymentPlan>(row.PlanJson, JsonOptions);
        var fresh = await LoadSessionAsync(row.SessionId, ct);
        if (plan is null || fresh is null || !await CanOperateAsync(fresh) || !await LiveAsync(deadline, ct))
            return new("rejected", Reason: "request_no_longer_authorized");
        var response = await Service.GetAsync(fresh.AdminUserId, fresh.Id, ct);
        var book = response.Value;
        var entry = book?.Entries.SingleOrDefault(e => e.Id == plan.EntryId);
        if (!response.IsSuccess || book is null || book.IsClosed || entry is null ||
            Fingerprint(book, entry) != plan.Fingerprint)
            return new("rejected", Reason: "proposal_state_changed");
        if (await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftProposals" SET "Status"='applying' WHERE "Id"={id} AND "Status"='pending'
              AND "ConfirmJobId"={job.Id} AND "ExpiresAt">{Now};
            """, ct) != 1) return new("rejected", Reason: "proposal_not_active");
        var applied = await Service.UpdateEntryAsync(fresh.AdminUserId, fresh.Id, entry.Id,
            new UpdateSettlementEntryRequest(entry.SlotFactor, plan.Paid, plan.Amount), ct);
        if (!applied.IsSuccess || applied.Value is null) return new("rejected", Reason: applied.Error);
        var saved = await Service.GetAsync(fresh.AdminUserId, fresh.Id, ct);
        var actual = saved.Value?.Entries.SingleOrDefault(e => e.Id == entry.Id);
        if (!saved.IsSuccess || saved.Value is null || actual is null || actual.IsPaid != plan.Paid ||
            actual.ActualPaidAmount != plan.Amount || actual.SlotFactor != entry.SlotFactor)
            return new("uncertain", Reason: "settlement_save_unverified");
        var result = new NpcGroupActionResult("ok", id, Data: JsonSerializer.SerializeToElement(new {
            proposal_id = id, session_id = fresh.Id, entry_id = actual.Id, name = actual.DisplayName,
            applied = true, paid = actual.IsPaid, amount_due = actual.AmountDue, actual_paid_amount = actual.ActualPaidAmount,
            total_received = saved.Value.TotalReceived, paid_count = saved.Value.PaidCount }));
        var json = JsonSerializer.Serialize(result, JsonOptions);
        if (await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDraftProposals" SET "Status"='applied',"ResultJson"={json} WHERE "Id"={id} AND "Status"='applying';
            """, ct) != 1) return new("uncertain");
        await tx.CommitAsync(ct);
        return result;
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
