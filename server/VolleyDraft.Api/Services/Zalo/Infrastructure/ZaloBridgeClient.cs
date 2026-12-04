using System.Data;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VolleyDraft.Api.Data;

namespace VolleyDraft.Api.Services;

public sealed class ZaloBridgeClient
{
    private const int MaxOutboundTextLength = 1800;
    private readonly HttpClient httpClient;
    private readonly IServiceScopeFactory? scopeFactory;
    private readonly ILogger<ZaloBridgeClient> logger;

    // Keep exactly one public constructor. AddHttpClient<TClient> creates typed clients
    // through ActivatorUtilities with HttpClient as an explicit argument; two public
    // constructors that both accept HttpClient can become ambiguous at activation time.
    // Optional dependencies preserve the lightweight new ZaloBridgeClient(httpClient)
    // construction used by unit tests while production DI still supplies both services.
    public ZaloBridgeClient(
        HttpClient httpClient,
        IServiceScopeFactory? scopeFactory = null,
        ILogger<ZaloBridgeClient>? logger = null)
    {
        this.httpClient = httpClient;
        this.scopeFactory = scopeFactory;
        this.logger = logger ?? NullLogger<ZaloBridgeClient>.Instance;
    }

    public async Task<BridgeStartQrResponse> StartQrLoginAsync()
    {
        using var response = await httpClient.PostAsJsonAsync("v1/qr-logins", new { });
        return await ReadAsync<BridgeStartQrResponse>(response);
    }

    public async Task<BridgeQrStatusResponse> GetQrLoginAsync(string loginId)
    {
        using var response = await httpClient.GetAsync($"v1/qr-logins/{Uri.EscapeDataString(loginId)}");
        return await ReadAsync<BridgeQrStatusResponse>(response);
    }

    public async Task<BridgeUndoMessageResponse> UndoGroupMessageAsync(
        string accountId,
        string groupId,
        string messageId,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsJsonAsync(
            "v1/group-messages/undo",
            new { accountId, groupId, messageId },
            cancellationToken);
        return await ReadAsync<BridgeUndoMessageResponse>(response);
    }

    public async Task<IReadOnlyList<BridgeGroup>> GetGroupsAsync(JsonElement credentials)
    {
        using var response = await httpClient.PostAsJsonAsync("v1/groups", new { credentials });
        return (await ReadAsync<BridgeGroupsResponse>(response)).Groups;
    }

    public async Task<IReadOnlyList<BridgePoll>> GetPollsAsync(JsonElement credentials, string groupId)
    {
        using var response = await httpClient.PostAsJsonAsync(
            $"v1/groups/{Uri.EscapeDataString(groupId)}/polls",
            new { credentials });
        return (await ReadAsync<BridgePollsResponse>(response)).Polls;
    }

    public async Task<BridgeGroupMemberDirectory> GetGroupMemberDirectoryAsync(
        JsonElement credentials,
        string groupId,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsJsonAsync(
            $"v1/groups/{Uri.EscapeDataString(groupId)}/members",
            new { credentials },
            cancellationToken);
        return await ReadAsync<BridgeGroupMemberDirectory>(response);
    }

    public async Task<BridgeBoardPage> GetBoardPageAsync(
        JsonElement credentials,
        string groupId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsJsonAsync(
            $"v1/groups/{Uri.EscapeDataString(groupId)}/board-pages",
            new { credentials, page, pageSize },
            cancellationToken);
        return await ReadAsync<BridgeBoardPage>(response);
    }

    public async Task<BridgeMessageHistoryProbe> GetGroupMessageHistoryAsync(
        JsonElement credentials,
        string groupId,
        int count,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsJsonAsync(
            $"v1/groups/{Uri.EscapeDataString(groupId)}/message-history",
            new { credentials, count },
            cancellationToken);
        return await ReadAsync<BridgeMessageHistoryProbe>(response);
    }

    public async Task<BridgeGroupRoles> GetGroupRolesAsync(JsonElement credentials, string groupId)
    {
        using var response = await httpClient.PostAsJsonAsync(
            $"v1/groups/{Uri.EscapeDataString(groupId)}/roles",
            new { credentials });
        return await ReadAsync<BridgeGroupRoles>(response);
    }

