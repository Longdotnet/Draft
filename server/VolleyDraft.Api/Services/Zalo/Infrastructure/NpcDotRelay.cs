using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

/// <summary>Application-side queue for the tested dots-bridge HTTP contract.
/// It never uses the volleyball AI gateway or its conversation memory.</summary>
public sealed class NpcDotRelay(
    VolleyDraftDbContext db, IConfiguration configuration, ZaloCredentialProtector protector,
    IHttpClientFactory clients, ZaloBridgeClient zalo, NpcDotSchema schema, NpcDotWake wake, ILogger<NpcDotRelay> logger)
{
    private const int LeaseSeconds = 180;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private bool PerformanceV2 => configuration.GetValue("NpcDot:PerformanceV2", true);

    private async Task<NpcDotAccess.PermissionDirectory?> ReadAdminMemberNamesAsync(NpcDotJob job, string command, CancellationToken ct)
    {
        if (job.Scope != "group" || !NpcDotRouting.IsOwner(configuration, job.AccountId, job.SenderId) ||
            !(command.StartsWith("/npc grant ", StringComparison.Ordinal) ||
              command.StartsWith("/npc revoke ", StringComparison.Ordinal) || command.StartsWith("/npc permissions",StringComparison.Ordinal) ||
              command.StartsWith("/npc leaders ",StringComparison.Ordinal))) return null;
        try
        {
            var result=await zalo.ExecuteNpcGroupActionAsync(job.AccountId,job.ThreadId,job.SenderId,job.MessageId,
                "permission_directory",JsonSerializer.SerializeToElement(new{}),true,Now+45,ct);
            if(result.Status!="ok"||result.Data is not JsonElement data)return null;
            return new(data.GetProperty("members").EnumerateArray().ToDictionary(x=>x.GetProperty("uid").GetString()!,
                x=>x.GetProperty("name").GetString()??"",StringComparer.Ordinal),
                data.GetProperty("complete").GetBoolean(),data.GetProperty("leaders").EnumerateArray().Select(x=>x.GetString()!).ToArray(),
                data.GetProperty("rolesVerified").GetBoolean());
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("NPC member names unavailable: {Kind}", ex.GetType().Name);
            return null;
        }
    }

    public async Task<bool> EnqueueAsync(NpcDotEvent incoming, CancellationToken ct)
    {
        if (!NpcDotRouting.ValidText(incoming.Text) || !NpcDotRouting.Enabled(configuration)) return false;
        if (incoming.AdminCommand && (incoming.Scope != "group" || incoming.ImageUrl is not null ||
            !NpcDotRouting.IsOwner(configuration, incoming.AccountId, incoming.SenderId) ||
            !NpcDotAccess.IsCommand(incoming.Text))) return false;
        if (incoming.ImageUrl is not null && (!NpcDotRouting.ValidImageUrl(incoming.ImageUrl) ||
            (incoming.Scope != "private" && !(incoming.Scope == "group" && NpcDotRouting.GroupOnly(configuration))))) return false;
        // DM management remains local. Do not retain old personal photo URLs
        // or conversation text in newly created group-only jobs.
        if (incoming.Scope == "private" && NpcDotRouting.GroupOnly(configuration) &&
            (incoming.ImageUrl is not null || !NpcDotAccess.IsCommand(incoming.Text)))
            incoming = incoming with { Text = "NPC hiện phục vụ group; nhắn /npc permissions để kiểm tra quyền.", ImageUrl = null };
        if (!await IsConnectedAsync(incoming.AccountId, ct)) return false;
        await schema.EnsureAsync(db, ct);
        var access = await new NpcDotAccess(db, configuration).ResolveAsync(incoming, ct);
        if (access is null) return false;
        string? previousRequestId = null;
        if (incoming.Continuation)
        {
            if (incoming.Scope != "group" || incoming.AdminCommand || incoming.ImageUrl is not null ||
                access.Route.Channel != "npc-group" || !NpcDotRouting.GroupOnly(configuration) ||
                !configuration.GetValue("NpcDot:ConversationEnabled", true)) return false;
            var key = NpcDotRouting.Hash(incoming.AccountId, incoming.ThreadId, incoming.SenderId);
            previousRequestId = await db.Database.SqlQuery<string>($"""
                SELECT "RequestId" AS "Value" FROM "NpcDotConversationLeases"
                WHERE "ScopeKey"={key} AND "RouteFingerprint"={access.Fingerprint} AND "ExpiresAt">{Now}
                """).SingleOrDefaultAsync(ct);
            // A second addressed follow-up may arrive before the first reply.
            // Accept only if this same actor already has an active remote turn;
            // its actual context is resolved at submit time after ordered delivery.
            if (previousRequestId is null && !await db.NpcDotJobs.AsNoTracking().AnyAsync(x=>
                x.Scope=="group" && x.AccountId==incoming.AccountId && x.ThreadId==incoming.ThreadId &&
                x.SenderId==incoming.SenderId && x.RouteFingerprint==access.Fingerprint &&
                (x.Status=="queued"||x.Status=="waiting"||x.Status=="ready"||x.Status=="sending") && x.ExpiresAt>Now,ct)) return false;
        }
        var id = NpcDotRouting.Hash(incoming.Scope, incoming.AccountId, incoming.ThreadId, incoming.SenderId, incoming.MessageId);
        var textHash = incoming.AdminCommand ? NpcDotRouting.Hash("admin", incoming.Text) :
            incoming.ImageUrl is null ? NpcDotRouting.Hash(incoming.Text) : NpcDotRouting.Hash(incoming.Text, incoming.ImageUrl);
        // Keep old text jobs readable; new photo jobs store their URL inside the encrypted payload.
        var contextFollow=incoming.ContextFollow && incoming.Scope=="group" && access.Route.Channel=="npc-group" &&
            NpcDotRouting.GroupOnly(configuration) && !incoming.AdminCommand;
        var cipher = protector.Protect(incoming.AdminCommand ? "\0npc-admin:" + incoming.Text :
            incoming.ImageUrl is null && (incoming.Continuation || contextFollow) ? "\0npc-follow:" +
                JsonSerializer.Serialize(new FollowInput(incoming.Text, previousRequestId ?? "",contextFollow && !incoming.Continuation)) :
            incoming.ImageUrl is null ? incoming.Text :
            "\0npc-photo:" + JsonSerializer.Serialize(new PhotoInput(incoming.Text, incoming.ImageUrl,contextFollow)));
        var now = Now;
        var ordered = incoming.Scope=="group" && access.Route.Channel=="npc-group" && NpcDotRouting.GroupOnly(configuration);
        await using var orderTx = ordered && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "NpcDotJobs" ("Id","Scope","AccountId","ThreadId","SenderId","MessageId",
                "RouteFingerprint","TextFingerprint","TextCipher","Status","CreatedAt","ExpiresAt",
                "NextAt","LeaseUntil","Attempts","ReplyPart")
            VALUES ({id},{incoming.Scope},{incoming.AccountId},{incoming.ThreadId},{incoming.SenderId},
                {incoming.MessageId},{access.Fingerprint},{textHash},{cipher},'queued',{now},{now + 7200},
                {now},0,0,0)
            ON CONFLICT ("Id") DO NOTHING;
            """, ct);
        if(ordered && inserted==1)
            await NpcDotSchema.RecordActorOrderAsync(db,id,incoming.AccountId,incoming.ThreadId,incoming.SenderId,ct);
        var accepted = await db.NpcDotJobs.AsNoTracking().AnyAsync(x =>
            x.Id == id && x.TextFingerprint == textHash && x.RouteFingerprint == access.Fingerprint, ct);
        if(orderTx is not null) await orderTx.CommitAsync(ct);
        if (accepted && inserted == 1)
        {
            Trace(id, null, "enqueued");
            if (PerformanceV2) wake.Signal();
        }
        return accepted;
    }

    public async Task<bool> RunOneAsync(CancellationToken ct, bool remoteOnly = false)
    {
        if (!NpcDotRouting.Enabled(configuration)) return false;
        await schema.EnsureAsync(db, ct);
        var now = Now;
        if (PerformanceV2 && wake.TakeRefresh())
        {
            // Hints cannot change the route, lease, error backoff or durable state.
            // Only the configured loopback host publishes these notifications.
            var refreshScope = NpcDotRouting.GroupOnly(configuration) ? "group" : "private";
            await db.NpcDotJobs.Where(x => x.Scope == refreshScope && x.Status == "waiting" &&
                    x.NextAt > now && x.LeaseUntil <= now && x.LastError == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextAt, now), ct);
        }
        // The primary worker owns maintenance and all outgoing Zalo sends/local commands.
        // Auxiliary workers only advance independent group AI submit/read jobs.
        if (!remoteOnly)
        {
            // A remote send may have succeeded immediately before a crash. Never blindly
            // send that part again: provider-level exactly-once is not guaranteed.
            await db.NpcDotJobs.Where(x => x.Status == "sending" && x.LeaseUntil <= now)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "uncertain")
                    .SetProperty(x => x.LastError, "send_outcome_unknown")
                    .SetProperty(x => x.TextCipher, (string?)null).SetProperty(x => x.ReplyCipher, (string?)null)
                    .SetProperty(x => x.LeaseToken, (string?)null), ct);
            await db.NpcDotJobs.Where(x => (x.Status == "queued" || x.Status == "waiting" || x.Status == "ready") &&
                x.ExpiresAt <= now && x.LeaseUntil <= now)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "failed")
                    .SetProperty(x => x.LastError, "request_expired")
                    .SetProperty(x => x.TextCipher, (string?)null).SetProperty(x => x.ReplyCipher, (string?)null), ct);
            await db.NpcDotJobs.Where(x => (x.Status == "done" || x.Status == "failed" || x.Status == "uncertain") &&
                x.CreatedAt < now - 7 * 86400).ExecuteDeleteAsync(ct);
        }

        // Serialize only turns from the same actor in the same group, never
        // the whole group. New jobs have a durable actor-local ordinal.
        var orderedJobs=NpcDotRouting.GroupOnly(configuration)
            ? db.NpcDotJobs.FromSqlRaw("""
                SELECT j.* FROM "NpcDotJobs" j
                LEFT JOIN "NpcDotJobOrder" o ON o."JobId"=j."Id"
                WHERE o."JobId" IS NULL OR NOT EXISTS (
                    SELECT 1 FROM "NpcDotJobOrder" prior
                    JOIN "NpcDotJobs" p ON p."Id"=prior."JobId"
                    WHERE prior."ScopeKey"=o."ScopeKey" AND prior."Ordinal"<o."Ordinal"
                    AND p."Status" IN ('queued','waiting','ready','sending'))
                """)
            : db.NpcDotJobs.AsQueryable();
        var due = orderedJobs.AsNoTracking()
            .Where(x => (x.Status == "queued" || x.Status == "waiting" || x.Status == "ready") &&
                x.NextAt <= now && x.LeaseUntil <= now && x.ExpiresAt > now);
        if (remoteOnly)
            due = due.Where(x => x.Scope == "group" && x.Status != "ready" && !x.RouteFingerprint.StartsWith("local:"));
        var job = await due.OrderBy(x => x.NextAt).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
        if (job is null) return false;
        var token = Guid.NewGuid().ToString("n");
        if (await db.NpcDotJobs.Where(x => x.Id == job.Id && x.Status == job.Status && x.LeaseUntil <= now &&
                x.NextAt <= now && x.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseToken, token)
                .SetProperty(x => x.LeaseUntil, now + LeaseSeconds), ct) != 1) return true;
        job.LeaseToken = token;
        job.LeaseUntil = now + LeaseSeconds;
        if (PerformanceV2 && NpcDotRouting.GroupOnly(configuration)) wake.Signal();

        try
        {
            // The local pilot never sends data to either Dot. Its route can be
            // reconstructed after TextCipher is cleared for final delivery.
            var localCandidate = job.Scope == "group" && job.RouteFingerprint.StartsWith("local:", StringComparison.Ordinal);
            var incoming = new NpcDotEvent(job.Scope, job.AccountId, job.ThreadId,
                job.SenderId, job.MessageId, localCandidate ? "/npc ping" : "");
            var accessService = new NpcDotAccess(db, configuration);
            var access = await accessService.ResolveAsync(incoming, ct);
            var route = access?.Route;
            if (route is null || access!.Fingerprint != job.RouteFingerprint || !await IsConnectedAsync(job.AccountId, ct))
                Finish(job, "failed", "route_revoked_or_changed");
            else if (job.Status == "queued")
            {
                var stored = protector.Unprotect(job.TextCipher!);
                if (route.Channel == NpcDotRouting.LocalGroupChannel)
                {
                    var result = stored.Equals("/npc ping", StringComparison.OrdinalIgnoreCase)
                        ? "NPC group pilot: OK. Quyền hiện tại: " + access!.Role +
                          ". Đã xác thực UID và nhóm nhận. Đây là kiểm tra backend; chưa gọi AI nhóm."
                        : stored.StartsWith("\0npc-admin:", StringComparison.Ordinal)
                            ? await accessService.ExecuteCommandAsync(job.AccountId, job.SenderId, job.Scope,
                                job.ThreadId, job.Id, stored[11..], ct,
                                directory:await ReadAdminMemberNamesAsync(job, stored[11..], ct))
                            : "NPC đã nhận yêu cầu, nhưng Dot dành cho group chưa được kết nối. Mình không chuyển sang AI khác.";
                    job.ReplyCipher = protector.Protect(result);
                    job.TextCipher = null;
                    job.Status = "ready";
                    job.NextAt = Now;
                    job.Attempts = 0;
                    job.LastError = stored.Equals("/npc ping", StringComparison.OrdinalIgnoreCase) ||
                        stored.StartsWith("\0npc-admin:", StringComparison.Ordinal) ? null : "group_dot_not_configured";
                }
                else if (route.Channel == NpcDotRouting.LocalPrivateChannel ||
                    job.Scope == "private" && NpcDotAccess.IsCommand(stored))
                {
                    var result = NpcDotAccess.IsCommand(stored)
                        ? await accessService.ExecuteCommandAsync(job.AccountId,
                            job.SenderId, job.Scope, job.ThreadId, job.Id, stored, ct)
                        : "NPC hiện phục vụ group. Bạn vẫn có thể quản trị quyền tại đây.";
                    job.ReplyCipher = protector.Protect(result);
                    job.TextCipher = null;
                    job.Status = "ready";
                    job.NextAt = Now;
                    job.Attempts = 0;
                    job.LastError = null;
                }
                else if (job.Scope == "group" && NpcDotRouting.StrictGroup(configuration) && GroupDeadlineReached(job))
                    ReadyFailure(job, "dot_group_deadline", "NPC chưa nhận được phản hồi từ Dot nhóm. Mình không chuyển sang AI khác.");
                else
                {
                var photo = (job.Scope == "private" || NpcDotRouting.GroupOnly(configuration)) && stored.StartsWith("\0npc-photo:", StringComparison.Ordinal)
                    ? JsonSerializer.Deserialize<PhotoInput>(stored[11..]) : null;
                var follow = job.Scope == "group" && stored.StartsWith("\0npc-follow:", StringComparison.Ordinal)
                    ? JsonSerializer.Deserialize<FollowInput>(stored[12..]) : null;
                var metadata = new Dictionary<string, object> { ["source"] = job.Scope == "group" ? "zalo-group" : "zalo-private" };
                if (job.Scope == "group")
                {
                    metadata["group_scope"] = NpcDotRouting.Hash(job.AccountId, job.ThreadId);
                    metadata["actor_role"] = access!.Role;
                    metadata["actor_scope"] = NpcDotRouting.Hash(job.AccountId, job.ThreadId, job.SenderId);
                    if(NpcDotRouting.GroupOnly(configuration) && configuration.GetValue("NpcDot:ConversationEnabled",true) &&
                        !job.MessageId.StartsWith("schedule:",StringComparison.Ordinal))
                    {
                        var pin=await NpcConversationContext.ResolveAsync(db,job,follow is not null || photo?.ContextFollow==true,ct);
                        NpcConversationContext.AddMetadata(pin,metadata);
                        if(follow is not null && !follow.ExplicitFollow && string.IsNullOrEmpty(pin.PreviousRequestId) && !pin.Legacy)
                            ReadyFailure(job,"conversation_context_unavailable",
                                "Lượt trước chưa có ngữ cảnh xác nhận. Bạn gửi lại yêu cầu cụ thể hoặc reply tin của Bott nhé.");
                    }
                    if(job.MessageId.StartsWith("schedule:",StringComparison.Ordinal))metadata["scheduled_task"]=true;
                    else if(configuration.GetValue("NpcDot:DraftDomainWritesEnabled",false))
                        await NpcDraftDomainWorkflow.AddBoundMetadataAsync(db,job,metadata,ct);
                }
                if (job.Status=="queued")
                {
                if (photo is not null) metadata["image_url"] = photo.ImageUrl;
                using var request = Request(route, HttpMethod.Post, "api/messages");
                request.Content = JsonContent.Create(new
                {
                    text = follow?.Text ?? photo?.Text ?? stored,
                    channel = route.Channel,
                    subscription_id = route.SubscriptionId,
                    idempotency_key = job.Id,
                    metadata
                });
                using var client = clients.CreateClient("NpcDotBridge");
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(25));
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestTimeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    var code = (int)response.StatusCode;
                    if (job.Scope == "group" && NpcDotRouting.StrictGroup(configuration) && code is 401 or 403 or 404 or 409 or 422)
                        ReadyFailure(job, "bridge_submit_" + code, "NPC chưa thể kết nối Dot nhóm. Mình không chuyển sang AI khác.");
                    else Retry(job, "bridge_submit_" + code);
                }
                else
                {
                    var value = await ReadResponseAsync(response, requestTimeout.Token);
                    ValidateResponse(value, route, null);
                    job.RequestId = value.GetProperty("request_id").GetString();
                    job.TextCipher = null;
                    job.Status = "waiting";
                    job.Attempts = 0;
                    job.LastError = null;
                    job.NextAt = PerformanceV2 ? Now : Now + 3;
                    Trace(job.Id, job.RequestId, "submitted");
                }
                }
                }
            }
            else if (job.Status == "waiting")
            {
                var finalProbe=job.Scope=="group"&&NpcDotRouting.StrictGroup(configuration)&&GroupDeadlineReached(job);
                // Only the embedded group bridge supplies authoritative reply
                // commit timestamps. Reconcile once, not a new model request.
                if (finalProbe && (!NpcDotRouting.GroupOnly(configuration)||Now>job.CreatedAt+GroupDeadlineSeconds+60))
                    await ReadyDeadlineAsync(job,ct);
                else
                {
                using var request = Request(route, HttpMethod.Get, "api/messages/" + Uri.EscapeDataString(job.RequestId!));
                using var client = clients.CreateClient("NpcDotBridge");
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(finalProbe?3:25));
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestTimeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    var code = (int)response.StatusCode;
                    if(finalProbe)await ReadyDeadlineAsync(job,ct);
                    else if (job.Scope == "group" && NpcDotRouting.StrictGroup(configuration) && code is 401 or 403 or 404 or 409 or 422)
                        ReadyFailure(job, "bridge_poll_" + code, "NPC không thể đọc phản hồi của Dot nhóm. Mình không chuyển sang AI khác.");
                    else Retry(job, "bridge_poll_" + code);
                }
                else
                {
                    var value = await ReadResponseAsync(response, requestTimeout.Token);
                    ValidateResponse(value, route, job.RequestId);
                    var replyStatus = value.GetProperty("reply_status").GetString();
                    var deliveryStatus = value.GetProperty("delivery_status").GetString();
                    var deadlineReached=job.Scope=="group"&&NpcDotRouting.StrictGroup(configuration)&&GroupDeadlineReached(job);
                    var committedInTime=deadlineReached&&NpcDotRouting.GroupOnly(configuration)&&
                        Now<=job.CreatedAt+GroupDeadlineSeconds+60&&replyStatus=="replied"&&
                        value.TryGetProperty("replied_at",out var stamp)&&stamp.ValueKind==JsonValueKind.String&&
                        stamp.TryGetDateTimeOffset(out var repliedAt)&&
                        repliedAt.ToUnixTimeSeconds()>=job.CreatedAt&&repliedAt.ToUnixTimeSeconds()<job.CreatedAt+GroupDeadlineSeconds;
                    if (deadlineReached&&!committedInTime)
                        await ReadyDeadlineAsync(job,ct);
                    else if (replyStatus == "replied")
                    {
                        var reply = value.GetProperty("reply").GetString();
                        if (string.IsNullOrWhiteSpace(reply) || reply.Length > (job.Scope == "private" || NpcDotRouting.GroupOnly(configuration) ? 250000 : 64000))
                            Finish(job, "failed", "invalid_reply");
                        else
                        {
                            if(job.Scope=="group" && NpcDotRouting.GroupOnly(configuration) &&
                                !job.MessageId.StartsWith("schedule:",StringComparison.Ordinal))
                                await NpcConversationContext.SavePhaseAsync(db,job.Id,value,ct);
                            // Decide once before persisting the reply plan. Restarts/retries
                            // must not change the number or order of outgoing parts.
                            var planned = PlanExpressiveReply(reply, job.AccountId, job.ThreadId,
                                job.Scope, job.Id, configuration, DateTimeOffset.UtcNow);
                            if (job.Scope == "group" && NpcDotRouting.GroupOnly(configuration) &&
                                configuration.GetValue("NpcDot:ChatBubblesEnabled", true) &&
                                !job.MessageId.StartsWith("schedule:", StringComparison.Ordinal) &&
                                !planned.StartsWith("\0", StringComparison.Ordinal))
                                planned = ChatBubblesPrefix + planned;
                            job.ReplyCipher = protector.Protect(planned);
                            job.Status = "ready";
                            job.NextAt = Now;
                            job.Attempts = 0;
                            job.LastError = null;
                            Trace(job.Id, job.RequestId, "reply_observed");
                            if(committedInTime)Trace(job.Id,job.RequestId,"reply_reconciled_after_deadline");
                        }
                    }
                    else if (replyStatus is "expired" or "cancelled" || deliveryStatus is "failed" or "cancelled")
                    {
                        if (job.Scope == "group" && NpcDotRouting.StrictGroup(configuration) &&
                            replyStatus != "cancelled" && deliveryStatus != "cancelled")
                            ReadyFailure(job, "dot_request_inactive", "Dot nhóm không hoàn thành yêu cầu. Mình không chuyển sang AI khác.");
                        else Finish(job, "failed", "dot_request_inactive");
                    }
                    else
                    {
                        job.NextAt = Now + 5;
                        job.Attempts = 0;
                        job.LastError = null;
                        if (PerformanceV2 && job.Scope == "private" &&
                            configuration.GetValue("NpcDot:ProgressEnabled", true))
                            await TrySendNoticeAsync(job, route, token, ct);
                    }
                }
                }
            }
            else
            {
                var reply = protector.Unprotect(job.ReplyCipher!);
                var scheduled=job.MessageId.StartsWith("schedule:",StringComparison.Ordinal);
                if(scheduled && reply.StartsWith("\0",StringComparison.Ordinal))reply="Tác vụ định kỳ chỉ được gửi kết quả văn bản.";
                var parts = SplitNpcReply(reply, job.Scope == "private", job.Scope == "group" && NpcDotRouting.GroupOnly(configuration) && !scheduled);
                if (job.ReplyPart >= parts.Count) Finish(job, "done", job.LastError);
                else
                {
                    // Commit the send intent before invoking the provider. The job is
                    // fenced by its token; a different worker cannot replay it.
                    var sending = await db.NpcDotJobs.Where(x => x.Id == job.Id && x.Status == "ready" &&
                            x.LeaseToken == token && x.LeaseUntil > Now)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "sending"), ct);
                    if (sending != 1) return true;
                    job.Status = "sending";
                    var idempotency = $"npc-dot:{job.Id}:{job.ReplyPart}";
                    var part = parts[job.ReplyPart];
                    BridgeSendMessageResponse sent;
                    if (part.StickerReaction is not null)
                    {
                        var encrypted = await db.ZaloConnections.AsNoTracking()
                            .Where(x => x.AccountZaloId == job.AccountId && x.Status == ZaloConnectionStatus.Connected)
                            .OrderByDescending(x => x.UpdatedAt).Select(x => x.EncryptedCredentials).FirstAsync(ct);
                        using var credentials = JsonDocument.Parse(protector.Unprotect(encrypted));
                        sent = await zalo.SendNpcStickerAsync(job.Scope, job.AccountId, job.ThreadId,
                            part.StickerReaction, credentials.RootElement, idempotency, ct);
                    }
                    else if (job.Scope == "group" && NpcDotRouting.GroupOnly(configuration) && part.QuoteOriginal)
                    {
                        var result=await zalo.SendNpcQuoteAsync(job.AccountId,job.ThreadId,job.SenderId,job.MessageId,
                            part.Text,job.CreatedAt+GroupDeadlineSeconds,ct);
                        if(result.Status=="rejected")
                        {
                            job.LastError="quote_unavailable";
                            sent=await zalo.SendNpcGroupMessageAsync(job.AccountId,job.ThreadId,
                                "Không thể trả lời trích dẫn tin nhắn gốc. "+part.Text,idempotency,job.MessageId);
                        }
                        else
                        {
                            sent=new BridgeSendMessageResponse(result.Status=="ok",false,result.ReceiptId);
                            if(sent.Sent)Trace(job.Id,job.RequestId,"zalo_quote_delivered");
                        }
                    }
                    else if (job.Scope == "group" && NpcDotRouting.GroupOnly(configuration) && (part.ImageSource is not null || part.MentionNames is not null))
                    {
                        sent = await zalo.SendNpcRichGroupMessageAsync(job.AccountId, job.ThreadId, job.SenderId,
                            part.Text, idempotency, part.ImageSource, part.MentionNames,
                            access!.Role is "super_admin" or "admin", job.CreatedAt + GroupDeadlineSeconds, job.MessageId, ct);
                    }
                    else sent = job.Scope == "private"
                        ? await zalo.SendNpcPrivateMessageAsync(job.AccountId, job.ThreadId, part.Text, idempotency, ct, part.ImageSource)
                        : await zalo.SendNpcGroupMessageAsync(job.AccountId, job.ThreadId, part.Text, idempotency, job.MessageId);
                    if (!sent.Sent || sent.Mock || string.IsNullOrWhiteSpace(sent.MessageId))
                        Finish(job, "uncertain", "provider_receipt_missing");
                    else
                    {
                        job.ReplyPart++;
                        Trace(job.Id, job.RequestId, "zalo_part_delivered");
                        if (part.StickerReaction is not null) Trace(job.Id, job.RequestId, "zalo_sticker_delivered");
                        if (part.ImageSource is not null)
                            Trace(job.Id, job.RequestId, sent.ImageDelivered == true ? "zalo_image_delivered" : "zalo_image_fallback_or_unverified");
                        if (part.MentionNames is not null)
                            Trace(job.Id, job.RequestId, sent.MentionDelivered == true ? "zalo_mention_delivered" : "zalo_mention_rejected");
                        if (job.Scope == "group" && (part.ImageSource is not null && sent.ImageDelivered != true ||
                            part.MentionNames is not null && sent.MentionDelivered != true)) job.LastError = "rich_reply_not_delivered";
                        if (job.ReplyPart >= parts.Count) Finish(job, "done", job.LastError);
                        else { job.Status = "ready"; job.NextAt = Now; }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            if (job.Status == "sending") Finish(job, "uncertain", "send_outcome_unknown");
            else if(job.Status=="waiting"&&job.Scope=="group"&&NpcDotRouting.StrictGroup(configuration)&&GroupDeadlineReached(job))
                await ReadyDeadlineAsync(job,ct);
            else Retry(job, "bridge_or_storage_unavailable");
            logger.LogWarning("NPC Dot job {JobId} encountered {FailureCode}", job.Id, job.LastError);
        }

        if (job.Scope == "group" && NpcDotRouting.StrictGroup(configuration) &&
            job.Status is "queued" or "waiting")
            job.NextAt = Math.Min(job.NextAt, job.CreatedAt + GroupDeadlineSeconds);

        // Record the scoped previous turn before exposing terminal status to
        // another worker. This prevents a queued same-actor turn racing ahead
        // of its context. A failed context write never replays the provider send.
        if(job.Status is "done" or "failed" or "uncertain" && job.Scope=="group" &&
            NpcDotRouting.GroupOnly(configuration) &&
            configuration.GetValue("NpcDot:ConversationEnabled",true) &&
            !job.MessageId.StartsWith("schedule:",StringComparison.Ordinal) &&
            !job.RouteFingerprint.StartsWith("local:",StringComparison.Ordinal))
        {
            try
            {
                var scopeKey=NpcDotRouting.Hash(job.AccountId,job.ThreadId,job.SenderId);
                if(job.RequestId is null)
                {
                    // An unsubmitted newer turn invalidates an older lease;
                    // the next ambiguous follow-up must not revive stale work.
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        DELETE FROM "NpcDotConversationLeases" WHERE "ScopeKey"={scopeKey}
                          AND "RouteFingerprint"={job.RouteFingerprint}
                          AND EXISTS(SELECT 1 FROM "NpcDotJobs" WHERE "Id"={job.Id} AND "LeaseToken"={token})
                        """,ct);
                }
                else
                {
                var expiry=Now+Math.Clamp(configuration.GetValue("NpcDot:ConversationSeconds",180),30,600);
                var taskExpiry=Now+Math.Clamp(configuration.GetValue("NpcDot:TaskConversationSeconds",900),30,900);
                var delivered=job.Status=="done" && job.LastError is null && job.ReplyPart>0;
                var stamp=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "NpcDotConversationLeases" ("ScopeKey","RouteFingerprint","RequestId","CreatedAt","ExpiresAt")
                    SELECT {scopeKey},{job.RouteFingerprint},{job.RequestId},{stamp},
                        CASE WHEN {delivered} AND EXISTS(SELECT 1 FROM "NpcDotConversationTurnState"
                            WHERE "JobId"={job.Id} AND "Phase" IN ('awaiting_input','awaiting_confirmation','in_progress','partial'))
                            THEN {taskExpiry} ELSE {expiry} END
                    WHERE EXISTS(SELECT 1 FROM "NpcDotJobs" WHERE "Id"={job.Id} AND "LeaseToken"={token})
                    ON CONFLICT ("ScopeKey") DO UPDATE SET "RouteFingerprint"=excluded."RouteFingerprint",
                        "RequestId"=excluded."RequestId","CreatedAt"=excluded."CreatedAt","ExpiresAt"=excluded."ExpiresAt"
                    WHERE "NpcDotConversationLeases"."CreatedAt"<=excluded."CreatedAt";
                    """,ct);
                }
            }
            catch(Exception) when(!ct.IsCancellationRequested){logger.LogWarning("NPC conversation lease could not be recorded");}
        }
        var saved = await db.NpcDotJobs.Where(x => x.Id == job.Id && x.LeaseToken == token)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, job.Status)
                .SetProperty(x => x.TextCipher, job.TextCipher).SetProperty(x => x.ReplyCipher, job.ReplyCipher)
                .SetProperty(x => x.RequestId, job.RequestId).SetProperty(x => x.NextAt, job.NextAt)
                .SetProperty(x => x.Attempts, job.Attempts).SetProperty(x => x.ReplyPart, job.ReplyPart)
                .SetProperty(x => x.LastError, job.LastError).SetProperty(x => x.LeaseUntil, 0L)
                .SetProperty(x => x.LeaseToken, (string?)null), ct);
        if (saved == 1 && job.Status == "done")
        {
            Trace(job.Id, job.RequestId, "done");
        }
        if (saved == 1 && remoteOnly && job.Status == "ready") wake.Signal();
        return true;
    }

    private void Trace(string jobId, string? requestId, string stage) =>
        logger.LogInformation("NPC latency job={JobId} request={RequestId} stage={Stage} utc_ms={UtcMs}",
            jobId, requestId, stage, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    // Auxiliary messages are best-effort at-most-once: claim the receipt before
    // calling Zalo. Unknown transport outcomes must not duplicate an update.
    // Final replies retain the independent durable fenced-send path.
    private async Task TrySendNoticeAsync(NpcDotJob job, NpcDotRoute route, string leaseToken, CancellationToken ct)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var noticeCt = deadline.Token;
            var receipts = await db.Database.SqlQuery<long>($"""
                SELECT "Sequence" AS "Value" FROM "NpcDotNotices" WHERE "JobId"={job.Id}
                ORDER BY "Sequence" DESC LIMIT 6
                """).ToListAsync(noticeCt);
            if (receipts.Count >= 6) return; // one acknowledgement + at most five updates
            long sequence;
            string text;
            if (receipts.Count == 0)
            {
                sequence = 0;
                text = "Mình đã nhận yêu cầu, đang xử lý nhé.";
            }
            else
            {
                using var client = clients.CreateClient("NpcDotBridge");
                using var request = Request(route, HttpMethod.Get,
                    "api/messages/" + Uri.EscapeDataString(job.RequestId!) +
                    "/responses?after=" + receipts.Max().ToString(System.Globalization.CultureInfo.InvariantCulture) + "&limit=1");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, noticeCt);
                if (!response.IsSuccessStatusCode) return;
                var value = await ReadResponseAsync(response, noticeCt);
                var messages = value.GetProperty("messages");
                if (messages.GetArrayLength() == 0) return;
                var item = messages[0];
                if (item.GetProperty("kind").GetString() != "progress" ||
                    item.GetProperty("request_id").GetString() != job.RequestId ||
                    item.GetProperty("channel").GetString() != route.Channel) return;
                sequence = item.GetProperty("sequence").GetInt64();
                if (sequence <= receipts.Max()) return;
                var update = item.GetProperty("text").GetString();
                if (string.IsNullOrWhiteSpace(update)) return;
                text = SplitReply(update)[0];
            }
            var claimed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "NpcDotNotices" ("JobId","Sequence")
                SELECT "Id",{sequence} FROM "NpcDotJobs"
                WHERE "Id"={job.Id} AND "Status"='waiting' AND "LeaseToken"={leaseToken}
                    AND "LeaseUntil">{Now}
                ON CONFLICT ("JobId","Sequence") DO NOTHING
                """, noticeCt);
            if (claimed != 1) return;
            var sent = await zalo.SendNpcPrivateMessageAsync(job.AccountId, job.ThreadId, text,
                $"npc-note:{job.Id}:{sequence}", noticeCt);
            if (sent.Sent && !sent.Mock && !string.IsNullOrWhiteSpace(sent.MessageId))
                Trace(job.Id, job.RequestId, sequence == 0 ? "ack_delivered" : "progress_delivered");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            logger.LogDebug("NPC auxiliary notice unavailable for job {JobId}; final delivery unaffected", job.Id);
        }
    }

    private Task<bool> IsConnectedAsync(string accountId, CancellationToken ct) =>
        db.ZaloConnections.AsNoTracking().AnyAsync(x => x.AccountZaloId == accountId &&
            x.Status == ZaloConnectionStatus.Connected, ct);

    private static HttpRequestMessage Request(NpcDotRoute route, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(route.BaseUrl, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", route.ApiKey);
        return request;
    }

    private static async Task<JsonElement> ReadResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        // The bridge contract bounds message/reply text. Cap unexpected responses.
        if (response.Content.Headers.ContentLength > 512 * 1024)
            throw new InvalidDataException("NPC response too large");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var bounded = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (bounded.Length + count > 512 * 1024) throw new InvalidDataException("NPC response too large");
            await bounded.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        using var document = JsonDocument.Parse(bounded.ToArray());
        return document.RootElement.Clone();
    }

    private static void ValidateResponse(JsonElement value, NpcDotRoute route, string? expectedId)
    {
        var id = value.GetProperty("request_id").GetString();
        var subscription = value.GetProperty("subscription_id").GetString();
        if (!NpcDotRouting.ValidId(id) || (expectedId is not null && id != expectedId) ||
            value.GetProperty("channel").GetString() != route.Channel ||
            (route.SubscriptionId is null
                ? !Regex.IsMatch(subscription ?? "", @"^sub_[a-f0-9]{64}$")
                : subscription != route.SubscriptionId))
            throw new InvalidDataException("NPC response identity mismatch");
    }

    private static void Retry(NpcDotJob job, string reason)
    {
        job.Attempts++;
        job.LastError = reason;
        job.NextAt = Now + Math.Min(120, 1 << Math.Min(job.Attempts, 7));
    }

    private int GroupDeadlineSeconds => Math.Clamp(configuration.GetValue("NpcDot:GroupDeadlineSeconds", 180), 30, 1800);
    private bool GroupDeadlineReached(NpcDotJob job) => Now - job.CreatedAt >= GroupDeadlineSeconds;

    // A timed-out conversational response must not erase evidence of a
    // committed business action. This is a deterministic receipt, not AI fallback.
    private async Task ReadyDeadlineAsync(NpcDotJob job,CancellationToken ct)
    {
        if(NpcDotRouting.GroupOnly(configuration))
        {
            var rows=await db.Database.SqlQuery<NpcDraftDomainWorkflow.ProposalRow>($"""
                SELECT p."Id",p."JobId",p."Kind",p."SessionId",p."PlanJson",p."ExpiresAt",p."Status",p."PromptMessageId",p."ConfirmJobId",p."ResultJson"
                FROM "NpcDraftProposals" p JOIN "NpcDotJobs" j ON j."Id"=p."JobId"
                WHERE p."ConfirmJobId"={job.Id} AND j."AccountId"={job.AccountId} AND j."ThreadId"={job.ThreadId}
                  AND j."SenderId"={job.SenderId} AND j."RouteFingerprint"={job.RouteFingerprint}
                  AND p."Status" IN ('applied','applying','uncertain') LIMIT 2
                """).ToListAsync(ct);
            if(rows.Count==1)
            {
                var row=rows[0];
                var session=await db.MatchSessions.AsNoTracking().SingleOrDefaultAsync(s=>s.Id==row.SessionId&&
                    s.ZaloGroupId==job.ThreadId&&s.BotEnabled&&s.ZaloConnection!=null&&
                    s.ZaloConnection.AccountZaloId==job.AccountId&&s.ZaloConnection.Status==ZaloConnectionStatus.Connected,ct);
                if(session is not null)
                {
                    var result=row.ResultJson is null?null:JsonSerializer.Deserialize<NpcGroupActionResult>(row.ResultJson,new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    if(row.Status=="applied"&&result?.Status=="ok"&&result.Data is JsonElement data&&
                        data.TryGetProperty("applied",out var applied)&&applied.ValueKind==JsonValueKind.True)
                    {
                        result=await NpcDraftCardQueue.WithCurrentDeliveryAsync(db,result,ct);
                        var text=row.Kind=="auto_draft" ? $"Đã lưu kết quả chia đội của {session.Name}." :
                            $"Thao tác đã được xác nhận và lưu cho {session.Name}.";
                        if(result.Data is JsonElement details&&details.TryGetProperty("image_delivery_status",out var image))
                            text+=image.GetString() switch {
                                "queued" or "rendering" or "sending" => " Ảnh đội hình đang được xử lý riêng.",
                                "delivered" => " Ảnh đội hình đã được Zalo xác nhận giao.",
                                _ => " Chưa xác nhận giao ảnh đội hình."
                            };
                        ReadyFailure(job,"dot_deadline_result_recovered",text+" Phản hồi hội thoại bị chậm; không chạy lại thao tác.");
                        Trace(job.Id,job.RequestId,"domain_result_recovered");
                        return;
                    }
                    ReadyFailure(job,"dot_deadline_domain_unconfirmed",
                        $"Chưa xác minh được kết quả thao tác của {session.Name}. Không tự thực hiện lại; cần kiểm tra trạng thái đã lưu.");
                    return;
                }
            }
        }
        ReadyFailure(job,"dot_group_deadline","NPC chưa nhận được phản hồi từ Dot nhóm. Mình không chuyển sang AI khác.");
    }

    private void ReadyFailure(NpcDotJob job, string reason, string message)
    {
        job.TextCipher = null;
        job.ReplyCipher = protector.Protect(message);
        job.Status = "ready";
        job.NextAt = Now;
        job.Attempts = 0;
        job.LastError = reason;
        Trace(job.Id, job.RequestId, "strict_dot_unavailable");
    }

    private static void Finish(NpcDotJob job, string status, string? error)
    {
        job.Status = status;
        job.LastError = error;
        job.TextCipher = job.ReplyCipher = null;
    }

    internal sealed record NpcReplyPart(string Text, string? ImageSource = null, string? StickerReaction = null, string[]? MentionNames = null, bool QuoteOriginal = false);
    private sealed record PhotoInput(string Text, string ImageUrl, bool ContextFollow = false);
    private sealed record FollowInput(string Text, string PreviousRequestId, bool ExplicitFollow = false);
    internal const string ChatBubblesPrefix = "\0npc-chat-v1:";

    internal static string PlanExpressiveReply(string reply, string accountId, string threadId,
        string scope, string jobId, IConfiguration configuration, DateTimeOffset now)
    {
        // Model choice (including explicitly opting out) wins over inference.
        if (reply.Contains("[sticker:", StringComparison.Ordinal) || reply.StartsWith("\0npc-mentions:", StringComparison.Ordinal) ||
            reply.StartsWith("\0npc-quote:",StringComparison.Ordinal)) return reply;
        return ZaloStickerPolicy.TryPlanNpc(accountId, threadId, scope, reply, jobId, configuration, now, out var reaction)
            ? reply + "\n[sticker:" + ZaloStickerPolicy.ToWireValue(reaction) + "]"
            : reply;
    }

    internal static IReadOnlyList<NpcReplyPart> SplitNpcReply(string text, bool privateChat, bool groupRich = false)
    {
        // Version the stored plan: an upgrade cannot change part numbers of a
        // reply that was already partially delivered by an older worker.
        var chatBubbles = groupRich && text.StartsWith(ChatBubblesPrefix, StringComparison.Ordinal);
        if (chatBubbles) text = text[ChatBubblesPrefix.Length..];
        if(groupRich&&text.StartsWith("\0npc-quote:",StringComparison.Ordinal))
        {
            var quoted=text[11..];
            return quoted.Length is >0 and <=1800&&!quoted.Contains('\0')
                ? [new NpcReplyPart(quoted,QuoteOriginal:true)]
                : [new NpcReplyPart("Không thể trả lời trích dẫn: nội dung không hợp lệ.")];
        }
        if (groupRich && text.StartsWith("\0npc-mentions:", StringComparison.Ordinal))
        {
            try
            {
                var payload = JsonSerializer.Deserialize<MentionInput>(text[14..]);
                if (payload is not null && payload.Names is { Length: >= 1 and <= 10 } &&
                    payload.Names.All(n => !string.IsNullOrWhiteSpace(n) && n.Length <= 100 && !n.Any(char.IsControl)) &&
                    !string.IsNullOrWhiteSpace(payload.Text) && payload.Text.Length <= 1000 && !payload.Text.Contains('\0'))
                    return [new NpcReplyPart(payload.Text, MentionNames: payload.Names)];
            }
            catch (JsonException) { }
            return [new NpcReplyPart("Không thể thực hiện tag: yêu cầu không hợp lệ.")];
        }
        // Native sticker is a separate, durable send part, not an emoji or image URL.
        var matches = Regex.Matches(text, @"(?m)^[ \t]*\[sticker:(?<reaction>laugh|cheer|love|wow|sad|sorry|facepalm|good_job|bye|none)\][ \t]*\r?$");
        if (matches.Count == 0)
            return privateChat || groupRich ? SplitPrivateReply(text, groupRich, chatBubbles) : SplitReply(text).Select(value => new NpcReplyPart(value)).ToArray();
        // Strip all valid markers but send at most one sticker, after the text/photo.
        var cleaned = Regex.Replace(text, @"(?m)^[ \t]*\[sticker:(?:laugh|cheer|love|wow|sad|sorry|facepalm|good_job|bye|none)\][ \t]*\r?$", "");
        var parts = (privateChat || groupRich ? SplitPrivateReply(cleaned, groupRich, chatBubbles) : SplitReply(cleaned).Select(value => new NpcReplyPart(value)).ToArray()).ToList();
        if (!matches.Any(m => m.Groups["reaction"].Value == "none"))
            parts.Add(new NpcReplyPart("", StickerReaction: matches[0].Groups["reaction"].Value));
        return parts;
    }
    private sealed record MentionInput(string Text, string[] Names);

    // Keep the encrypted durable reply, including the explicit MCP image tool. An image on its
    // own line becomes a separate private send part, with the usual delivery fence.
    internal static IReadOnlyList<NpcReplyPart> SplitPrivateReply(string text, bool groupRich = false, bool chatBubbles = false)
    {
        var matches = Regex.Matches(text,
            @"(?m)^[ \t]*!\[(?<alt>[^\]\r\n]{0,180})\]\((?<src>https://[^\s()]{1,1500}|data:image/(?:png|jpeg|webp" +
            (groupRich ? "|gif" : "") + @");base64,[A-Za-z0-9+/=]{1,240000})\)[ \t]*\r?$");
        var parts = new List<NpcReplyPart>();
        var start = 0;
        var images = 0;
        // Explicit photo replies remain a caption + attachment, not a burst
        // of tiny text messages. Plain conversational replies get bubbles.
        if (chatBubbles && matches.Count == 0)
            return SplitChatBubbles(text).Select(value => new NpcReplyPart(value)).ToArray();
        foreach (Match match in matches)
        {
            parts.AddRange(SplitReply(text[start..match.Index]).Select(value => new NpcReplyPart(value)));
            var source = match.Groups["src"].Value;
            var caption = match.Groups["alt"].Value.Trim();
            if (++images <= 3)
                parts.Add(new NpcReplyPart(caption.Length > 0 ? caption : "Ảnh", source));
            else
                parts.Add(new NpcReplyPart(source.StartsWith("https://", StringComparison.Ordinal) ? source : "Ảnh vượt giới hạn gửi của NPC."));
            start = match.Index + match.Length;
        }
        parts.AddRange(SplitReply(text[start..]).Select(value => new NpcReplyPart(value)));
        return parts;
    }

    internal static IReadOnlyList<string> SplitChatBubbles(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return [];
        // Keep structured answers intact (code, steps, lists, tables, headings).
        // This also avoids splitting numbered values or Markdown links.
        if (text.Contains("```", StringComparison.Ordinal) || text.Contains("~~~", StringComparison.Ordinal) ||
            Regex.IsMatch(text, @"(?m)^\s*(?:[-*+]\s+|\d+[.)]\s+|\| |#{1,6}\s+| {4}\S)"))
            return SplitReply(text);
        var ideas = Regex.Split(text, @"\r?\n+").Select(x => x.Trim())
            .Where(x => x.Length > 0).ToArray();
        // Older tool catalogs may still produce one paragraph. Break only at
        // clear sentence boundaries in longer plain prose, never URLs/decimals.
        if (ideas.Length == 1 && text.Length >= 150 &&
            !text.Contains("://", StringComparison.Ordinal) && !text.Contains('`'))
            ideas = Regex.Split(text, @"(?<=[!?…]|(?<!\b\p{Lu})\.)\s+(?=\p{Lu})")
                .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
        // At most four conversational parts (provider length limit still applies).
        // Merge the tail instead of dropping content or flooding the group.
        if (ideas.Length > 4)
            ideas = [.. ideas.Take(3), string.Join("\n", ideas.Skip(3))];
        return ideas.SelectMany(SplitReply).ToArray();
    }

    internal static IReadOnlyList<string> SplitReply(string text)
    {
        var parts = new List<string>();
        for (var start = 0; start < text.Length;)
        {
            var end = Math.Min(start + 1800, text.Length);
            if (end < text.Length && char.IsHighSurrogate(text[end - 1])) end--;
            var part = text[start..end];
            if (!string.IsNullOrWhiteSpace(part)) parts.Add(part);
            start = end;
        }
        return parts;
    }
}

