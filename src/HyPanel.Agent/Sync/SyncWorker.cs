using System.Text.Json;
using HyPanel.Agent.Backends.Infrastructure;
using HyPanel.Agent.Networking;
using HyPanel.Agent.Reconciliation;
using HyPanel.Agent.Updates;
using HyPanel.Shared.Contracts;

namespace HyPanel.Agent;

public sealed class SyncWorker(
    ILogger<SyncWorker> logger,
    AgentIdentityManager identityManager,
    AgentCredentialStore credentialStore,
    AgentStateStore stateStore,
    AgentCommandStateStore commandStateStore,
    AgentUsageStateStore usageStateStore,
    AgentUpdateStateStore updateStateStore,
    AgentUpdater updater,
    NodeMetricsCollector metricsCollector,
    PublicIpv4Resolver publicIpv4Resolver,
    PublicIpv6Resolver publicIpv6Resolver,
    UpstreamExitCountryProbe exitCountryProbe,
    ServiceLogCollector logCollector,
    ServiceReconciler reconciler,
    BackendProcessSupervisor processSupervisor,
    PortHoppingManager portHopping,
    TcpPortRelay tcpRelay,
    FirewallManager firewall,
    AcmeChallengeResponder acmeChallenges,
    ProxyTester proxyTester,
    AgentEnrollmentOptions enrollmentOptions,
    HttpClient httpClient,
    TimeProvider timeProvider,
    Action stopApplication)
{
    private readonly AgentSyncClient panel = new(httpClient, timeProvider);
    private const int DefaultIntervalSeconds = 8;
    private const int MaxRecentCommands = 1024;
    private const int CredentialRejectedRetrySeconds = 300;
    internal const string RevokedMarkerFileName = "revoked";
    private static readonly TimeSpan PanelMoveRetryDelay = TimeSpan.FromMinutes(10);
    /// <summary>New backend output syncs early, but not more often than this.</summary>
    private static readonly TimeSpan LogSyncMinimumGap = TimeSpan.FromSeconds(2);
    /// <summary>After applying a change, report the resulting service status this soon instead of a full interval later.</summary>
    private const int ReportAfterApplySeconds = 1;
    private const int MaximumLogBytesPerSync = 256 * 1024;
    private DateTimeOffset nextPanelMoveAttempt;

    // Live logs: lines are numbered per service; the Panel answers with the last number it holds for this stream.
    private readonly Guid logStreamId = Guid.NewGuid();
    private Dictionary<Guid, long> logCursors = [];
    private bool panelTakesLogs = true;
    private readonly HashSet<Guid> logServiceIds = [];
    private DateTimeOffset nextLogProbe;
    private readonly Dictionary<Guid, (string ConfigJson, IReadOnlyList<string> Secrets)> logSecrets = [];

    // Early wake-ups of the sync loop: the Panel's watch says something changed, or a backend wrote output.
    private readonly SemaphoreSlim wake = new(0, 1);
    private volatile bool logsPending;
    private readonly SemaphoreSlim backendExited = new(0, 1);
    private volatile bool urgent;
    private volatile AgentCredentials? healthyWatch;
    private volatile AgentCredentials? watchCredentials;
    private long lastSeenRevision = -1;
    private TaskCompletionSource syncCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal async Task RunAsync(CancellationToken stoppingToken)
    {
        AgentCredentials credentials;
        AgentLocalState state;
        AgentCommandStoreState commandState;
        if (File.Exists(Path.Combine(enrollmentOptions.DataDirectory, RevokedMarkerFileName)))
        {
            logger.LogCritical("This Agent's Node was deleted from the Panel. Uninstall the Agent or reinstall it with a new enrollment command.");
            stopApplication();
            return;
        }

        try
        {
            await updater.RecoverAsync(stoppingToken);
            credentials = await identityManager.EnsureIdentityAsync(stoppingToken);
            await reconciler.RestoreAsync(credentials, stoppingToken);
            state = await stateStore.LoadAsync(stoppingToken);
            await portHopping.ApplyAsync(state.DesiredState, stoppingToken);
            commandState = await commandStateStore.LoadAsync(stoppingToken);
            commandState = await FinalizeInterruptedCommandsAsync(commandState, stoppingToken);
            await usageStateStore.LoadAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch
        {
            Environment.ExitCode = 1;
            await updater.RollbackStartupFailureAsync(CancellationToken.None);
            throw;
        }

        var backoffSeconds = 0;
        var regularTick = false;
        processSupervisor.LogWritten += OnLogWritten;
        processSupervisor.UnexpectedExit += OnBackendExit;
        long? lastProbe = null;
        watchCredentials = credentials;
        _ = Task.Run(() => WatchLoopAsync(stoppingToken), CancellationToken.None);

        while (!stoppingToken.IsCancellationRequested)
        {
            int nextDelaySeconds;
            try
            {
                var pendingResults = commandState.PendingResults.ToArray();
                urgent = false;
                // Log bursts still upload promptly. Only poll the backends when due or after an exit.
                var exited = backendExited.Wait(0);
                if (exited || lastProbe is null || timeProvider.GetElapsedTime(lastProbe.Value) >= TimeSpan.FromSeconds(DefaultIntervalSeconds))
                {
                    if (exited) metricsCollector.Invalidate();
                    await reconciler.RefreshRuntimeStatesAsync(state, stoppingToken);
                    lastProbe = timeProvider.GetTimestamp();
                }
                var pendingUsageBatches = usageStateStore.GetPendingBatchesSnapshot();
                var updateReport = await updateStateStore.GetReportAsync(stoppingToken);
                var sendLogs = panelTakesLogs || timeProvider.GetUtcNow() >= nextLogProbe;
                logsPending = false;
                var logs = sendLogs ? CollectLogs(state.DesiredState) : null;
                var request = await BuildRequestAsync(state, WithPortHoppingErrors(reconciler.GetRuntimeStates()),
                    pendingUsageBatches, pendingResults, updateReport, stoppingToken, logs);
                // Only a quiet scheduled tick may defer the next heartbeat.
                var remaining = regularTick && healthyWatch == credentials ? panel.IdleDelay(request) : TimeSpan.Zero;
                if (remaining > TimeSpan.Zero)
                {
                    regularTick = false;
                    if (!await WaitForWakeAsync(remaining, stoppingToken)) lastProbe = null;
                    continue;
                }
                var response = await panel.SyncAsync(credentials, request, stoppingToken);
                lastSeenRevision = response.DesiredRevision;
                if (logs is not null) AcceptLogCursors(response.LogCursors);
                var reportSoon = false;
                await updater.MarkSyncSucceededAsync(stoppingToken);
                await usageStateStore.AcknowledgeAsync(pendingUsageBatches, response.AcceptedUsageBatchIds, stoppingToken);
                if (response.DesiredState is not null)
                {
                    var result = await reconciler.ApplyAsync(response.DesiredState, credentials, stoppingToken);
                    // A partial apply can also persist recovery metadata at the previous revision.
                    state = await stateStore.LoadAsync(stoppingToken);
                    lastProbe = null;
                    metricsCollector.Invalidate();
                    if (result.Succeeded) await portHopping.ApplyAsync(state.DesiredState, stoppingToken);
                    reportSoon = true;
                }

                // Challenges the Panel needs proved for a certificate it is obtaining (null from an older Panel).
                if (response.AcmeChallenges is not null)
                {
                    var before = acmeChallenges.Reports().Count;
                    acmeChallenges.Apply(response.AcmeChallenges);
                    await firewall.ApplyAsync("acme", acmeChallenges.Openings, stoppingToken);
                    // Report readiness at once: the Panel waits for it before asking the CA to validate.
                    if (response.AcmeChallenges.Count != before) reportSoon = true;
                }

                // Proxies the admin wants checked from this node (null from an older Panel).
                if (response.ProxyTests is not null) proxyTester.Apply(response.ProxyTests, Wake);

                if (response.Relays is not null)
                {
                    var unbound = tcpRelay.Apply(response.Relays);
                    // The relay listens in user space, so the host firewall has to let the port in.
                    await firewall.ApplyAsync("relay", [.. response.Relays.Where(rule => !unbound.ContainsKey(rule.ListenPort))
                        .Select(rule => new FirewallOpening("tcp", rule.ListenPort, null)).Distinct()],
                        stoppingToken);
                }

                if (pendingResults.Length > 0)
                {
                    commandState = commandState with
                    {
                        PendingResults = [.. commandState.PendingResults.Where(result =>
                            result.Status == AgentCommandStatus.Running ||
                            !pendingResults.Contains(result))]
                    };
                    await commandStateStore.SaveAsync(commandState, stoppingToken);
                }

                if (response.Commands.Count > 0) reportSoon = true;
                commandState = await ProcessCommandsAsync(response.Commands, commandState, credentials, stoppingToken);
                if (response.AgentUpdate is not null)
                {
                    await updater.ApplyOfferAsync(response.AgentUpdate, credentials, stoppingToken);
                }
                if (response.PanelUrl is { } panelUrl)
                    credentials = await TryMovePanelAsync(credentials, panelUrl, stoppingToken);
                watchCredentials = credentials;
                backoffSeconds = 0;
                nextDelaySeconds = response.SyncIntervalSeconds is >= 1 and <= 300
                    ? response.SyncIntervalSeconds
                    : credentials.SyncIntervalSeconds is >= 1 and <= 300
                        ? credentials.SyncIntervalSeconds
                        : DefaultIntervalSeconds;
                if (reportSoon) nextDelaySeconds = Math.Min(nextDelaySeconds, ReportAfterApplySeconds);
                Interlocked.Exchange(ref syncCompleted,
                    new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            }
            catch (AgentRevokedException)
            {
                await StandDownAsync();
                return;
            }
            catch (AgentCredentialException)
            {
                // A rejected credential is usually a Panel-side problem (restored backup, proxy misconfiguration).
                // Keep managed services running and retry slowly so the node heals once the Panel is fixed.
                var firstFailure = backoffSeconds < CredentialRejectedRetrySeconds;
                backoffSeconds = CredentialRejectedRetrySeconds;
                nextDelaySeconds = CredentialRejectedRetrySeconds;
                if (firstFailure)
                    logger.LogCritical("Agent credentials were rejected by the Panel; retrying every {Seconds} seconds.",
                        CredentialRejectedRetrySeconds);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (IsTransient(exception))
            {
                var firstFailure = backoffSeconds == 0;
                backoffSeconds = backoffSeconds == 0 ? 2 : Math.Min(backoffSeconds * 2, 60);
                nextDelaySeconds = backoffSeconds;
                if (firstFailure)
                    logger.LogWarning("Agent sync failed; retrying with bounded backoff.");
                else
                    logger.LogDebug(exception, "Agent sync remains unavailable; retrying with bounded backoff.");
            }
            catch (Exception exception)
            {
                var firstFailure = backoffSeconds == 0;
                backoffSeconds = backoffSeconds == 0 ? 2 : Math.Min(backoffSeconds * 2, 60);
                nextDelaySeconds = backoffSeconds;
                if (firstFailure)
                    logger.LogWarning("Agent sync response was rejected; retrying with bounded backoff.");
                else
                    logger.LogDebug(exception, "Agent sync response remains invalid; retrying with bounded backoff.");
            }

            var jitterMilliseconds = Random.Shared.Next(0, 1001);
            var delay = TimeSpan.FromSeconds(nextDelaySeconds) + TimeSpan.FromMilliseconds(jitterMilliseconds);
            // A healthy link wakes early for Panel changes and new output; a failing one keeps its backoff.
            regularTick = false;
            if (backoffSeconds == 0)
            {
                var woke = await WaitForWakeAsync(delay, stoppingToken);
                regularTick = !woke && nextDelaySeconds == DefaultIntervalSeconds;
            }
            else
            {
                // Keep the Panel's retry deadline even if a backend dies while the link is down.
                var started = timeProvider.GetTimestamp();
                var remaining = delay;
                while (remaining > TimeSpan.Zero && await backendExited.WaitAsync(remaining, stoppingToken))
                {
                    metricsCollector.Invalidate();
                    await reconciler.RefreshRuntimeStatesAsync(state, stoppingToken);
                    lastProbe = timeProvider.GetTimestamp();
                    remaining = delay - timeProvider.GetElapsedTime(started);
                }
            }
        }
    }

    private async Task<bool> WaitForWakeAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        var started = timeProvider.GetUtcNow();
        try
        {
            if (logsPending || urgent) wake.Wait(0);
            else if (!await wake.WaitAsync(delay, cancellationToken)) return false;
            // A process exit or Panel change can interrupt a log-only debounce.
            var gap = delay < LogSyncMinimumGap ? delay : LogSyncMinimumGap;
            var remaining = gap - (timeProvider.GetUtcNow() - started);
            if (logsPending && !urgent && remaining > TimeSpan.Zero)
                await wake.WaitAsync(remaining, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        return true;
    }

    private void OnBackendExit()
    {
        try { backendExited.Release(); }
        catch (SemaphoreFullException) { } // One refresh checks all processes.
        Wake();
    }

    private void Wake()
    {
        urgent = true;
        Signal();
    }

    private void Signal()
    {
        try
        {
            if (wake.CurrentCount == 0) wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private void OnLogWritten()
    {
        if (!panelTakesLogs || logsPending) return;
        logsPending = true;
        Signal();
    }

    private void WatchLost()
    {
        if (healthyWatch is null) return;
        healthyWatch = null;
        // Interrupt a deferred heartbeat once, without turning repeated watch failures into extra syncs.
        Wake();
    }

    /// <summary>
    /// Holds a long-poll open with the Panel; when it reports a change (an admin saved something), the sync loop runs
    /// at once instead of waiting out its interval. A Panel without the endpoint is asked again every 10 minutes.
    /// </summary>
    private async Task WatchLoopAsync(CancellationToken stoppingToken)
    {
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.Zero;
            try
            {
                if (watchCredentials is { } credentials && lastSeenRevision >= 0)
                {
                    var changed = await panel.WatchAsync(credentials, lastSeenRevision, stoppingToken);
                    // The previous Panel's long poll may still have been in flight during a move.
                    if (watchCredentials != credentials) continue;
                    failures = 0;
                    if (changed is null)
                    {
                        WatchLost();
                        delay = PanelMoveRetryDelay;
                    }
                    else healthyWatch = credentials;
                    if (changed == true)
                    {
                        var waitForSync = syncCompleted.Task;
                        Wake();
                        // Watch again only after that sync, or a stale revision would return at once in a loop.
                        await waitForSync.WaitAsync(TimeSpan.FromSeconds(30), timeProvider, stoppingToken)
                            .ContinueWith(static _ => { }, TaskScheduler.Default);
                    }
                }
                else delay = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                WatchLost();
                failures++;
                delay = TimeSpan.FromSeconds(Math.Min(60, 2 << Math.Min(failures, 5)));
                logger.LogDebug(exception, "Panel watch failed; retrying.");
            }

            try
            {
                // Never spin: at least a short pause between watches.
                await Task.Delay(delay > TimeSpan.FromMilliseconds(250) ? delay : TimeSpan.FromMilliseconds(250),
                    timeProvider, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>New output of every backend since the Panel's cursors, with secrets from the service config masked.</summary>
    private IReadOnlyList<ServiceLogChunk> CollectLogs(NodeDesiredState? desired)
    {
        logServiceIds.Clear();
        foreach (var service in desired?.Services ?? []) logServiceIds.Add(service.ServiceId);
        foreach (var id in logSecrets.Keys)
            if (!logServiceIds.Contains(id)) logSecrets.Remove(id);
        var output = processSupervisor.LogsAfter(logCursors);
        if (output.Count == 0 || desired is null) return [];
        var configs = desired.Services.ToDictionary(service => service.ServiceId, service => service.ConfigJson);
        var chunks = new List<ServiceLogChunk>();
        var budget = MaximumLogBytesPerSync;
        foreach (var (serviceId, firstSequence, lines) in output)
        {
            // Output of a service the Panel no longer has would be refused and resent forever.
            if (!configs.TryGetValue(serviceId, out var config)) continue;
            if (budget <= 0) break;
            var secrets = SecretsFor(serviceId, config);
            var taken = new List<string>(lines.Count);
            foreach (var line in lines.Take(1024))
            {
                var redacted = ServiceLogCollector.Redact(line, secrets);
                budget -= System.Text.Encoding.UTF8.GetByteCount(redacted) + 8;
                if (budget < 0 && taken.Count > 0) break;
                taken.Add(redacted);
            }
            chunks.Add(new ServiceLogChunk(serviceId, firstSequence, taken));
        }
        return chunks;
    }

    private IReadOnlyList<string> SecretsFor(Guid serviceId, string configJson)
    {
        if (logSecrets.TryGetValue(serviceId, out var cached) && cached.ConfigJson == configJson)
            return cached.Secrets;
        IReadOnlyList<string> secrets;
        try
        {
            secrets = ServiceLogCollector.ReadSecrets(configJson);
        }
        catch (JsonException)
        {
            secrets = [];
        }
        logSecrets[serviceId] = (configJson, secrets);
        return secrets;
    }

    private void AcceptLogCursors(IReadOnlyList<ServiceLogCursor>? cursors)
    {
        if (cursors is null)
        {
            // An older Panel ignores the logs; stop sending them and ask again later (it may get upgraded).
            panelTakesLogs = false;
            nextLogProbe = timeProvider.GetUtcNow() + PanelMoveRetryDelay;
            return;
        }
        var wasOff = !panelTakesLogs;
        panelTakesLogs = true;
        logCursors = cursors.ToDictionary(cursor => cursor.ServiceId, cursor => cursor.Sequence);
        // More output than one sync carries: keep going soon.
        if (wasOff || processSupervisor.LogsAfter(logCursors).Any(item => logServiceIds.Contains(item.ServiceId)))
            logsPending = true;
    }

    /// <summary>
    /// Switches to the panel address the Panel advertises, but only after an authenticated sync at that address
    /// succeeds; until then the current address keeps working and the move is retried every 10 minutes.
    /// </summary>
    internal async Task<AgentCredentials> TryMovePanelAsync(AgentCredentials credentials, string panelUrl,
        CancellationToken cancellationToken)
    {
        if (PanelMoveTarget(credentials.PanelBaseUrl, panelUrl) is not { } normalized ||
            timeProvider.GetUtcNow() < nextPanelMoveAttempt) return credentials;

        var candidate = credentials with { PanelBaseUrl = normalized };
        try
        {
            var request = await BuildRequestAsync(await stateStore.LoadAsync(cancellationToken),
                WithPortHoppingErrors(reconciler.GetRuntimeStates()), [], [],
                await updateStateStore.GetReportAsync(cancellationToken), cancellationToken);
            await panel.SyncAsync(candidate, request, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException ||
                                          !cancellationToken.IsCancellationRequested)
        {
            nextPanelMoveAttempt = timeProvider.GetUtcNow() + PanelMoveRetryDelay;
            logger.LogWarning("The Panel moved to {PanelUrl}, but it is not reachable yet; staying on {Current}.",
                normalized, credentials.PanelBaseUrl);
            return credentials;
        }

        await credentialStore.SaveAsync(candidate, cancellationToken);
        logger.LogInformation("Panel address changed from {Previous} to {PanelUrl}.", credentials.PanelBaseUrl, normalized);
        return candidate;
    }

    /// <summary>The https origin to move to, or null when the advertised address is invalid or already in use.</summary>
    internal static string? PanelMoveTarget(string current, string advertised)
    {
        if (!Uri.TryCreate(advertised, UriKind.Absolute, out var target) || target.Scheme != Uri.UriSchemeHttps ||
            string.IsNullOrEmpty(target.Host) || !string.IsNullOrEmpty(target.UserInfo)) return null;
        var normalized = target.GetLeftPart(UriPartial.Authority);
        return string.Equals(normalized, current.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) ? null : normalized;
    }

    private async Task<AgentSyncRequest> BuildRequestAsync(AgentLocalState state,
        IReadOnlyList<ServiceRuntimeState> services, IReadOnlyList<UsageBatch> usageBatches,
        IReadOnlyList<AgentCommandResult> results,
        AgentUpdateReport? updateReport,
        CancellationToken cancellationToken,
        IReadOnlyList<ServiceLogChunk>? logs = null)
    {
        var publicIpv4 = await publicIpv4Resolver.GetAsync(cancellationToken);
        var publicIpv6 = await publicIpv6Resolver.GetAsync(cancellationToken);
        var desired = state.DesiredState;
        var exitCountries = exitCountryProbe.Observe(desired?.Services ?? []);
        if (exitCountries.Services.Count > 0 || exitCountries.Routes.Count > 0)
            services = [.. services.Select(state => state with
            {
                ExitCountryCode = exitCountries.Services.GetValueOrDefault(state.ServiceId) ?? state.ExitCountryCode,
                RouteExitCountries = exitCountries.Routes.GetValueOrDefault(state.ServiceId)
            })];
        return new AgentSyncRequest(BuildInfo.Version, BuildInfo.RuntimeIdentifier, state.AppliedRevision,
            metricsCollector.Collect(), services, usageBatches, results, updateReport, publicIpv4,
            publicIpv4Resolver.CountryCode, CpuFeatures.SupportsX64V3, desired?.BackendArtifacts ?? [], publicIpv6,
            logs is null ? null : logStreamId, logs, acmeChallenges.Reports(), publicIpv4Resolver.City,
            proxyTester.Reports(), publicIpv4Resolver.Region);
    }

    private async Task<AgentCommandStoreState> ProcessCommandsAsync(IReadOnlyList<AgentCommand> commands,
        AgentCommandStoreState commandState, AgentCredentials credentials, CancellationToken cancellationToken)
    {
        foreach (var command in commands)
        {
            if (commandState.RecentCompletedIds.Contains(command.CommandId) ||
                commandState.PendingResults.Any(result => result.CommandId == command.CommandId))
            {
                continue;
            }

            var startedAt = timeProvider.GetUtcNow();
            if (IsExpired(command, startedAt))
            {
                var expired = Failed(command.CommandId, startedAt, "command_expired",
                    "Command expired before execution.");
                commandState = Complete(commandState, expired);
                await commandStateStore.SaveAsync(commandState, cancellationToken);
                continue;
            }
            var running = new AgentCommandResult(command.CommandId, AgentCommandStatus.Running, startedAt, null, null,
                null);
            commandState = commandState with { PendingResults = [.. commandState.PendingResults, running] };
            await commandStateStore.SaveAsync(commandState, cancellationToken);

            var result = await ExecuteCommandAsync(command, credentials, startedAt, cancellationToken);
            commandState = Complete(commandState, result);
            await commandStateStore.SaveAsync(commandState, cancellationToken);
        }

        return commandState;
    }

    public static bool IsExpired(AgentCommand command, DateTimeOffset now) =>
        command.ExpiresAt is { } expiresAt && expiresAt <= now;

    private async Task<AgentCommandStoreState> FinalizeInterruptedCommandsAsync(AgentCommandStoreState state,
        CancellationToken cancellationToken)
    {
        var running = state.PendingResults.Where(result => result.Status == AgentCommandStatus.Running).ToArray();
        foreach (var result in running)
        {
            state = Complete(state,
                result with
                {
                    Status = AgentCommandStatus.Failed, CompletedAt = timeProvider.GetUtcNow(),
                    ErrorCode = "interrupted", ErrorMessage = "Agent restarted before command completion."
                });
        }

        if (running.Length > 0) await commandStateStore.SaveAsync(state, cancellationToken);
        return state;
    }

    private static AgentCommandStoreState Complete(AgentCommandStoreState state, AgentCommandResult result)
    {
        var pending = state.PendingResults.Where(item => item.CommandId != result.CommandId).Append(result).ToArray();
        var recent = state.RecentCompletedIds.Where(id => id != result.CommandId).Append(result.CommandId)
            .TakeLast(MaxRecentCommands).ToArray();
        return new AgentCommandStoreState(pending, recent);
    }

    private async Task<AgentCommandResult> ExecuteCommandAsync(
        AgentCommand command,
        AgentCredentials credentials,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken)
    {
        if (command.Type == AgentCommandType.CollectServiceLogs)
        {
            if (command.TargetServiceId is not { } serviceId)
                return Failed(command.CommandId, startedAt, "target_required", "A target service is required.");
            try
            {
                var output = await logCollector.CollectAsync(serviceId, cancellationToken);
                return output is null
                    ? Failed(command.CommandId, startedAt, "service_not_managed", "The service is not managed by this Agent.")
                    : new AgentCommandResult(command.CommandId, AgentCommandStatus.Succeeded, startedAt,
                        timeProvider.GetUtcNow(), null, null, output);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                   or InvalidDataException or JsonException)
            {
                return Failed(command.CommandId, startedAt, "log_collection_failed",
                    $"Service logs could not be collected: {exception.GetType().Name}: {exception.Message}");
            }
        }

        if (command.Type != AgentCommandType.RunHealthCheck)
        {
            return Failed(command.CommandId, startedAt, "unsupported_command", "Command is not supported.");
        }

        try
        {
            var persistedCredentials = await credentialStore.TryLoadAsync(cancellationToken);
            _ = metricsCollector.Collect();
            var healthy = persistedCredentials is not null &&
                          persistedCredentials.AgentId == credentials.AgentId &&
                          !string.IsNullOrWhiteSpace(persistedCredentials.AgentSecret);
            return healthy
                ? new AgentCommandResult(command.CommandId, AgentCommandStatus.Succeeded, startedAt,
                    timeProvider.GetUtcNow(), null, null)
                : Failed(command.CommandId, startedAt, "credentials_unavailable", "Persisted credentials are unavailable.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or InvalidOperationException)
        {
            return Failed(command.CommandId, startedAt, "health_check_failed",
                $"Agent metrics could not be collected: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private AgentCommandResult Failed(Guid commandId, DateTimeOffset startedAt, string code, string message) =>
        new(commandId, AgentCommandStatus.Failed, startedAt, timeProvider.GetUtcNow(), code,
            message.Length > 1000 ? message[..1000] + "…" : message);

    private static bool IsTransient(Exception exception) => exception is HttpRequestException or TaskCanceledException;

    /// <summary>Surfaces a port-hopping failure on the affected services without changing their run status.</summary>
    private IReadOnlyList<ServiceRuntimeState> WithPortHoppingErrors(IReadOnlyList<ServiceRuntimeState> states) =>
        portHopping.LastError is not { } error
            ? states
            : [.. states.Select(state => portHopping.HoppingServices.Contains(state.ServiceId) && state.ErrorCode is null
                ? state with { ErrorCode = "port_hopping_failed", ErrorMessage = error }
                : state)];

    /// <summary>
    /// The Node was deleted in the Panel: stop every managed backend, forget the identity and local
    /// service state, and exit cleanly so the service manager does not restart the Agent.
    /// </summary>
    private async Task StandDownAsync()
    {
        logger.LogCritical("This Agent's Node was deleted from the Panel; stopping managed services and standing down.");
        try { await processSupervisor.StopAllAsync(CancellationToken.None); }
        catch (Exception exception) { logger.LogError(exception, "Some managed services could not be stopped."); }
        var dataDirectory = enrollmentOptions.DataDirectory;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dataDirectory, RevokedMarkerFileName),
                timeProvider.GetUtcNow().ToString("O"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError(exception, "The revocation marker could not be written.");
        }
        foreach (var name in new[]
                 {
                     AgentCredentialStore.CredentialsFileName, "state.json", "command-state.json", "usage-state.json",
                     AgentUpdateStateStore.FileName
                 })
            TryDelete(() => File.Delete(Path.Combine(dataDirectory, name)));
        TryDelete(() => Directory.Delete(Path.Combine(dataDirectory, "services"), recursive: true));
        Environment.ExitCode = 0;
        stopApplication();
    }

    private static void TryDelete(Action delete)
    {
        try { delete(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
