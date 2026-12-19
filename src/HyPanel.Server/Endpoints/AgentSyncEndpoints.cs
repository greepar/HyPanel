using System.Net;
using System.Text;
using System.Text.Json;
using HyPanel.Server.Backends;
using HyPanel.Server.Live;
using HyPanel.Server.Persistence;
using HyPanel.Server.Releases;
using HyPanel.Shared.Contracts;
using HyPanel.Shared.Networking;
using HyPanel.Shared.Serialization;
using HyPanel.Shared.Versioning;

namespace HyPanel.Server.Endpoints;

internal static class AgentSyncEndpoints
{
    internal const string SyncPath = "/api/agent/v1/sync";
    private const int MaximumAgentVersionLength = 128;
    private const int MaximumPlatformLength = 128;
    private const int MaximumCommandResults = 100;
    private const int MaximumErrorCodeLength = 128;
    private const int MaximumErrorMessageLength = 1024;
    private const int MaximumCommandOutputBytes = 65536;
    private const int SyncIntervalSeconds = 8;
    private static readonly TimeSpan MaximumFutureClockSkew = TimeSpan.FromMinutes(5);

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(SyncPath, SyncAsync);
    }

    private static async Task<IResult> SyncAsync(
        HttpRequest httpRequest,
        AgentAuthentication authentication,
        SqliteServerRepository repository,
        BackendArtifactCatalog backendArtifactCatalog,
        BackendReleaseSyncWorker backendReleaseSync,
        ReleaseCatalog releaseCatalog,
        ServiceLogStore logStore,
        ChangeFeed changeFeed,
        HyPanel.Server.Acme.AcmeChallengeBoard acmeChallenges,
        HyPanel.Server.Proxies.ProxyTestBoard proxyTests,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var agent = await authentication.AuthenticateAsync(httpRequest, cancellationToken);
        if (agent is null)
        {
            // 410 tells a deleted Node's Agent to stop its backends and stand down for good.
            return await authentication.IsRevokedAsync(httpRequest, cancellationToken)
                ? Results.StatusCode(StatusCodes.Status410Gone)
                : Results.Unauthorized();
        }

        // Authenticate before consuming (and potentially decompressing) any request body.
        if (!httpRequest.HasJsonContentType() || httpRequest.Headers.ContentEncoding.Count != 0)
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        AgentSyncRequest? request;
        try
        {
            request = await httpRequest.ReadFromJsonAsync(HyPanelJsonSerializerContext.Default.AgentSyncRequest,
                cancellationToken);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            return Results.BadRequest();
        }
        var nowUtc = timeProvider.GetUtcNow();
        if (request is null || !IsValidRequest(request, nowUtc))
        {
            return Results.BadRequest();
        }

        acmeChallenges.Record(agent.NodeId, request.AcmeChallenges);
        if (request.ProxyTests is { Count: <= 16 } reports) proxyTests.Record(agent.NodeId, reports);
        var metricSnapshotJson = JsonSerializer.Serialize(request.Metrics, HyPanelJsonSerializerContext.Default.NodeMetrics);
        var publicIpv4 = request.PublicIpv4 ?? PublicIpv4From(httpRequest.HttpContext.Connection.RemoteIpAddress);
        if (!await repository.TryUpdateAgentSyncAsync(
                agent.AgentId,
                request.AgentVersion.Trim(),
                request.Platform.Trim(),
                request.AppliedRevision,
                metricSnapshotJson,
                request.Services,
                request.CommandResults,
                cancellationToken,
                request.UsageBatches,
                publicIpv4,
                request.CountryCode,
                request.PublicIpv6,
                request.City,
                request.Region))
        {
            // Authentication already succeeded. Reject invalid payloads without claiming the secret is wrong.
            return Results.BadRequest();
        }

        await repository.RecordAgentUpdateReportAsync(agent.AgentId, request.AgentUpdate, cancellationToken);
        await repository.RefreshCredentialEligibilityAsync(agent.AgentId, cancellationToken);

        var desired = await repository.GetDesiredStateForAgentAsync(agent.AgentId, cancellationToken);
        if (desired is null)
        {
            return Results.Unauthorized();
        }

        changeFeed.ObserveAgent(agent.AgentId, StatusFingerprint(request, publicIpv4));
        IReadOnlyList<ServiceLogCursor>? logCursors = null;
        if (request.LogStreamId is { } streamId && streamId != Guid.Empty)
        {
            // Only this node's services: an Agent cannot write into another node's logs.
            var ownServices = desired.Value.Services.Select(service => service.Id).ToHashSet();
            var chunks = (request.ServiceLogs ?? []).Where(chunk => ownServices.Contains(chunk.ServiceId)).ToArray();
            logCursors = chunks.Length > 0
                ? logStore.Append(agent.AgentId, streamId, chunks, nowUtc)
                : logStore.Cursors(agent.AgentId, streamId);
        }

        var commands = await repository.GetActiveCommandsAsync(agent.AgentId, cancellationToken);
        var responseCommands = new AgentCommand[commands.Count];
        for (var index = 0; index < commands.Count; index++)
        {
            var command = commands[index];
            responseCommands[index] = new AgentCommand(
                command.Id,
                command.Type == "CollectServiceLogs" ? AgentCommandType.CollectServiceLogs : AgentCommandType.RunHealthCheck,
                command.CreatedAtUtc,
                command.ExpiresAtUtc,
                command.TargetServiceId);
        }

        var update = await GetAgentUpdateAsync(agent.AgentId, request, repository, releaseCatalog, cancellationToken);
        NodeDesiredState? desiredState = null;
        var rid = request.Platform.Trim();
        var resolved = desired.Value.Services.Where(service => service.Enabled)
            .Select(service => (Service: service, Artifact: backendArtifactCatalog.FindArtifact(service.BackendType,
                service.BackendVersion, rid, request.SupportsAvx)))
            .ToArray();
        // A binary not cached for this platform yet is fetched in the background; once it is, the artifact set
        // differs from what the Agent applied and the next sync re-sends the desired state.
        foreach (var (service, artifact) in resolved)
            if (artifact is null) backendReleaseSync.RequestCache(service.BackendType, service.BackendVersion, rid);
        var artifacts = DistinctArtifacts(resolved.Select(item => item.Artifact));
        if (request.AppliedRevision != desired.Value.Revision
            || request.AppliedBackendArtifacts is { } appliedArtifacts && !appliedArtifacts.SequenceEqual(artifacts))
        {
            var desiredServices = new List<ServiceDesiredState>(desired.Value.Services.Count);
            var controlPorts = await repository.EnsureControlPortsAsync(agent.NodeId,
                [.. desired.Value.Services.Where(service => BackendCapabilities.NeedsControlPort(service.BackendType)).Select(service => service.Id)], cancellationToken);
            var understandsDirectOnly = UnderstandsDirectOnly(request.AgentVersion);
            foreach (var service in desired.Value.Services)
            {
                var users = BackendCapabilities.IsMultiUser(service.BackendType)
                    ? DesiredUsers(await repository.GetServiceCredentialsAsync(service.Id, true, cancellationToken),
                        ServiceLines.Of(service.BackendType, service.ConfigJson), understandsDirectOnly)
                    : Array.Empty<BackendUser>();
                TlsCertificateAsset? tls = null;
                if (BackendDefinitionCatalog.Has(service.BackendType, BackendFeatures.Certificate)
                    && TryCertificateId(service.ConfigJson, out var certificateId))
                {
                    var certificate = await repository.GetCertificateWithKeyAsync(certificateId, cancellationToken);
                    // An ACME certificate the Panel has not issued yet is left out: nothing to deliver until it is.
                    if (certificate is not null && (certificate.Kind != TlsCertificateKinds.Acme
                                                    || certificate.CertificatePem is not null && certificate.PrivateKeyPem is not null))
                        tls = new TlsCertificateAsset(certificate.Id, certificate.Fingerprint!,
                            certificate.CertificatePem, certificate.PrivateKeyPem);
                }
                desiredServices.Add(new ServiceDesiredState(service.Id, service.Name, service.BackendType,
                    service.BackendVersion, service.Enabled, service.ConfigSchemaVersion, service.ConfigJson, users,
                    controlPorts.TryGetValue(service.Id, out var controlPort) ? controlPort : null, tls));
            }
            desiredState = new NodeDesiredState(desired.Value.Revision, desiredServices, artifacts);
        }
        var response = new AgentSyncResponse(
            desired.Value.Revision,
            desiredState,
            responseCommands,
            [.. request.UsageBatches.Select(batch => batch.BatchId)],
            SyncIntervalSeconds,
            update,
            // Agents move to the configured panel address once an authenticated sync there succeeds.
            (await repository.GetGlobalSettingsAsync(cancellationToken)).PanelUrl,
            await repository.GetPortRelaysAsync(agent.NodeId, cancellationToken),
            logCursors,
            acmeChallenges.For(agent.NodeId),
            proxyTests.For(agent.NodeId),
            AcceptsGzip: true,
            IdleSyncIntervalSeconds: 2 * SyncIntervalSeconds);
        return Results.Json(response, HyPanelJsonSerializerContext.Default.AgentSyncResponse);
    }

    /// <summary>
    /// The users a service admits. A direct-only user is left out when no line of the service goes direct, and, on an
    /// Agent too old to filter lines per user, whenever any line goes through a proxy.
    /// </summary>
    internal static BackendUser[] DesiredUsers(IEnumerable<UserServiceCredentialRecord> credentials, ServiceLines lines,
        bool understandsDirectOnly) =>
    [
        .. credentials
            .Where(item => !item.DirectOnly || !lines.AnyProxied || understandsDirectOnly && lines.AnyDirect)
            .Select(item => new BackendUser(item.UserId, item.Credential, item.DirectOnly && lines.AnyProxied))
    ];

    /// <summary>An unparseable (development) version is taken to be current.</summary>
    private static bool UnderstandsDirectOnly(string agentVersion) =>
        !SemanticVersion.TryParse(agentVersion, out var current)
        || !SemanticVersion.TryParse(ServiceLines.DirectOnlyMinimumAgentVersion, out var minimum)
        || current.CompareTo(minimum) >= 0;

    /// <summary>What the admin UI shows of a sync, minus the metrics that change every time.</summary>
    internal static string StatusFingerprint(AgentSyncRequest request, string? publicIpv4)
    {
        var builder = new StringBuilder();
        builder.Append(request.AgentVersion).Append('|').Append(request.AppliedRevision).Append('|')
            .Append(publicIpv4).Append('|').Append(request.PublicIpv6).Append('|')
            .Append(request.AgentUpdate?.Status).Append('|');
        foreach (var service in request.Services.OrderBy(service => service.ServiceId))
            builder.Append(service.ServiceId).Append(':').Append((int)service.Status).Append(':')
                .Append(service.BackendVersion).Append(':').Append(service.ErrorCode).Append(':')
                .Append(service.ErrorMessage).Append(':').Append(service.ExitCountryCode).Append(':')
                .Append(string.Join(',', (service.RouteExitCountries ?? []).Select(item => $"{item.RouteId:N}={item.CountryCode}")))
                .Append(';');
        return builder.ToString();
    }

    internal static BackendArtifact[] DistinctArtifacts(IEnumerable<BackendArtifact?> artifacts) => [.. artifacts
                .Where(static artifact => artifact is not null)
                .Cast<BackendArtifact>()
                .DistinctBy(static artifact => (artifact.BackendType, artifact.Version, artifact.Rid))];

    internal static bool TryCertificateId(string json, out Guid id)
    {
        id = Guid.Empty;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("certificateId", out var value) &&
                   value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out id);
        }
        catch (JsonException) { return false; }
    }

    internal static async Task<AgentUpdateDescriptor?> GetAgentUpdateAsync(Guid agentId, AgentSyncRequest request,
        SqliteServerRepository repository, ReleaseCatalog catalog, CancellationToken cancellationToken)
    {
        var target = await repository.GetAgentUpdateTargetAsync(agentId, cancellationToken);
        var manifest = catalog.Manifest;
        if (target is null || manifest is null
            || !SemanticVersion.TryParse(request.AgentVersion, out var current)) return null;
        var desired = target.DesiredVersion;
        var updateId = target.UpdateId;
        if (AgentUpdatePlanner.ShouldRequestAutoUpdate(target.Policy, request.AgentVersion, manifest.Version, desired))
        {
            desired = manifest.Version;
            updateId = Guid.NewGuid();
            await repository.RequestAgentUpdateAsync(target.NodeId, desired, updateId.Value, cancellationToken);
        }
        if (desired is null || updateId is null || request.AgentVersion == desired
            || !SemanticVersion.TryParse(desired, out var desiredVersion) || current.CompareTo(desiredVersion) >= 0) return null;
        var asset = catalog.FindAsset(desired, request.Platform);
        return asset is null ? null : new AgentUpdateDescriptor(updateId.Value, desired, asset.Rid, asset.FileName,
            asset.Sha256, asset.Size);
    }

    private static bool IsValidLogs(IReadOnlyList<ServiceLogChunk>? chunks)
    {
        if (chunks is null) return true;
        if (chunks.Count > 128) return false;
        var lines = 0;
        foreach (var chunk in chunks)
        {
            if (chunk?.Lines is null || chunk.FirstSequence < 1 || chunk.Lines.Count > ServiceLogStore.MaximumLinesPerChunk)
                return false;
            lines += chunk.Lines.Count;
        }
        return lines <= 8192;
    }

    private static bool IsValidRequest(AgentSyncRequest request, DateTimeOffset nowUtc)
    {
        if (!AdminNodesEndpoints.TryNormalize(request.AgentVersion, MaximumAgentVersionLength, out _)
            || !SemanticVersion.TryParse(request.AgentVersion, out _)
            || !AdminNodesEndpoints.TryNormalize(request.Platform, MaximumPlatformLength, out _)
            || !ReleaseCatalog.SupportedRids.Contains(request.Platform, StringComparer.Ordinal)
            || request.AppliedRevision < 0
            || request.Metrics is null
            || request.Services is null
            || request.Services.Count > 128
            || request.AppliedBackendArtifacts is { Count: > 128 }
            || request.CommandResults is null
            || request.CommandResults.Count > MaximumCommandResults
            || request.UsageBatches is null
            || request.UsageBatches.Count > 32
            || !IsValidLogs(request.ServiceLogs)
            || !IsValidMetrics(request.Metrics, nowUtc)
            || !IsValidPublicIpv4(request.PublicIpv4)
            || !IsValidPublicIpv6(request.PublicIpv6)
            || request.CountryCode is not null && !IsCountryCode(request.CountryCode)
            || request.City is not null && !IsCity(request.City)
            || request.Region is not null && !IsCity(request.Region)
            || !IsValidUpdateReport(request.AgentUpdate, request.Platform, nowUtc))
        {
            return false;
        }

        foreach (var result in request.CommandResults)
        {
            if (!IsValidCommandResult(result, nowUtc))
            {
                return false;
            }
        }

        var batchIds = new HashSet<Guid>();
        foreach (var batch in request.UsageBatches)
        {
            if (batch.BatchId == Guid.Empty || !batchIds.Add(batch.BatchId) || batch.ObservedAt > nowUtc + MaximumFutureClockSkew || batch.Records is null || batch.Records.Count > 256)
            {
                return false;
            }
            foreach (var record in batch.Records)
            {
                if (record.UserId == Guid.Empty || record.ServiceId == Guid.Empty || record.UploadBytes < 0 || record.DownloadBytes < 0) return false;
            }
        }

        var serviceIds = new HashSet<Guid>();
        foreach (var service in request.Services)
        {
            if (!IsValidServiceRuntimeState(service, nowUtc) || !serviceIds.Add(service.ServiceId)) return false;
        }

        return true;
    }

    /// <summary>ISO 3166-1 alpha-2, upper case.</summary>
    internal static bool IsCity(string value) =>
        value.Length is > 0 and <= 64 && value.Trim() == value && !value.Any(char.IsControl);

    internal static bool IsCountryCode(string value) => value.Length == 2 && char.IsAsciiLetterUpper(value[0]) &&
                                                        char.IsAsciiLetterUpper(value[1]);

    internal static bool IsValidPublicIpv4(string? value) => value is null ||
        IPAddress.TryParse(value, out var address) && PublicIpv4From(address) == value;

    /// <summary>Canonical global unicast IPv6 (2000::/3), excluding the documentation range 2001:db8::/32.</summary>
    internal static bool IsValidPublicIpv6(string? value)
    {
        if (value is null) return true;
        if (!IPAddress.TryParse(value, out var address) ||
            address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6 ||
            address.ToString() != value) return false;
        var bytes = address.GetAddressBytes();
        return (bytes[0] & 0xE0) == 0x20 && !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8);
    }

    internal static string? PublicIpv4From(IPAddress? address)
    {
        if (address is null) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return null;
        var bytes = address.GetAddressBytes();
        if (bytes[0] is 0 or 10 or 127 || bytes[0] >= 224 ||
            bytes[0] == 100 && bytes[1] is >= 64 and <= 127 ||
            bytes[0] == 169 && bytes[1] == 254 ||
            bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168)
            return null;
        return address.ToString();
    }

    private static bool IsValidUpdateReport(AgentUpdateReport? report, string reportedRid, DateTimeOffset nowUtc) => report is null
        || report.UpdateId != Guid.Empty && Enum.IsDefined(report.Status)
        && SemanticVersion.TryParse(report.TargetVersion, out _)
        && report.Rid == reportedRid
        && report.StartedAt <= nowUtc + MaximumFutureClockSkew
        && (report.PreviousVersion is null || SemanticVersion.TryParse(report.PreviousVersion, out _))
        && HasMaximumLength(report.LastError, MaximumErrorMessageLength);

    private static bool IsValidServiceRuntimeState(ServiceRuntimeState state, DateTimeOffset nowUtc) =>
        state.ServiceId != Guid.Empty && Enum.IsDefined(state.Status) && state.ObservedAt <= nowUtc + MaximumFutureClockSkew
        && HasMaximumLength(state.BackendVersion, MaximumAgentVersionLength) && IsOptionalSha256(state.AppliedConfigSha256)
        && HasMaximumLength(state.ErrorCode, MaximumErrorCodeLength) && HasMaximumLength(state.ErrorMessage, MaximumErrorMessageLength)
        && (state.Traffic is null || (state.Traffic.UploadBytes >= 0 && state.Traffic.DownloadBytes >= 0 && state.Traffic.ObservedAt <= nowUtc + MaximumFutureClockSkew))
        && (state.ExitCountryCode is null || IsCountryCode(state.ExitCountryCode))
        && (state.RouteExitCountries is null || state.RouteExitCountries.Count <= ServiceRoute.MaximumRoutes
            && state.RouteExitCountries.All(item => item is not null && item.RouteId != Guid.Empty && IsCountryCode(item.CountryCode)));

    internal static bool IsValidMetrics(NodeMetrics metrics, DateTimeOffset nowUtc) =>
        metrics.ObservedAt > nowUtc + MaximumFutureClockSkew
            ? false
            : metrics.UptimeSeconds >= 0
                && metrics.MemoryTotalBytes >= 0
                && metrics.MemoryAvailableBytes >= 0
                && metrics.MemoryAvailableBytes <= metrics.MemoryTotalBytes
                && metrics.DiskTotalBytes >= 0
                && metrics.DiskAvailableBytes >= 0
                && metrics.DiskAvailableBytes <= metrics.DiskTotalBytes
                && metrics.NetworkUploadBytes >= 0
                && metrics.NetworkDownloadBytes >= 0
                && double.IsFinite(metrics.CpuUsagePercent)
                && metrics.CpuUsagePercent is >= 0 and <= 100
                && IsValidPortList(metrics.ListeningTcpPorts)
                && IsValidPortList(metrics.ListeningUdpPorts);

    private static bool IsValidPortList(IReadOnlyList<int>? ports) =>
        ports is null || ports.Count <= 4096 && ports.All(static port => port is >= 1 and <= 65_535);

    private static bool IsValidCommandResult(AgentCommandResult result, DateTimeOffset nowUtc)
    {
        if (result.CommandId == Guid.Empty
            || result.StartedAt > nowUtc + MaximumFutureClockSkew
            || !HasMaximumLength(result.ErrorCode, MaximumErrorCodeLength)
            || !HasMaximumLength(result.ErrorMessage, MaximumErrorMessageLength)
            || result.Output is not null && Encoding.UTF8.GetByteCount(result.Output) > MaximumCommandOutputBytes)
        {
            return false;
        }

        return result.Status switch
        {
            AgentCommandStatus.Running => result.CompletedAt is null
                && result.ErrorCode is null
                && result.ErrorMessage is null
                && result.Output is null,
            AgentCommandStatus.Succeeded => result.CompletedAt is { } completedAt
                && completedAt >= result.StartedAt
                && completedAt <= nowUtc + MaximumFutureClockSkew
                && result.ErrorCode is null
                && result.ErrorMessage is null,
            AgentCommandStatus.Failed => result.CompletedAt is { } completedAt
                && completedAt >= result.StartedAt
                && completedAt <= nowUtc + MaximumFutureClockSkew
                && result.Output is null,
            _ => false,
        };
    }

    private static bool HasMaximumLength(string? value, int maximumLength) =>
        value is null || value.Length <= maximumLength;

    private static bool IsOptionalSha256(string? value) =>
        value is null || value is { Length: 64 } && value.All(character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