    public async Task<BridgeLeaveGroupResponse> LeaveGroupAsync(
        string accountId,
        string groupId,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsJsonAsync(
            $"v1/groups/{Uri.EscapeDataString(groupId)}/leave",
            new { accountId },
            cancellationToken);
        return await ReadAsync<BridgeLeaveGroupResponse>(response);
    }

    public async Task<BridgePoll> GetPollAsync(JsonElement credentials, string pollId)
    {
        using var response = await httpClient.PostAsJsonAsync(
            $"v1/polls/{Uri.EscapeDataString(pollId)}",
            new { credentials });
        return await ReadAsync<BridgePoll>(response);
    }

    public async Task<IReadOnlyList<BridgeMember>> GetMembersAsync(
        JsonElement credentials,
        IReadOnlyList<string> memberIds)
    {
        using var response = await httpClient.PostAsJsonAsync(
            "v1/group-members",
            new { credentials, memberIds });
        return (await ReadAsync<BridgeMembersResponse>(response)).Members;
    }

    public async Task<IReadOnlyList<BridgeUserProfile>> GetUserProfilesAsync(
        JsonElement credentials,
        IReadOnlyList<string> memberIds,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsJsonAsync(
            "v1/user-profiles",
            new { credentials, memberIds },
            cancellationToken);
        return (await ReadAsync<BridgeUserProfilesResponse>(response)).Profiles;
    }

    public async Task<BridgeListenerResponse> StartListenerAsync(
        string accountId,
        JsonElement credentials,
        IReadOnlyList<string> groupIds,
        string webhookUrl,
        string webhookKey)
    {
        using var response = await httpClient.PutAsJsonAsync(
            $"v1/listeners/{Uri.EscapeDataString(accountId)}",
            new { credentials, groupIds, webhookUrl, webhookKey });
        return await ReadAsync<BridgeListenerResponse>(response);
    }

    public async Task StopListenerAsync(string accountId)
    {
        using var response = await httpClient.DeleteAsync($"v1/listeners/{Uri.EscapeDataString(accountId)}");
        await ReadAsync<BridgeStopListenerResponse>(response);
    }

    public async Task<BridgeSendMessageResponse> SendNpcPrivateMessageAsync(
        string accountId, string threadId, string message, string idempotencyKey, CancellationToken cancellationToken,
        string? imageSource = null)
    {
        // A bridge running the previous revision ignores media fields. Keep a
        // useful text fallback even during a rolling deployment.
        var imageCaption = imageSource is null ? null : message;
        if (imageSource is not null)
            message += imageSource.StartsWith("https://", StringComparison.Ordinal)
                ? "\nKhông thể gửi ảnh đính kèm. Nguồn: " + imageSource : "\nKhông thể gửi ảnh đính kèm.";
        using var response = await httpClient.PostAsJsonAsync(
            "v1/npc-private-messages", new { accountId, threadId, message, idempotencyKey, imageSource, imageCaption }, cancellationToken);
        return await ReadAsync<BridgeSendMessageResponse>(response);
    }

    internal async Task<NpcPollProviderReceipt> CreateNpcGroupPollAsync(
        string accountId, string groupId, string actorId, string question, string[] options,
        bool allowMultiChoices, long deadlineUnixSeconds, CancellationToken ct)
    {
        using var response = await httpClient.PostAsJsonAsync("v1/npc-group-polls",
            new { accountId, groupId, actorId, question, options, allowMultiChoices, deadlineUnixSeconds }, ct);
        return await ReadAsync<NpcPollProviderReceipt>(response);
    }

    internal async Task<NpcGroupActionResult> ExecuteNpcGroupActionAsync(
        string accountId,string groupId,string actorId,string messageId,string action,JsonElement args,
        bool allowAdmin,long deadlineUnixSeconds,CancellationToken ct)
    {
        using var response=await httpClient.PostAsJsonAsync("v1/npc-group-actions",
            new {accountId,groupId,actorId,messageId,action,args,allowAdmin,deadlineUnixSeconds},ct);
        return await ReadAsync<NpcGroupActionResult>(response);
    }

