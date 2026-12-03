using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

public sealed class ZaloListenerCoordinator(
    VolleyDraftDbContext db,
    ZaloBridgeClient bridge,
    ZaloCredentialProtector credentialProtector,
    ZaloActivityBackfillCoordinator activityBackfill,
    IConfiguration configuration,
    ILogger<ZaloListenerCoordinator> logger)
{
    private static readonly ZaloListenerRecoveryGate RecoveryGate = new();

    public async Task EnsureAllAsync(CancellationToken cancellationToken = default)
    {
        var accountIds = await db.ZaloConnections
            .AsNoTracking()
            .Select(connection => connection.AccountZaloId)
            .Distinct()
            .ToListAsync(cancellationToken);
        foreach (var accountId in accountIds)
        {
            await EnsureAccountAsync(accountId, cancellationToken);
        }
    }

    public async Task<bool> EnsureConnectionAsync(string connectionId, CancellationToken cancellationToken = default)
    {
        var accountId = await db.ZaloConnections
            .AsNoTracking()
            .Where(item => item.Id == connectionId)
            .Select(item => item.AccountZaloId)
            .SingleOrDefaultAsync(cancellationToken);
        if (accountId is null) return false;
        return await EnsureAccountAsync(accountId, cancellationToken);
    }

    private async Task<bool> EnsureAccountAsync(string accountId, CancellationToken cancellationToken)
    {
        var connections = await db.ZaloConnections
            .AsNoTracking()
            .Where(item => item.AccountZaloId == accountId && item.Status == ZaloConnectionStatus.Connected)
            .OrderByDescending(item => item.UpdatedAt)
            .ToListAsync(cancellationToken);
        var connection = connections.FirstOrDefault();
        if (connection is null)
        {
            await bridge.StopListenerAsync(accountId);
            return false;
        }
        var connectionIds = connections.Select(item => item.Id).ToList();
        var listenerTargets = await ResolveListenerTargetsAsync(db, connectionIds, cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(credentialProtector.Unprotect(connection.EncryptedCredentials));
            var credentials = document.RootElement.Clone();
            try
            {
                var providerGroups = await bridge.GetGroupsAsync(credentials);
                var providerGroupIds = providerGroups
                    .Select(group => NormalizeGroupId(group.Id))
                    .Where(id => id.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                await new ZaloProviderGroupVisibilityStore(db).RefreshAsync(
                    connectionIds,
                    providerGroupIds,
                    DateTimeOffset.UtcNow,
                    cancellationToken);
                listenerTargets = await ResolveListenerTargetsAsync(db, connectionIds, cancellationToken);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                // A failed directory read is not evidence that configured groups disappeared.
                // Keep the last verified visibility and continue reconciling the listener.
                logger.LogWarning(
                    exception,
                    "Could not refresh provider-visible Zalo groups for account {AccountId}; keeping last verified targets",
                    accountId);
            }

            var groupIds = listenerTargets
                .Select(target => target.GroupId)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var personalDotConfigured = NpcDotRouting.Resolve(configuration,
                new NpcDotEvent("private", accountId, configuration["NpcDot:OwnerId"] ?? "",
                    configuration["NpcDot:OwnerId"] ?? "", "listener-check", "")) is not null;
            if (groupIds.Count == 0 && !personalDotConfigured)
            {
                await bridge.StopListenerAsync(connection.AccountZaloId);
                return true;
            }

            var webhookUrl = configuration["Zalo:WebhookUrl"]
                ?? "http://localhost:5030/api/internal/zalo/events";
            var webhookKey = configuration["Zalo:WebhookKey"]
                ?? configuration["Zalo:BridgeInternalKey"]
                ?? "development-zalo-bridge-key";
            var listener = await StartListenerWithRetryAsync(
                connection.AccountZaloId,
                credentials,
                groupIds,
                webhookUrl,
                webhookKey,
                cancellationToken);
            await QueueMissedEventRecoveryAsync(
                connection.AccountZaloId,
                listener.StartedAt,
                listenerTargets,
                cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(exception, "Could not reconcile Zalo listener for account {AccountId}", accountId);
            return false;
        }
    }

    private static string NormalizeGroupId(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        return text.EndsWith("_0", StringComparison.Ordinal) ? text[..^2] : text;
    }

    private async Task QueueMissedEventRecoveryAsync(
        string accountId,
        long listenerStartedAt,
        IReadOnlyList<(string ConnectionId, string GroupId)> targets,
        CancellationToken cancellationToken)
    {
        foreach (var target in targets)
        {
            if (!RecoveryGate.TryBegin(
                    accountId,
                    target.ConnectionId,
                    target.GroupId,
                    listenerStartedAt))
                continue;

            try
            {
                // The websocket remains the realtime authority. This only persists one
                // bounded incremental recovery job when either process forgot the prior
                // generation (API restart) or the bridge reports a newly-created listener
                // generation (bridge restart/reconnect). The normal five-minute listener
                // reconcile therefore does not become message-history polling.
                await activityBackfill.QueueGroupAsync(
                    target.ConnectionId,
                    target.GroupId,
                    false,
                    cancellationToken);
                logger.LogInformation(
                    "Queued missed-event recovery Account={AccountId} Connection={ConnectionId} Group={GroupId} ListenerStartedAt={ListenerStartedAt}",
                    accountId,
                    target.ConnectionId,
                    target.GroupId,
                    listenerStartedAt);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                RecoveryGate.Release(
                    accountId,
                    target.ConnectionId,
                    target.GroupId,
                    listenerStartedAt);
                throw;
            }
            catch (Exception exception)
            {
                // A failed DB queue must be retryable on the next sparse listener
                // reconcile. Do not tear down an otherwise healthy websocket listener.
                RecoveryGate.Release(
                    accountId,
                    target.ConnectionId,
                    target.GroupId,
                    listenerStartedAt);
                logger.LogWarning(
                    exception,
                    "Could not queue missed-event recovery Account={AccountId} Connection={ConnectionId} Group={GroupId}",
                    accountId,
                    target.ConnectionId,
                    target.GroupId);
            }
        }
    }

    /// <summary>
    /// Listener subscriptions follow durable tracked-group ownership, not the current
    /// MatchSession or Auto Session enable flag. Feature-specific processors still
    /// decide whether they act on an event; the listener's job is to preserve realtime
    /// delivery for configured group analytics and conversations. The proactive target
    /// resolver also supplies the legacy bot-enabled-session fallback for pre-seed data.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> ResolveListenerGroupIdsAsync(
        VolleyDraftDbContext db,
        IReadOnlyList<string> connectionIds,
        CancellationToken cancellationToken = default)
    {
        var targets = await ResolveListenerTargetsAsync(db, connectionIds, cancellationToken);
        return targets
            .Select(target => target.GroupId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    internal static async Task<IReadOnlyList<(string ConnectionId, string GroupId)>> ResolveListenerTargetsAsync(
        VolleyDraftDbContext db,
        IReadOnlyList<string> connectionIds,
        CancellationToken cancellationToken = default)
    {
        var allowedConnections = connectionIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .ToHashSet(StringComparer.Ordinal);
        if (allowedConnections.Count == 0) return [];

        var targets = await new ZaloProactiveTargetResolver(db).GetTargetsAsync(cancellationToken);
        return targets
            .Where(target =>
                allowedConnections.Contains(target.ConnectionId) &&
                !string.IsNullOrWhiteSpace(target.GroupId))
            .Select(target => (
                ConnectionId: target.ConnectionId.Trim(),
                GroupId: target.GroupId.Trim()))
            .Distinct()
            .ToList();
    }

    private async Task<BridgeListenerResponse> StartListenerWithRetryAsync(
        string accountId,
        JsonElement credentials,
        IReadOnlyList<string> groupIds,
        string webhookUrl,
        string webhookKey,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                return await bridge.StartListenerAsync(
                    accountId,
                    credentials,
                    groupIds,
                    webhookUrl,
                    webhookKey);
            }
            catch (Exception exception) when (ZaloListenerRetryPolicy.ShouldRetryImmediately(exception) && attempt < maxAttempts)
            {
                var delay = ZaloListenerRetryPolicy.DelayForAttempt(attempt, Random.Shared.Next(0, 1001));
                logger.LogWarning(
                    exception,
                    "ZaloBridge listener start attempt {Attempt}/{MaxAttempts} failed for account {AccountId}; retrying in {DelayMilliseconds}ms",
                    attempt,
                    maxAttempts,
                    accountId,
                    delay.TotalMilliseconds);
                await Task.Delay(delay, cancellationToken);
            }
        }

        throw new InvalidOperationException("ZaloBridge listener start failed after all retry attempts.");
    }
}

internal static class ZaloListenerRetryPolicy
{
    internal static bool ShouldRetryImmediately(Exception exception) => exception switch
    {
        TaskCanceledException => true,
        HttpRequestException http => http.StatusCode is null ||
                                      (int)http.StatusCode >= 500 ||
                                      (int)http.StatusCode == 408,
        _ => false
    };

    internal static TimeSpan DelayForAttempt(int attempt, int jitterMilliseconds)
    {
        var boundedAttempt = Math.Clamp(attempt, 1, 6);
        var boundedJitter = Math.Clamp(jitterMilliseconds, 0, 1000);
        var baseSeconds = 5 * Math.Pow(2, boundedAttempt - 1);
        return TimeSpan.FromMilliseconds(baseSeconds * 1000 + boundedJitter);
    }
}

internal static class ZaloListenerWorkerCadence
{
    internal static TimeSpan ResolveInterval(
        IConfiguration configuration,
        string key,
        int defaultSeconds,
        int minSeconds,
        int maxSeconds)
    {
        var seconds = configuration.GetValue(key, defaultSeconds);
        return TimeSpan.FromSeconds(Math.Clamp(seconds, minSeconds, maxSeconds));
    }

    internal static bool IsDue(DateTimeOffset now, DateTimeOffset nextAt) => now >= nextAt;

    internal static DateTimeOffset Next(DateTimeOffset now, TimeSpan interval) => now.Add(interval);

    internal static DateTimeOffset InitialNext(
        DateTimeOffset now,
        TimeSpan interval,
        bool runImmediately) =>
        runImmediately ? DateTimeOffset.MinValue : Next(now, interval);
}

public sealed class ZaloListenerWorker(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    ILogger<ZaloListenerWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Keep the short loop for timing-sensitive deterministic jobs, but do not let it
        // imply provider polling. Realtime Zalo board/message events are the primary path;
        // these slower cadences are only control-plane and missed-event safety nets.
        var loopInterval = ZaloListenerWorkerCadence.ResolveInterval(
            configuration,
            "Zalo:WorkerLoopSeconds",
            defaultSeconds: 45,
            minSeconds: 30,
            maxSeconds: 300);
        var listenerReconcileInterval = ZaloListenerWorkerCadence.ResolveInterval(
            configuration,
            "Zalo:ListenerReconcileSeconds",
            defaultSeconds: 45,
            minSeconds: 30,
            maxSeconds: 300);
        var pollSafetyReconcileInterval = ZaloListenerWorkerCadence.ResolveInterval(
            configuration,
            "AutoSession:SafetyReconcileSeconds",
            defaultSeconds: 900,
            minSeconds: 300,
            maxSeconds: 3600);

        var startupAt = DateTimeOffset.UtcNow;
        var nextListenerReconcileAt = ZaloListenerWorkerCadence.InitialNext(
            startupAt,
            listenerReconcileInterval,
            runImmediately: true);
        // Render cold-start/deploy already performs an immediate listener establishment.
        // A new listener generation queues bounded missed-event recovery, so launching a
        // full poll-board scan in the same first tick only amplifies provider traffic at
        // the noisiest lifecycle boundary. Keep the board listing as a later safety net.
        var nextPollSafetyReconcileAt = ZaloListenerWorkerCadence.InitialNext(
            startupAt,
            pollSafetyReconcileInterval,
            runImmediately: false);

        while (!stoppingToken.IsCancellationRequested)
        {
            // Daily greetings/social presence are timing-sensitive. Keep their failure
            // boundary independent from Auto Session reconciliation so a poll/parser/
            // discovery regression cannot make Morning/Night silently miss its window.
            try
            {
                await using var socialScope = scopeFactory.CreateAsyncScope();
                await ZaloSocialPresenceService.Create(socialScope.ServiceProvider)
                    .ReconcileAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Zalo social-presence reconciliation failed");
            }

            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var autoSessions = ZaloAutoSessionV2Service.Create(scope.ServiceProvider);
                await autoSessions.EnsureAsync(stoppingToken);

                var now = DateTimeOffset.UtcNow;
                if (ZaloListenerWorkerCadence.IsDue(now, nextListenerReconcileAt))
                {
                    // Bridge restart/cold-start recovery. On a healthy bridge StartListener
                    // returns the existing listener generation without another Zalo login,
                    // so this short control-plane check does not become provider polling.
                    nextListenerReconcileAt = ZaloListenerWorkerCadence.Next(now, listenerReconcileInterval);
                    await scope.ServiceProvider.GetRequiredService<ZaloListenerCoordinator>()
                        .EnsureAllAsync(stoppingToken);
                }

                if (ZaloListenerWorkerCadence.IsDue(now, nextPollSafetyReconcileAt))
                {
                    // Full board listing is deliberately a sparse missed-event safety net.
                    // update_board websocket events are handled immediately by
                    // ObservePollBoardEventAsync and do not wait for this interval.
                    nextPollSafetyReconcileAt = ZaloListenerWorkerCadence.Next(now, pollSafetyReconcileInterval);
                    await autoSessions.ReconcileAsync(stoppingToken);
                }

                // These jobs are already state/due-time gated before they touch Zalo and
                // may keep the short loop for reminders and lead-window correctness.
                await ZaloUpcomingMatchDiscoveryService.Create(scope.ServiceProvider)
                    .RunAsync(stoppingToken);
                await ZaloAutoSessionConversationService.Create(scope.ServiceProvider)
                    .ReconcileAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Zalo listener/auto-session reconciliation failed");
            }

            await Task.Delay(loopInterval, stoppingToken);
        }
    }
}