public sealed class NpcDotRelayWorker(
    IServiceScopeFactory scopes, IConfiguration configuration, NpcDotWake wake, ILogger<NpcDotRelayWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!NpcDotRouting.Enabled(configuration)) return;
        var count = NpcDotRouting.GroupOnly(configuration) && configuration.GetValue("NpcDot:PerformanceV2", true)
            ? Math.Clamp(configuration.GetValue("NpcDot:RelayWorkers", 4), 1, 8) : 1;
        logger.LogInformation("NPC relay workers={WorkerCount} auxiliaryRemoteOnly={RemoteWorkerCount}", count, count - 1);
        await Task.WhenAll(Enumerable.Range(0, count).Select(i => RunWorkerAsync(i != 0, stoppingToken)));
    }

    private async Task RunWorkerAsync(bool remoteOnly, CancellationToken stoppingToken)
    {
        // Start all worker loops independently before any synchronous provider work.
        // SQLite's async database methods may complete synchronously; without this
        // yield, starting one loop can delay creation of the remaining loops.
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var worked = await scope.ServiceProvider.GetRequiredService<NpcDotRelay>().RunOneAsync(stoppingToken, remoteOnly);
                if (!configuration.GetValue("NpcDot:PerformanceV2", true))
                    await Task.Delay(TimeSpan.FromSeconds(worked ? 1 : 4), stoppingToken);
                else if (!worked)
                    await (remoteOnly ? wake.WaitRemoteAsync(TimeSpan.FromSeconds(4), stoppingToken)
                        : wake.WaitAsync(TimeSpan.FromSeconds(4), stoppingToken));
                else
                    await Task.Yield();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception)
            {
                logger.LogWarning("NPC Dot queue worker temporarily unavailable");
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
        }
    }
}

