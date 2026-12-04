using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

// Conversation pins are immutable per job, including across a submit timeout
// and restart. Execution evidence comes from the existing provider receipts,
// never from the model's task draft or reply text.
internal static class NpcConversationContext
{
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int ContextSeconds = 900;
    internal sealed record ActionEvidence(string Action, string Status, string? ReceiptId, string PayloadHash);
    internal sealed record Pin(string? PreviousRequestId, string PreviousStatus, bool Continuation,
        ActionEvidence[] Actions, bool Legacy = false);
    private sealed record PriorJob(string Id, string? RequestId, string Status, string? LastError,
        string RouteFingerprint, long CreatedAt, int ReplyPart);
    private sealed record OrderRow(string? PreviousRequestId, int ContextResolved, string? PayloadJson, string? LeaseRequestId);
    private sealed record ActionRow(string Action, string PayloadHash, string Status, string? ResultJson);
    private sealed record PollRow(string PayloadHash, string Status, string? PollId);

    internal static async Task<Pin?> ReadPinAsync(VolleyDraftDbContext db, string jobId, CancellationToken ct)
    {
        var json = await db.Database.SqlQuery<string>($"""
            SELECT "PayloadJson" AS "Value" FROM "NpcDotConversationPins" WHERE "JobId"={jobId}
            """).SingleOrDefaultAsync(ct);
        return json is null ? null : JsonSerializer.Deserialize<Pin>(json, JsonOptions);
    }