    public Task<BridgeSendMessageResponse> SendNpcGroupMessageAsync(
        string accountId, string groupId, string message, string idempotencyKey, string parentMessageId) =>
        SendGroupMessagePartAsync(accountId, groupId, message, [], null, idempotencyKey,
            null, null, null, parentMessageId);

    internal async Task<bool> SendNpcGroupTypingAsync(string accountId,string groupId,string actorId,string messageId,
        long deadlineUnixSeconds,CancellationToken ct)
    {
        using var response=await httpClient.PostAsJsonAsync("v1/npc-group-typing",
            new {accountId,groupId,actorId,messageId,deadlineUnixSeconds},ct);
        if(!response.IsSuccessStatusCode)return false;
        var result=await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken:ct);
        return result.TryGetProperty("sent",out var sent)&&sent.ValueKind==JsonValueKind.True;
    }

    internal async Task<NpcGroupActionResult> SendNpcQuoteAsync(string accountId,string groupId,string actorId,
        string messageId,string text,long deadlineUnixSeconds,CancellationToken ct)
    {
        var result=await ExecuteNpcGroupActionAsync(accountId,groupId,actorId,messageId,"quote_reply",
            JsonSerializer.SerializeToElement(new {text}),false,deadlineUnixSeconds,ct);
        if(result.Status=="ok"&&!string.IsNullOrWhiteSpace(result.ReceiptId))
            await TryRememberProviderOutboundIdAsync(accountId,groupId,result.ReceiptId!,text,messageId);
        return result;
    }

    internal async Task<BridgeSendMessageResponse> SendNpcRichGroupMessageAsync(
        string accountId, string groupId, string actorId, string message, string idempotencyKey,
        string? imageSource, string[]? mentionNames, bool allowAll, long deadlineUnixSeconds, string parentMessageId, CancellationToken ct)
    {
        using var response = await httpClient.PostAsJsonAsync("v1/npc-group-rich-messages", new
        {
            accountId, groupId, actorId, message, idempotencyKey, imageSource, mentionNames,
            allowAll, deadlineUnixSeconds,
            originalMessageId = mentionNames is not null && parentMessageId.Length is > 0 and <= 160 &&
                parentMessageId[0] != '0' && parentMessageId.All(char.IsAsciiDigit) ? parentMessageId : null
        }, ct);
        var result = await ReadAsync<BridgeSendMessageResponse>(response);
        if (result.Sent && !result.Mock && !string.IsNullOrWhiteSpace(result.MessageId))
            await TryRememberProviderOutboundIdAsync(accountId, groupId, result.MessageId!, message, parentMessageId);
        return result;
    }

    internal async Task<BridgeSendMessageResponse> SendNpcStickerAsync(string scope, string accountId,
        string threadId, string reaction, JsonElement credentials, string idempotencyKey, CancellationToken ct)
    {
        var privateChat = scope == "private";
        using var response = await httpClient.PostAsJsonAsync(
            privateChat ? "v1/npc-private-stickers" : "v1/group-stickers",
            new { accountId, threadId, groupId = threadId, reaction, credentials, idempotencyKey }, ct);
        return await ReadAsync<BridgeSendMessageResponse>(response);
    }

    public async Task<BridgeSendMessageResponse> SendGroupMessageAsync(
        string accountId,
        string groupId,
        string message,
        IReadOnlyList<BridgeOutgoingMention> mentions,
        string? imageUrl = null,
        string? idempotencyKey = null,
        string? imageBase64 = null,
        string? imageContentType = null,
        string? imageFileName = null)
    {
        var parentMessageId = ParseParentMessageId(accountId, idempotencyKey);
        var chunks = SplitOutboundText(message, mentions);
        BridgeSendMessageResponse? result = null;
        for (var index = 0; index < chunks.Count; index++)
        {
            var chunk = chunks[index];
            var chunkIdempotencyKey = chunks.Count == 1 || string.IsNullOrWhiteSpace(idempotencyKey)
                ? idempotencyKey
                : $"{idempotencyKey}:part:{index + 1}-of-{chunks.Count}";
            var includeMedia = index == 0;
            result = await SendGroupMessagePartAsync(
                accountId,
                groupId,
                chunk.Text,
                chunk.Mentions,
                includeMedia ? imageUrl : null,
                chunkIdempotencyKey,
                includeMedia ? imageBase64 : null,
                includeMedia ? imageContentType : null,
                includeMedia ? imageFileName : null,
                parentMessageId);
        }

        result ??= new BridgeSendMessageResponse(false, false);

        // Expressive stickers are intentionally best-effort and happen only after the
        // text send has succeeded. A sticker lookup/provider failure must never turn a
        // successful conversational reply into a retryable send failure.
        if (result.Sent && !result.Mock)
        {
            await TrySendExpressiveStickerAsync(
                accountId,
                groupId,
                message,
                imageUrl ?? (string.IsNullOrWhiteSpace(imageBase64) ? null : "inline:image"),
                idempotencyKey);
        }
        return result;
    }

    public async Task<BridgeSendVideoResponse> SendGroupVideoAsync(
        string accountId,
        string groupId,
        string message,
        string? videoUrl = null,
        string? thumbnailUrl = null,
        string? thumbnailBase64 = null,
        string? thumbnailFileName = null,
        string? videoBase64 = null,
        string? videoFileName = null,
        int? durationMs = null,
        int? width = null,
        int? height = null,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsJsonAsync(
            "v1/group-videos",
            new
            {
                accountId,
                groupId,
                message,
                videoUrl,
                thumbnailUrl,
                thumbnailBase64,
                thumbnailContentType = string.IsNullOrWhiteSpace(thumbnailBase64) ? null : "image/jpeg",
                thumbnailFileName,
                videoBase64,
                videoContentType = string.IsNullOrWhiteSpace(videoBase64) ? null : "video/mp4",
                videoFileName,
                durationMs,
                width,
                height,
                idempotencyKey
            },
            cancellationToken);
        var result = await ReadAsync<BridgeSendVideoResponse>(response);
        if (result.Sent && !result.Mock && !string.IsNullOrWhiteSpace(result.MessageId))
        {
            await TryRememberProviderOutboundIdAsync(
                accountId,
                groupId,
                result.MessageId!,
                message,
                ParseParentMessageId(accountId, idempotencyKey));
        }
        return result;
    }

    private async Task<BridgeSendMessageResponse> SendGroupMessagePartAsync(
        string accountId,
        string groupId,
        string message,
        IReadOnlyList<BridgeOutgoingMention> mentions,
        string? imageUrl,
        string? idempotencyKey,
        string? imageBase64,
        string? imageContentType,
        string? imageFileName,
        string? parentMessageId)
    {
        using var response = await httpClient.PostAsJsonAsync(
            "v1/group-messages",
            new
            {
                accountId,
                groupId,
                message,
                mentions,
                imageUrl,
                imageBase64,
                imageContentType,
                imageFileName,
                idempotencyKey
            });
        var result = await ReadAsync<BridgeSendMessageResponse>(response);

        // Once the provider has accepted the message, observability/persistence must
        // never turn the operation into a retryable send failure. Record the real
        // provider ID best-effort in an independent scope and only log if that fails.
        if (result.Sent && !result.Mock && !string.IsNullOrWhiteSpace(result.MessageId))
        {
            await TryRememberProviderOutboundIdAsync(
                accountId,
                groupId,
                result.MessageId!,
                message,
                parentMessageId);
        }
        return result;
    }

    private static IReadOnlyList<OutboundTextChunk> SplitOutboundText(
        string message,
        IReadOnlyList<BridgeOutgoingMention> mentions)
    {
        if (message.Length <= MaxOutboundTextLength)
            return [new OutboundTextChunk(message, mentions)];

        var chunks = new List<OutboundTextChunk>();
        var start = 0;
        while (start < message.Length)
        {
            var maxEnd = Math.Min(message.Length, start + MaxOutboundTextLength);
            var end = maxEnd;
            if (maxEnd < message.Length)
            {
                end = FindPreferredSplit(message, start, maxEnd);
                if (end <= start) end = maxEnd;

                var crossingMention = mentions.FirstOrDefault(mention =>
                    mention.Pos < end && mention.Pos + mention.Len > end);
                if (crossingMention is not null)
                {
                    end = crossingMention.Pos > start
                        ? crossingMention.Pos
                        : Math.Min(message.Length, crossingMention.Pos + crossingMention.Len);
                }
            }

            if (end <= start) end = Math.Min(message.Length, start + MaxOutboundTextLength);
            var chunkMentions = mentions
                .Where(mention => mention.Pos >= start && mention.Pos + mention.Len <= end)
                .Select(mention => mention with { Pos = mention.Pos - start })
                .ToList();
            chunks.Add(new OutboundTextChunk(message[start..end], chunkMentions));
            start = end;
        }
        return chunks;
    }

    private static int FindPreferredSplit(string message, int start, int maxEnd)
    {
        var minUsefulEnd = start + Math.Max(1, MaxOutboundTextLength / 2);
        var newline = message.LastIndexOf('\n', maxEnd - 1, maxEnd - start);
        if (newline >= minUsefulEnd) return newline + 1;
        var space = message.LastIndexOf(' ', maxEnd - 1, maxEnd - start);
        return space >= minUsefulEnd ? space + 1 : maxEnd;
    }

    private sealed record OutboundTextChunk(
        string Text,
        IReadOnlyList<BridgeOutgoingMention> Mentions);

    private async Task TryRememberProviderOutboundIdAsync(
        string accountId,
        string groupId,
        string providerMessageId,
        string message,
        string? parentMessageId)
    {
        if (scopeFactory is null) return;

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<VolleyDraftDbContext>();
            var connectionId = await ResolveOutboundConnectionIdAsync(db, accountId, groupId);
            if (string.IsNullOrWhiteSpace(connectionId)) return;

            await new ZaloMessageGraphStore(db).RememberOutboundAsync(
                connectionId,
                groupId,
                providerMessageId,
                parentMessageId);
            await new ZaloOutboundReceiptStore(db).RememberAsync(
                connectionId,
                groupId,
                providerMessageId,
                parentMessageId,
                message);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Zalo provider message was sent but V2 provider-ID persistence failed Account={AccountId} Group={GroupId} MessageId={MessageId}",
                accountId,
                groupId,
                providerMessageId);
        }
    }

    internal static async Task<string?> ResolveOutboundConnectionIdAsync(
        VolleyDraftDbContext db,
        string accountId,
        string groupId,
        CancellationToken cancellationToken = default)
    {
        accountId = (accountId ?? string.Empty).Trim();
        groupId = (groupId ?? string.Empty).Trim();
        if (accountId.Length == 0 || groupId.Length == 0) return null;

        // Existing sessions remain a fast, strongly-grounded path, but a newly tracked
        // group may receive bot replies before Auto Session creates its first MatchSession.
        // Provider receipt recovery must already work in that state or a crash after send
        // can leave no durable evidence and let a retry reclaim mutation/send authority.
        var sessionConnectionId = await db.ZaloConnections
            .AsNoTracking()
            .Where(item => item.AccountZaloId == accountId &&
                           item.MatchSessions.Any(session => session.ZaloGroupId == groupId))
            .OrderByDescending(item => item.UpdatedAt)
            .Select(item => item.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(sessionConnectionId)) return sessionConnectionId;

        var connection = db.Database.GetDbConnection();
        var closeAfter = connection.State != ConnectionState.Open;
        if (closeAfter) await connection.OpenAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT connection."Id"
                FROM "ZaloConnections" AS connection
                INNER JOIN "ZaloTrackedGroups" AS tracked
                    ON tracked."ZaloConnectionId" = connection."Id"
                WHERE connection."AccountZaloId" = @accountId
                  AND tracked."GroupId" = @groupId
                ORDER BY connection."UpdatedAt" DESC
                LIMIT 1;
                """;

            var accountParameter = command.CreateParameter();
            accountParameter.ParameterName = "@accountId";
            accountParameter.Value = accountId;
            command.Parameters.Add(accountParameter);

            var groupParameter = command.CreateParameter();
            groupParameter.ParameterName = "@groupId";
            groupParameter.Value = groupId;
            command.Parameters.Add(groupParameter);

            var resolved = await command.ExecuteScalarAsync(cancellationToken);
            return resolved is null or DBNull ? null : Convert.ToString(resolved)?.Trim();
        }
        finally
        {
            if (closeAfter && connection.State == ConnectionState.Open)
                await connection.CloseAsync();
        }
    }

    internal async Task<bool> TrySendGroupStickerAsync(
        string accountId,
        string groupId,
        ZaloStickerReaction reaction,
        string? idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        if (scopeFactory is null) return false;

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
            var db = scope.ServiceProvider.GetRequiredService<VolleyDraftDbContext>();
            var encryptedCredentials = await db.ZaloConnections
                .AsNoTracking()
                .Where(item => item.AccountZaloId == accountId && item.Status == ZaloConnectionStatus.Connected)
                .OrderByDescending(item => item.UpdatedAt)
                .Select(item => item.EncryptedCredentials)
                .FirstOrDefaultAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(encryptedCredentials)) return false;

            var plaintext = new ZaloCredentialProtector(configuration).Unprotect(encryptedCredentials);
            using var credentialsDocument = JsonDocument.Parse(plaintext);
            var credentials = credentialsDocument.RootElement.Clone();
            using var response = await httpClient.PostAsJsonAsync(
                "v1/group-stickers",
                new
                {
                    accountId,
                    groupId,
                    credentials,
                    reaction = ZaloStickerPolicy.ToWireValue(reaction),
                    idempotencyKey
                },
                cancellationToken);
            var result = await ReadAsync<BridgeSendStickerResponse>(response);
            if (result.Sent)
            {
                logger.LogInformation(
                    "Zalo explicit sticker sent Account={AccountId} Group={GroupId} Reaction={Reaction}",
                    accountId,
                    groupId,
                    reaction);
            }
            return result.Sent;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Zalo explicit sticker failed Account={AccountId} Group={GroupId} Reaction={Reaction}",
                accountId,
                groupId,
                reaction);
            return false;
        }
    }

    private async Task TrySendExpressiveStickerAsync(
        string accountId,
        string groupId,
        string message,
        string? imageUrl,
        string? idempotencyKey)
    {
        if (scopeFactory is null) return;

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
            if (!ZaloStickerPolicy.TryPlan(
                    accountId,
                    groupId,
                    message,
                    imageUrl,
                    idempotencyKey,
                    configuration,
                    DateTimeOffset.UtcNow,
                    out var reaction))
                return;

            var db = scope.ServiceProvider.GetRequiredService<VolleyDraftDbContext>();
            var encryptedCredentials = await db.ZaloConnections
                .AsNoTracking()
                .Where(item => item.AccountZaloId == accountId &&
                               item.MatchSessions.Any(session => session.ZaloGroupId == groupId && session.BotEnabled))
                .OrderByDescending(item => item.UpdatedAt)
                .Select(item => item.EncryptedCredentials)
                .FirstOrDefaultAsync();
            if (string.IsNullOrWhiteSpace(encryptedCredentials)) return;

            var plaintext = new ZaloCredentialProtector(configuration).Unprotect(encryptedCredentials);
            using var credentialsDocument = JsonDocument.Parse(plaintext);
            var credentials = credentialsDocument.RootElement.Clone();
            var stickerIdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey)
                ? null
                : $"{idempotencyKey}:sticker";
            using var stickerResponse = await httpClient.PostAsJsonAsync(
                "v1/group-stickers",
                new
                {
                    accountId,
                    groupId,
                    credentials,
                    reaction = ZaloStickerPolicy.ToWireValue(reaction),
                    idempotencyKey = stickerIdempotencyKey
                });
            var stickerResult = await ReadAsync<BridgeSendStickerResponse>(stickerResponse);
            if (stickerResult.Sent)
            {
                logger.LogInformation(
                    "Zalo expressive sticker sent Account={AccountId} Group={GroupId} Reaction={Reaction}",
                    accountId,
                    groupId,
                    reaction);
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Zalo expressive sticker failed after text send Account={AccountId} Group={GroupId}",
                accountId,
                groupId);
        }
    }

    internal static string? ParseParentMessageId(string accountId, string? idempotencyKey)
    {
        var account = (accountId ?? string.Empty).Trim();
        var key = (idempotencyKey ?? string.Empty).Trim();
        if (account.Length == 0 || key.Length == 0) return null;
        var prefix = account + ":";
        if (!key.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var parent = key[prefix.Length..].Trim();
        return parent.Length == 0 ? null : parent.Length <= 160 ? parent : parent[..160];
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();

        if (response.IsSuccessStatusCode)
        {
            try
            {
                return JsonSerializer.Deserialize<T>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                    ?? throw new InvalidOperationException("Zalo bridge returned an empty response.");
            }
            catch (JsonException exception)
            {
                throw new HttpRequestException(
                    $"Zalo bridge returned invalid JSON for HTTP {(int)response.StatusCode}.",
                    exception,
                    response.StatusCode);
            }
        }

        BridgeErrorResponse? payload = null;
        try
        {
            payload = JsonSerializer.Deserialize<BridgeErrorResponse>(
                body,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (JsonException)
        {
            // A proxy/host can return plain text or HTML before the request enters
            // the bridge process. Provenance is determined from the bridge marker,
            // never from parsing or echoing that response body.
        }

        var bridgeReached = response.Headers.TryGetValues("x-volley-bridge-response", out var markerValues) &&
                            markerValues.Any(value => string.Equals(value, "1", StringComparison.Ordinal));
        var requestId = response.Headers.TryGetValues("x-volley-bridge-request-id", out var requestIdValues)
            ? requestIdValues.FirstOrDefault()?.Trim()
            : null;
        var retryAfter = response.Headers.TryGetValues("Retry-After", out var retryAfterValues)
            ? retryAfterValues.FirstOrDefault()?.Trim()
            : null;
        var operation = response.RequestMessage?.RequestUri?.AbsolutePath ?? "unknown";

        logger.LogWarning(
            "Zalo bridge HTTP failure Status={StatusCode} BridgeReached={BridgeReached} Operation={Operation} RequestId={RequestId} RetryAfter={RetryAfter} ContentType={ContentType}",
            (int)response.StatusCode,
            bridgeReached,
            operation,
            requestId,
            retryAfter,
            response.Content.Headers.ContentType?.MediaType);

        if ((int)response.StatusCode == StatusCodes.Status429TooManyRequests)
        {
            var sourceCode = bridgeReached ? "APP" : "EDGE";
            var sourceText = bridgeReached
                ? "Dịch vụ kết nối Zalo đang bị giới hạn truy cập tạm thời."
                : "Kết nối tới dịch vụ Zalo đang bị giới hạn tạm thời trước khi request vào bridge.";
            throw new ZaloBridgeRequestException(
                $"{sourceText} Hãy chờ một chút rồi thử lại; không cần bấm liên tục. Mã lỗi: ZALO-BRIDGE-{sourceCode}-429.",
                response.StatusCode,
                bridgeReached,
                requestId,
                retryAfter,
                operation);
        }

        // Preserve explicit bridge-owned application errors for compatibility, but never
        // echo arbitrary proxy/host bodies to admins. Those bodies can contain HTML,
        // infrastructure details or text that is unrelated to the VolleyDraft contract.
        var message = bridgeReached && !string.IsNullOrWhiteSpace(payload?.Error)
            ? payload.Error!
            : $"Dịch vụ kết nối Zalo tạm thời không phản hồi đúng (HTTP {(int)response.StatusCode}). Mã lỗi: ZALO-BRIDGE-{(bridgeReached ? "APP" : "EDGE")}-{(int)response.StatusCode}.";
        throw new ZaloBridgeRequestException(
            message,
            response.StatusCode,
            bridgeReached,
            requestId,
            retryAfter,
            operation);
    }
}

public sealed class ZaloBridgeRequestException(
    string message,
    System.Net.HttpStatusCode statusCode,
    bool bridgeReached,
    string? requestId,
    string? retryAfter,
    string operation)
    : HttpRequestException(message, null, statusCode)
{
    public bool BridgeReached { get; } = bridgeReached;
    public string? RequestId { get; } = requestId;
    public string? RetryAfter { get; } = retryAfter;
    public string Operation { get; } = operation;
}

public sealed record BridgeStartQrResponse(string Id, string Status, DateTimeOffset ExpiresAt);

public sealed record BridgeQrStatusResponse(
    string Id,
    string Status,
    string? QrImageBase64,
    string? DisplayName,
    string? AvatarUrl,
    string? AccountZaloId,
    JsonElement? Credentials,
    string? Error,
    DateTimeOffset ExpiresAt);

public sealed record BridgeGroupsResponse(IReadOnlyList<BridgeGroup> Groups);
public sealed record BridgeGroup(string Id, string Name, string? AvatarUrl, int TotalMembers);
public sealed record BridgeGroupMemberDirectory(
    string GroupId,
    string GroupName,
    long GroupCreatedAtUnixMs,
    int ExpectedMemberCount,
    bool IsComplete,
    IReadOnlyList<BridgeMember> Members);
public sealed record BridgeGroupRoles(string GroupId, string CreatorId, IReadOnlyList<string> AdminIds);
public sealed record BridgeLeaveGroupResponse(bool Left, bool Mock);
public sealed record BridgePollsResponse(IReadOnlyList<BridgePoll> Polls);
public sealed record BridgeBoardPage(
    string GroupId,
    int Page,
    int PageSize,
    int TotalCount,
    IReadOnlyList<BridgeBoardItem> Items);
public sealed record BridgeBoardItem(
    string StableId,
    int BoardType,
    bool IsPoll,
    string? PollId,
    BridgePoll? Poll);
public sealed record BridgePoll(
    string Id,
    string Question,
    string CreatorId,
    IReadOnlyList<BridgePollOption> Options,
    bool AllowMultipleChoices,
    bool IsAnonymous,
    bool IsClosed,
    bool HideVotePreview,
    int UniqueVoteCount,
    long CreatedAtUnixMs,
    long UpdatedAtUnixMs,
    long ExpiredAtUnixMs);
public sealed record BridgePollOption(string Id, string Content, int VoteCount, IReadOnlyList<string> VoterIds);
public sealed record BridgeMembersResponse(IReadOnlyList<BridgeMember> Members);
public sealed record BridgeMember(string ZaloUserId, string DisplayName, string? ZaloName, string? AvatarUrl);
public sealed record BridgeUserProfilesResponse(IReadOnlyList<BridgeUserProfile> Profiles);
public sealed record BridgeUserProfile(
    string ZaloUserId,
    string DisplayName,
    string? ZaloName,
    string? AvatarUrl,
    string? BirthDate,
    long? BirthDateUnix,
    bool? IsFriend);
public sealed record BridgeMessageQuote(
    string? MessageId,
    string? SenderId,
    string? SenderName,
    string Content,
    string? MessageType,
    long? SentAtUnixMs,
    string? Attachment);
public sealed record BridgeMessageHistoryProbe(
    string GroupId,
    int RequestedCount,
    int ReturnedCount,
    int More,
    string? LastActionId,
    string? LastActionIdOther,
    long? OldestMessageAtUnixMs,
    long? NewestMessageAtUnixMs,
    IReadOnlyList<BridgeHistoricalMessage> Messages,
    bool IsSupported = true,
    string? LimitationCode = null);
public sealed record BridgeHistoricalMessage(
    string MessageId,
    string SenderId,
    string SenderName,
    string Content,
    string MessageType,
    bool IsFromBot,
    long SentAtUnixMs,
    BridgeMessageQuote? Quote = null);
public sealed record BridgeListenerResponse(string AccountId, string BotId, long StartedAt, int GroupCount);
public sealed record BridgeStopListenerResponse(bool Stopped);
public sealed record BridgeOutgoingMention(string Uid, int Pos, int Len);
public sealed record BridgeSendMessageResponse(bool Sent, bool Mock, string? MessageId = null, bool? ImageDelivered = null,
    bool? MentionDelivered = null);
public sealed record BridgeSendVideoResponse(bool Sent, bool Mock, string? MessageId = null);
public sealed record BridgeUndoMessageResponse(bool Undone, string MessageId, int? Status = null);
public sealed record BridgeSendStickerResponse(bool Sent, bool Mock, string? MessageId = null);
public sealed record BridgeErrorResponse(string? Error);