// One lazy, idempotent schema initialization per application instance. The
// production DB is untouched when the feature is disabled.
public sealed class NpcDotSchema
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool initialized;

    public async Task EnsureAsync(VolleyDraftDbContext db, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (initialized) return;
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS "NpcDotJobs" (
                    "Id" TEXT PRIMARY KEY NOT NULL, "Scope" TEXT NOT NULL,
                    "AccountId" TEXT NOT NULL, "ThreadId" TEXT NOT NULL,
                    "SenderId" TEXT NOT NULL, "MessageId" TEXT NOT NULL,
                    "RouteFingerprint" TEXT NOT NULL, "TextFingerprint" TEXT NOT NULL,
                    "TextCipher" TEXT NULL, "ReplyCipher" TEXT NULL, "RequestId" TEXT NULL,
                    "Status" TEXT NOT NULL, "CreatedAt" BIGINT NOT NULL,
                    "ExpiresAt" BIGINT NOT NULL, "NextAt" BIGINT NOT NULL,
                    "LeaseUntil" BIGINT NOT NULL, "LeaseToken" TEXT NULL,
                    "Attempts" INTEGER NOT NULL, "ReplyPart" INTEGER NOT NULL, "LastError" TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS "IX_NpcDotJobs_Status_NextAt"
                    ON "NpcDotJobs" ("Status", "NextAt");
                CREATE INDEX IF NOT EXISTS "IX_NpcDotJobs_RequestId"
                    ON "NpcDotJobs" ("RequestId");
                CREATE TABLE IF NOT EXISTS "NpcInboundOwners" (
                    "Id" TEXT PRIMARY KEY NOT NULL,
                    "Owner" TEXT NOT NULL,
                    "CreatedAt" BIGINT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS "NpcDotNotices" (
                    "JobId" TEXT NOT NULL REFERENCES "NpcDotJobs" ("Id") ON DELETE CASCADE,
                    "Sequence" BIGINT NOT NULL,
                    PRIMARY KEY ("JobId","Sequence")
                );
                CREATE TABLE IF NOT EXISTS "NpcDotGrants" (
                    "AccountId" TEXT NOT NULL, "UserId" TEXT NOT NULL,
                    "Role" TEXT NOT NULL CHECK ("Role" IN ('member','admin')),
                    "Version" TEXT NOT NULL, PRIMARY KEY ("AccountId","UserId")
                );
                CREATE TABLE IF NOT EXISTS "NpcDotGrantCommands" (
                    "Id" TEXT PRIMARY KEY NOT NULL, "AccountId" TEXT NOT NULL,
                    "ActorId" TEXT NOT NULL, "Result" TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS "NpcDotPollReceipts" (
                    "JobId" TEXT PRIMARY KEY NOT NULL REFERENCES "NpcDotJobs" ("Id") ON DELETE CASCADE,
                    "PayloadHash" TEXT NOT NULL, "Status" TEXT NOT NULL, "PollId" TEXT NULL
                );
                CREATE TABLE IF NOT EXISTS "NpcDotActionReceipts" (
                    "JobId" TEXT NOT NULL REFERENCES "NpcDotJobs" ("Id") ON DELETE CASCADE,
                    "Action" TEXT NOT NULL, "PayloadHash" TEXT NOT NULL, "Status" TEXT NOT NULL,
                    "ResultJson" TEXT NULL, PRIMARY KEY ("JobId","Action")
                );
                CREATE TABLE IF NOT EXISTS "NpcDotConversationLeases" (
                    "ScopeKey" TEXT PRIMARY KEY NOT NULL, "RouteFingerprint" TEXT NOT NULL,
                    "RequestId" TEXT NOT NULL, "CreatedAt" BIGINT NOT NULL, "ExpiresAt" BIGINT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS "NpcDraftProposals" (
                    "Id" TEXT PRIMARY KEY NOT NULL,
                    "JobId" TEXT NOT NULL REFERENCES "NpcDotJobs" ("Id") ON DELETE CASCADE,
                    "Kind" TEXT NOT NULL, "SessionId" TEXT NOT NULL, "PlanJson" TEXT NOT NULL,
                    "ExpiresAt" BIGINT NOT NULL, "Status" TEXT NOT NULL,
                    "PromptMessageId" TEXT NULL, "ConfirmJobId" TEXT NULL, "ResultJson" TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS "IX_NpcDraftProposals_PromptMessageId"
                    ON "NpcDraftProposals" ("PromptMessageId");
                CREATE INDEX IF NOT EXISTS "IX_NpcDraftProposals_ConfirmJobId"
                    ON "NpcDraftProposals" ("ConfirmJobId");
                CREATE TABLE IF NOT EXISTS "NpcDraftCardJobs" (
                    "Id" TEXT PRIMARY KEY NOT NULL,
                    "JobId" TEXT NOT NULL REFERENCES "NpcDotJobs" ("Id") ON DELETE CASCADE,
                    "SessionId" TEXT NOT NULL,
                    "Fingerprint" TEXT NOT NULL,
                    "Status" TEXT NOT NULL,
                    "CreatedAt" BIGINT NOT NULL,
                    "ExpiresAt" BIGINT NOT NULL,
                    "LeaseUntil" BIGINT NOT NULL,
                    "ProviderMessageId" TEXT NULL,
                    "Reason" TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS "IX_NpcDraftCardJobs_StatusCreated"
                    ON "NpcDraftCardJobs" ("Status","CreatedAt");
                CREATE INDEX IF NOT EXISTS "IX_NpcDraftCardJobs_SessionCreated"
                    ON "NpcDraftCardJobs" ("SessionId","CreatedAt");
                CREATE TABLE IF NOT EXISTS "NpcDotActorSequence" (
                    "ScopeKey" TEXT PRIMARY KEY NOT NULL, "Ordinal" BIGINT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS "NpcDotJobOrder" (
                    "JobId" TEXT PRIMARY KEY NOT NULL REFERENCES "NpcDotJobs" ("Id") ON DELETE CASCADE,
                    "ScopeKey" TEXT NOT NULL, "Ordinal" BIGINT NOT NULL,
                    "PreviousRequestId" TEXT NULL, "ContextResolved" INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX IF NOT EXISTS "IX_NpcDotJobOrder_ScopeOrdinal"
                    ON "NpcDotJobOrder" ("ScopeKey","Ordinal");
                CREATE TABLE IF NOT EXISTS "NpcDotConversationPins" (
                    "JobId" TEXT PRIMARY KEY NOT NULL REFERENCES "NpcDotJobs" ("Id") ON DELETE CASCADE,
                    "PayloadJson" TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS "NpcDotConversationTurnState" (
                    "JobId" TEXT PRIMARY KEY NOT NULL REFERENCES "NpcDotJobs" ("Id") ON DELETE CASCADE,
                    "Phase" TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS "NpcDotScheduledTasks" (
                    "Id" TEXT PRIMARY KEY NOT NULL, "AccountId" TEXT NOT NULL, "GroupId" TEXT NOT NULL,
                    "ActorId" TEXT NOT NULL, "RouteFingerprint" TEXT NOT NULL, "TaskCipher" TEXT NOT NULL,
                    "NextAt" BIGINT NOT NULL, "RepeatSeconds" BIGINT NOT NULL, "EndAt" BIGINT NOT NULL, "Status" TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS "IX_NpcDotScheduledTasks_StatusNext" ON "NpcDotScheduledTasks" ("Status","NextAt");
                CREATE TABLE IF NOT EXISTS "NpcDotScheduledRuns" (
                    "ScheduleId" TEXT NOT NULL REFERENCES "NpcDotScheduledTasks" ("Id") ON DELETE CASCADE,
                    "DueAt" BIGINT NOT NULL, "StartedAt" BIGINT NOT NULL,
                    "Status" TEXT NOT NULL, "ReceiptId" TEXT NULL,
                    PRIMARY KEY ("ScheduleId","DueAt")
                );
                """, ct);
            initialized = true;
        }
        finally { gate.Release(); }
    }
    internal static async Task RecordActorOrderAsync(VolleyDraftDbContext db,string jobId,string account,string group,string actor,CancellationToken ct)
    {
        var key=NpcDotRouting.Hash(account,group,actor);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "NpcDotActorSequence" ("ScopeKey","Ordinal") VALUES ({key},1)
            ON CONFLICT ("ScopeKey") DO UPDATE SET "Ordinal"="NpcDotActorSequence"."Ordinal"+1;
            """,ct);
        var ordinal=await db.Database.SqlQuery<long>($"""
            SELECT "Ordinal" AS "Value" FROM "NpcDotActorSequence" WHERE "ScopeKey"={key}
            """).SingleAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "NpcDotJobOrder" ("JobId","ScopeKey","Ordinal") VALUES ({jobId},{key},{ordinal});
            """,ct);
    }
}