    internal static async Task<Pin> ResolveAsync(VolleyDraftDbContext db, NpcDotJob job, bool continuation, CancellationToken ct)
    {
        var actorKey = NpcDotRouting.Hash(job.AccountId,job.ThreadId,job.SenderId);
        var order = await db.Database.SqlQuery<OrderRow>($"""
            SELECT o."PreviousRequestId",o."ContextResolved",p."PayloadJson",l."RequestId" AS "LeaseRequestId"
            FROM "NpcDotJobOrder" o
            LEFT JOIN "NpcDotConversationPins" p ON p."JobId"=o."JobId"
            LEFT JOIN "NpcDotConversationLeases" l ON l."ScopeKey"={actorKey}
                AND l."RouteFingerprint"={job.RouteFingerprint} AND l."ExpiresAt">{Now}
            WHERE o."JobId"={job.Id}
            """).SingleOrDefaultAsync(ct);
        if(order?.PayloadJson is not null)
            return JsonSerializer.Deserialize<Pin>(order.PayloadJson,JsonOptions)
                ??throw new InvalidOperationException("Conversation pin invalid");
        // Pre-upgrade, already pinned jobs may have reached the bridge. Keep
        // their exact previous wire payload, including absence of new fields.
        if (order?.ContextResolved == 1)
            return new(order.PreviousRequestId,"delivered",continuation,[],true);

        var lease = order?.LeaseRequestId;
        // Common path: no live lease, fresh explicit request. Persist the
        // absence of context so a retry cannot inherit a different turn.
        if(lease is null && !continuation && order is not null)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "NpcDotJobOrder" SET "PreviousRequestId"=NULL,"ContextResolved"=1
                WHERE "JobId"={job.Id} AND "ContextResolved"=0
                """,ct);
            return new(null,"delivered",false,[],true);
        }
        var prior = await db.Database.SqlQuery<PriorJob>($"""
            SELECT j."Id",j."RequestId",j."Status",j."LastError",j."RouteFingerprint",j."CreatedAt",j."ReplyPart"
            FROM "NpcDotJobOrder" current_order
            JOIN "NpcDotJobOrder" prior_order ON prior_order."ScopeKey"=current_order."ScopeKey"
                AND prior_order."Ordinal"<current_order."Ordinal"
            JOIN "NpcDotJobs" j ON j."Id"=prior_order."JobId"
            WHERE current_order."JobId"={job.Id} AND j."Scope"='group'
                AND j."AccountId"={job.AccountId} AND j."ThreadId"={job.ThreadId} AND j."SenderId"={job.SenderId}
                AND j."RouteFingerprint" NOT LIKE 'local:%' AND j."MessageId" NOT LIKE 'schedule:%'
            ORDER BY prior_order."Ordinal" DESC LIMIT 1
            """).SingleOrDefaultAsync(ct);
        string? previous = null;
        var status = "delivered";
        var actions = new List<ActionEvidence>();
        if (prior is not null && prior.RouteFingerprint==job.RouteFingerprint &&
            prior.RequestId is not null &&
            prior.Status is "done" or "failed" or "uncertain")
        {
            var delivered = prior.Status=="done" && prior.LastError is null && prior.ReplyPart>0;
            if (delivered && lease==prior.RequestId || !delivered && prior.CreatedAt > Now-ContextSeconds &&
                (lease==prior.RequestId || continuation))
            {
                previous=prior.RequestId;
                status=delivered?"delivered":prior.Status=="uncertain"?"uncertain":"failed";
                await ReadActionsAsync(db,prior.Id,actions,ct);
                // Carry the bounded verified outcome summary across long
                // tasks, even after the three-turn text window rolls over.
                // A fresh explicitly addressed task is a boundary.
                if(await ReadPinAsync(db,prior.Id,ct) is {Continuation:true} priorPin)
                    foreach(var old in priorPin.Actions)
                        if(!actions.Any(a=>a.Action==old.Action && a.PayloadHash==old.PayloadHash))
                            actions.Add(old);
            }
        }
        else if (prior is null && lease is not null)
            previous=lease; // migration compatibility: legacy leases remain scoped
        var pin = new Pin(previous,status,continuation,actions.OrderByDescending(a=>a.Status is "ok" or "created" or "uncertain").Take(30).ToArray());
        var payload = JsonSerializer.Serialize(pin,JsonOptions);
        await using var transaction=await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "NpcDotConversationPins" ("JobId","PayloadJson") VALUES ({job.Id},{payload})
            ON CONFLICT ("JobId") DO NOTHING
            """,ct);
        var saved=await ReadPinAsync(db,job.Id,ct)??throw new InvalidOperationException("Conversation pin missing");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NpcDotJobOrder" SET "PreviousRequestId"={saved.PreviousRequestId},"ContextResolved"=1
            WHERE "JobId"={job.Id} AND "ContextResolved"=0
            """,ct);
        await transaction.CommitAsync(ct);
        return saved;
    }

    private static async Task ReadActionsAsync(VolleyDraftDbContext db,string jobId,List<ActionEvidence> actions,CancellationToken ct)
    {
        var poll=await db.Database.SqlQuery<PollRow>($"""
            SELECT "PayloadHash","Status","PollId" FROM "NpcDotPollReceipts" WHERE "JobId"={jobId}
            """).SingleOrDefaultAsync(ct);
        if(poll is not null)
        {
            var valid=poll.Status=="created"&&Regex.IsMatch(poll.PollId??"",@"^[1-9]\d{0,30}$");
            actions.Add(new("create_poll",valid?"created":poll.Status.StartsWith("rejected",StringComparison.Ordinal)?"rejected":"uncertain",
                valid?poll.PollId:null,poll.PayloadHash));
        }
        var rows=await db.Database.SqlQuery<ActionRow>($"""
            SELECT "Action","PayloadHash","Status","ResultJson" FROM "NpcDotActionReceipts"
            WHERE "JobId"={jobId} ORDER BY "Action"
            """).ToListAsync(ct);
        foreach(var row in rows)
        {
            string? receipt=null;
            var status=row.Status is "rejected" or "invalid" or "unavailable"?row.Status:"uncertain";
            if(row.Status=="ok" && row.ResultJson is not null)
            {
                try
                {
                    var result=JsonSerializer.Deserialize<NpcGroupActionResult>(row.ResultJson,JsonOptions);
                    if(result?.Status=="ok"&&Regex.IsMatch(result.ReceiptId??"",@"^(?:[1-9]\d{0,159}|[a-f0-9]{64})$"))
                    { status="ok";receipt=result.ReceiptId; }
                }
                catch(JsonException) { /* malformed evidence is uncertain */ }
            }
            actions.Add(new(row.Action,status,receipt,row.PayloadHash));
        }
    }

    internal static void AddMetadata(Pin pin,Dictionary<string,object> metadata)
    {
        if(string.IsNullOrEmpty(pin.PreviousRequestId))return;
        metadata["previous_request_id"]=pin.PreviousRequestId;
        if(pin.Legacy)return;
        metadata["previous_turn_status"]=pin.PreviousStatus;
        if(pin.Actions.Length>0)
            metadata["previous_actions"]=pin.Actions.Select(a=>{
                var result=new Dictionary<string,string>{{"action",a.Action},{"status",a.Status}};
                if(a.ReceiptId is not null)result["receipt_id"]=a.ReceiptId;
                return result;
            }).ToArray();
    }

    internal static async Task<ActionEvidence?> BlockedMutationAsync(VolleyDraftDbContext db,string jobId,
        string action,string payloadHash,CancellationToken ct)
    {
        var pin=await ReadPinAsync(db,jobId,ct);
        if(pin is null || !pin.Continuation)return null;
        // Creation changes need an explicitly new request. Other actions may
        // be corrected with a new payload, but an unknown outcome is not retried.
        var creation=action is "create_poll" or "create_reminder" or "create_schedule";
        return pin.Actions.FirstOrDefault(a=>a.Action==action &&
            (a.Status=="uncertain" || (a.Status is "ok" or "created") && (creation || a.PayloadHash==payloadHash)));
    }

    internal static async Task SavePhaseAsync(VolleyDraftDbContext db,string jobId,JsonElement response,CancellationToken ct)
    {
        if(!response.TryGetProperty("conversation_state",out var state) || state.ValueKind!=JsonValueKind.Object ||
            !state.TryGetProperty("phase",out var phaseValue) || phaseValue.ValueKind!=JsonValueKind.String)return;
        var phase=phaseValue.GetString();
        if(phase is not ("awaiting_input" or "awaiting_confirmation" or "in_progress" or "partial" or "completed" or "cancelled" or "failed"))return;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "NpcDotConversationTurnState" ("JobId","Phase") VALUES ({jobId},{phase})
            ON CONFLICT ("JobId") DO NOTHING
            """,ct);
    }

}
