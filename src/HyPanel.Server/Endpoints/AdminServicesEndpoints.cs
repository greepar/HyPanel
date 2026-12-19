using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyPanel.Server.Backends;
using HyPanel.Server.Persistence;
using HyPanel.Server.Releases;
using HyPanel.Shared.Contracts;
using HyPanel.Shared.Networking;
using HyPanel.Shared.Versioning;

namespace HyPanel.Server.Endpoints;

internal static class AdminServicesEndpoints
{
    private const int MaximumNameLength = 128;
    private const int MaximumVersionLength = 128;
    private const int MaximumConfigLength = 65536;

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/admin/v1/nodes/{nodeId:guid}/services", ListAsync);
        endpoints.MapPost("/api/admin/v1/nodes/{nodeId:guid}/services", CreateAsync);
        endpoints.MapPut("/api/admin/v1/nodes/{nodeId:guid}/services/{serviceId:guid}", UpdateAsync);
        endpoints.MapPut("/api/admin/v1/nodes/{nodeId:guid}/services/{serviceId:guid}/enabled", SetEnabledAsync);
        endpoints.MapPut("/api/admin/v1/nodes/{nodeId:guid}/services/{serviceId:guid}/ipv6-entry", SetIpv6EntryAsync);
        endpoints.MapPut("/api/admin/v1/nodes/{nodeId:guid}/services/{serviceId:guid}/backend-update-policy", SetBackendUpdatePolicyAsync);
        endpoints.MapPost("/api/admin/v1/nodes/{nodeId:guid}/services/{serviceId:guid}/backend-update", RequestBackendUpdateAsync);
        endpoints.MapGet("/api/admin/v1/nodes/{nodeId:guid}/services/{serviceId:guid}/public-endpoint",
            GetPublicEndpointAsync);
        endpoints.MapPut("/api/admin/v1/nodes/{nodeId:guid}/services/{serviceId:guid}/public-endpoint",
            SetPublicEndpointAsync);
        endpoints.MapDelete("/api/admin/v1/nodes/{nodeId:guid}/services/{serviceId:guid}/public-endpoint",
            ClearPublicEndpointAsync);
        endpoints.MapDelete("/api/admin/v1/nodes/{nodeId:guid}/services/{serviceId:guid}", DeleteAsync);
        endpoints.MapGet("/api/admin/v1/nodes/{nodeId:guid}/services/{serviceId:guid}/secrets", GetSecretsAsync);
    }

    /// <summary>
    /// Exit nodes were removed in favour of relaying; the Agent rejects the field, so refuse it at the Panel instead of
    /// saving a service that cannot start.
    /// </summary>
    internal static bool HasNoExitNode(string config)
    {
        using var json = JsonDocument.Parse(config);
        return json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("exitNodeId", out _);
    }

    /// <summary>The message to show when the upstream proxy settings are incomplete or invalid; null when they are fine.</summary>
    internal static string? UpstreamProxyError(string config) => UpstreamProxyError(config, null);

    /// <summary>
    /// Like <see cref="UpstreamProxyError(string)"/>, plus the extra lines (routes): only REALITY services can have
    /// them, since only Xray can tell users apart and route them to different exits on one port.
    /// </summary>
    internal static string? UpstreamProxyError(string config, string? backendType)
    {
        using var json = JsonDocument.Parse(config);
        if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
        var root = json.RootElement;
        if (root.TryGetProperty("routes", out var routes) && routes.ValueKind != JsonValueKind.Null)
        {
            if (backendType is not null && !BackendDefinitionCatalog.Has(backendType, BackendFeatures.Routes))
                return "这种服务不支持多条线路。";
            if (!ServiceRoute.TryParse(root, out _, out var routeError)) return routeError;
        }
        string? Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        int? port = null;
        if (root.TryGetProperty("upstreamProxyPort", out var portValue) && portValue.ValueKind != JsonValueKind.Null)
        {
            if (portValue.ValueKind != JsonValueKind.Number || !portValue.TryGetInt32(out var number))
                return "上游代理端口必须是 1 到 65535 之间的整数。";
            port = number;
        }
        return UpstreamProxy.TryCreate(Text("upstreamProxyType"), Text("upstreamProxyHost"), port,
            Text("upstreamProxyUsername"), Text("upstreamProxyPassword"), out _, out var error) ? null : error;
    }

    /// <summary>The first Agent that understands extra lines; older ones reject the unknown field and stop the service.</summary>
    internal const string RoutesMinimumAgentVersion = "0.5.34";

    /// <summary>Older Agents reject the unknown <c>ipv4Only</c> config key, so the service would stop applying.</summary>
    internal const string Ipv4OnlyMinimumAgentVersion = "0.5.36";

    internal const string FallbackLimitsMinimumAgentVersion = "0.5.44";

    /// <summary>
    /// Refuses options that the node's Agent would reject before replacing a working service.
    /// </summary>
    internal static async Task<string?> AgentSupportError(Guid nodeId, string backendType, string backendVersion, string config,
        SqliteServerRepository repository, CancellationToken ct)
    {
        var needs = new List<(string Version, string Feature)>(4);
        if (BackendDefinitionCatalog.TryGet(backendType, out var definition) && definition.MinimumAgentVersion is { } backendMinimum)
            needs.Add((backendMinimum, definition.DisplayName));
        using var document = JsonDocument.Parse(config);
        var root = document.RootElement;
        if (ServiceRoute.TryParse(root, out var routes, out _) && routes.Count > 0)
            needs.Add((RoutesMinimumAgentVersion, "多条线路"));
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("ipv4Only", out var ipv4Only)
            && ipv4Only.ValueKind == JsonValueKind.True) needs.Add((Ipv4OnlyMinimumAgentVersion, "禁用 IPv6 出口"));
        var hasLimits = false;
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in root.EnumerateObject())
            {
                if (!property.Name.StartsWith("fallback", StringComparison.OrdinalIgnoreCase)) continue;
                if (definition is null || !definition.Fields.Any(field => field.Section == "fallback" && field.Key == property.Name))
                    return "当前内核不支持该回落限速设置，请使用 Xray REALITY。";
                hasLimits = true;
            }
        }
        if (hasLimits)
        {
            if (FallbackError(root) is { } error) return error;
            if (!RealityFallback.IsSupported(backendVersion))
                return $"REALITY 回落限速需要 Xray {RealityFallback.MinimumXrayVersion} 或更新版本，请先更新内核。";
            needs.Add((FallbackLimitsMinimumAgentVersion, "REALITY 回落限速"));
        }
        if (needs.Count == 0) return null;
        var version = await repository.GetNodeAgentVersionAsync(nodeId, ct);
        if (!SemanticVersion.TryParse(version, out var current))
            return hasLimits ? "请先等待节点上报 Agent 版本，再设置 REALITY 回落限速。" : null;
        foreach (var (required, feature) in needs)
        {
            if (SemanticVersion.TryParse(required, out var minimum) && current.CompareTo(minimum) < 0)
                return $"这个节点的 Agent 是 {version}，需要更新到 {required} 或更新版本才能使用{feature}。";
        }
        return null;
    }

    private static string? FallbackError(JsonElement root)
    {
        int Read(string key)
        {
            if (!root.TryGetProperty(key, out var value)) return 0;
            return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : -1;
        }
        foreach (var (prefix, label) in new[] { ("fallbackUpload", "上传"), ("fallbackDownload", "下载") })
        {
            var rate = Read(prefix + "KiBps");
            var after = Read(prefix + "AfterKiB");
            var burst = Read(prefix + "BurstKiB");
            if (RealityFallback.IsValid(rate, after, burst)) continue;
            if (rate < 0 || after < 0 || burst < 0) return $"回落{label}限速和额度必须是 0 到 {int.MaxValue} 之间的整数。";
            if (rate == 0) return $"请先设置回落{label}限速，或清空该方向的额度。";
            return $"回落{label}突发额度不能小于每秒限速值，留空使用默认值。";
        }
        return null;
    }

    private static IResult InvalidConfig(string message) =>
        Results.Json(new ApiErrorResponse(message), ServerJsonSerializerContext.Default.ApiErrorResponse,
            statusCode: StatusCodes.Status400BadRequest);

    /// <summary>
    /// A relayed service runs on its own node while another node's Agent forwards a TCP port to it. Only Xray
    /// (TCP) is supported and the relay must be another existing node.
    /// </summary>
    internal static async Task<bool> HasValidRelayAsync(Guid nodeId, Guid serviceId, string backend, string config,
        SqliteServerRepository repository, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(config);
        var root = json.RootElement;
        var hasNode = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("relayNodeId", out var node)
            && node.ValueKind != JsonValueKind.Null;
        var hasPort = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("relayPort", out var port)
            && port.ValueKind != JsonValueKind.Null;
        if (!hasNode && !hasPort) return true;
        if (SqliteServerRepository.Relay(config) is not { } relay
            || !BackendDefinitionCatalog.Has(backend, BackendFeatures.Relay)
            || relay.NodeId == Guid.Empty || relay.NodeId == nodeId || relay.Port is < 1 or > 65535) return false;
        // Port collisions are checked per protocol, against enabled services only, by ServicePortConflicts.
        return await repository.GetNodeAsync(relay.NodeId, ct) is not null;
    }

    private static IResult PortConflict(string message) =>
        Results.Json(new ApiErrorResponse(message), ServerJsonSerializerContext.Default.ApiErrorResponse,
            statusCode: StatusCodes.Status409Conflict);

    private static async Task<IResult> ListAsync(Guid nodeId, HttpRequest request,
        AdminAuthorization authorization, SqliteServerRepository repository, BackendArtifactCatalog releaseCatalog,
        CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(request, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        if (await repository.GetNodeAsync(nodeId, cancellationToken) is null) return Results.NotFound();
        var services = await repository.GetServicesForNodeAsync(nodeId, cancellationToken);
        var response = services.Select(item => Map(item, releaseCatalog)).ToArray();
        return Results.Json(response, ServerJsonSerializerContext.Default.AdminServiceResponseArray);
    }

    /// <summary>
    /// The service's top-level secrets (passwords, REALITY private key) that the list redacts, for the editor's
    /// "show password" button. Admin only; the same values already reach admins through subscription links.
    /// </summary>
    private static async Task<IResult> GetSecretsAsync(Guid nodeId, Guid serviceId, HttpRequest request,
        AdminAuthorization authorization, SqliteServerRepository repository, CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(request, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var service = (await repository.GetServicesForNodeAsync(nodeId, cancellationToken))
            .Select(static item => item.Service)
            .FirstOrDefault(item => item.Id == serviceId);
        if (service is null) return Results.NotFound();
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (JsonNode.Parse(service.ConfigJson) is JsonObject config)
            foreach (var pair in config)
                if (IsSecretName(pair.Key) && pair.Value is JsonValue value && value.TryGetValue<string>(out var text))
                    secrets[pair.Key] = text;
                // Route secrets come back as "routes.<id>.<key>".
                else if (pair.Key == "routes" && pair.Value is JsonArray routes)
                    foreach (var route in routes.OfType<JsonObject>())
                        if (route["id"] is JsonValue id && id.TryGetValue<string>(out var routeId))
                            foreach (var field in route)
                                if (IsSecretName(field.Key) && field.Value is JsonValue secret && secret.TryGetValue<string>(out var routeText))
                                    secrets[$"routes.{routeId}.{field.Key}"] = routeText;
        request.HttpContext.Response.Headers.CacheControl = "no-store";
        return Results.Json(secrets, ServerJsonSerializerContext.Default.DictionaryStringString);
    }

    private static async Task<IResult> CreateAsync(Guid nodeId, CreateServiceRequest request, HttpRequest httpRequest,
        AdminAuthorization authorization, SqliteServerRepository repository, HyPanel.Server.Acme.AcmeWorker acme,
        TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        if (!TryValidateCreate(request, out var name, out var backendType, out var version, out var configJson))
            return Results.BadRequest();
        if (!await HasValidCertificateAsync(backendType, configJson, repository, cancellationToken) ||
            !HasValidPortHopping(backendType, configJson) ||
            !HasNoExitNode(configJson) ||
            !await HasValidRelayAsync(nodeId, Guid.Empty, backendType, configJson, repository, cancellationToken))
            return Results.BadRequest();
        if (UpstreamProxyError(configJson, backendType) is { } createProxyError) return InvalidConfig(createProxyError);
        if (await AgentSupportError(nodeId, backendType, version, configJson, repository, cancellationToken) is { } createAgentError)
            return InvalidConfig(createAgentError);
        if (ServicePortConflicts.Find(new(Guid.NewGuid(), nodeId, name, backendType, true, configJson),
                await repository.GetServiceBindingSourcesAsync(cancellationToken)) is { } conflict)
            return PortConflict(conflict);
        var now = timeProvider.GetUtcNow();
        var result = await repository.CreateServiceAsync(
            new ServiceInstanceRecord(Guid.NewGuid(), nodeId, name, backendType, version, true,
                request.ConfigSchemaVersion, configJson, now, now), cancellationToken);
        if (result.Service is null) return Results.NotFound();
        // A new service is immediately usable: groups that auto-include new services grant it to their members.
        if (BackendCapabilities.IsMultiUser(backendType))
            await repository.AddServiceToAutoGroupsAsync(result.Service.Id, cancellationToken);
        var revision = (await repository.GetNodeAsync(nodeId, cancellationToken))?.DesiredRevision ?? result.Revision;
        // An ACME certificate validated over HTTP or TLS waits for a node to answer; this one may be it.
        acme.Request();
        return Results.Json(new ServiceMutationResponse(result.Service.Id, revision),
            ServerJsonSerializerContext.Default.ServiceMutationResponse, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateAsync(Guid nodeId, Guid serviceId, UpdateServiceRequest request,
        HttpRequest httpRequest, AdminAuthorization authorization, SqliteServerRepository repository,
        HyPanel.Server.Acme.AcmeWorker acme, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var existing = (await repository.GetServicesForNodeAsync(nodeId, cancellationToken))
            .Select(static item => item.Service)
            .FirstOrDefault(service => service.Id == serviceId);
        if (existing is null) return Results.NotFound();
        if (!TryValidateUpdate(request, out var name, out var version, out var configJson)) return Results.BadRequest();
        // A service may move to another engine of the same protocol (official Hysteria2 ↔ Xray); clients keep working.
        var backendType = request.BackendType ?? existing.BackendType;
        if (backendType != existing.BackendType
            && (!BackendDefinitionCatalog.TryGet(backendType, out var target)
                || !BackendDefinitionCatalog.TryGet(existing.BackendType, out var current)
                || target.ServiceProtocol.Id != current.ServiceProtocol.Id))
            return InvalidConfig("只能在同一协议的不同内核之间切换。");
        if (!TryMergeRedactedSecrets(existing.ConfigJson, configJson, out configJson)) return Results.BadRequest();
        if (!await HasValidCertificateAsync(backendType, configJson, repository, cancellationToken) ||
            !HasValidPortHopping(backendType, configJson) ||
            !HasNoExitNode(configJson) ||
            !await HasValidRelayAsync(nodeId, serviceId, backendType, configJson, repository, cancellationToken))
            return Results.BadRequest();
        if (UpstreamProxyError(configJson, backendType) is { } updateProxyError) return InvalidConfig(updateProxyError);
        if (await AgentSupportError(nodeId, backendType, version, configJson, repository, cancellationToken) is { } updateAgentError)
            return InvalidConfig(updateAgentError);
        if (ServicePortConflicts.Find(new(serviceId, nodeId, name, backendType, request.Enabled, configJson),
                await repository.GetServiceBindingSourcesAsync(cancellationToken)) is { } conflict)
            return PortConflict(conflict);
        var now = timeProvider.GetUtcNow();
        var result = await repository.UpdateServiceAsync(
            new ServiceInstanceRecord(serviceId, nodeId, name, backendType, version, request.Enabled,
                request.ConfigSchemaVersion, configJson, existing.CreatedAtUtc, now), cancellationToken);
        if (result.Service is not null) acme.Request();
        return result.Service is null
            ? Results.NotFound()
            : Results.Json(new ServiceMutationResponse(serviceId, result.Revision),
                ServerJsonSerializerContext.Default.ServiceMutationResponse);
    }

    private static async Task<IResult> DeleteAsync(Guid nodeId, Guid serviceId, HttpRequest request,
        AdminAuthorization authorization, SqliteServerRepository repository, CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(request, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var revision = await repository.DeleteServiceAsync(nodeId, serviceId, cancellationToken);
        return revision is null
            ? Results.NotFound()
            : Results.Json(new ServiceMutationResponse(serviceId, revision.Value),
                ServerJsonSerializerContext.Default.ServiceMutationResponse);
    }

    private static async Task<IResult> SetEnabledAsync(Guid nodeId, Guid serviceId, SetServiceEnabledRequest request,
        HttpRequest httpRequest, AdminAuthorization authorization, SqliteServerRepository repository,
        CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        if (request.Enabled)
        {
            var sources = await repository.GetServiceBindingSourcesAsync(cancellationToken);
            if (sources.FirstOrDefault(item => item.Id == serviceId && item.NodeId == nodeId) is { } target &&
                ServicePortConflicts.Find(target with { Enabled = true }, sources) is { } conflict)
                return PortConflict(conflict);
        }
        var revision = await repository.SetServiceEnabledAsync(nodeId, serviceId, request.Enabled, cancellationToken);
        return revision is null
            ? Results.NotFound()
            : Results.Json(new ServiceMutationResponse(serviceId, revision.Value),
                ServerJsonSerializerContext.Default.ServiceMutationResponse);
    }

    private static async Task<IResult> SetIpv6EntryAsync(Guid nodeId, Guid serviceId, SetServiceEnabledRequest request,
        HttpRequest httpRequest, AdminAuthorization authorization, SqliteServerRepository repository,
        CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        return await repository.SetServiceIpv6EntryAsync(nodeId, serviceId, request.Enabled, cancellationToken)
            ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> RequestBackendUpdateAsync(Guid nodeId, Guid serviceId, HttpRequest request,
        AdminAuthorization authorization, SqliteServerRepository repository, BackendArtifactCatalog catalog,
        BackendReleaseSyncWorker sync, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var target = await repository.GetBackendUpdateTargetAsync(nodeId, serviceId, ct);
        if (target is null) return Results.NotFound();
        var latest = catalog.GetLatestVersion(target.BackendType);
        if (latest is null) return Results.Conflict();
        if (!SemanticVersion.TryParse(target.DesiredVersion, out var current)
            || !SemanticVersion.TryParse(latest, out var available) || current.CompareTo(available) >= 0)
            return Results.Conflict();
        await sync.EnsureCachedAsync(target.BackendType, latest, target.ReportedRid, ct);
        var revision = await repository.RequestBackendUpdateAsync(nodeId, serviceId, latest, ct);
        return revision is null ? Results.NotFound() : Results.Json(new RequestBackendUpdateResponse(latest, revision.Value),
            ServerJsonSerializerContext.Default.RequestBackendUpdateResponse);
    }

    private static async Task<IResult> SetBackendUpdatePolicyAsync(Guid nodeId, Guid serviceId,
        SetBackendUpdatePolicyRequest body, HttpRequest request, AdminAuthorization authorization,
        SqliteServerRepository repository, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        if (body.Policy is not ("Manual" or "Auto")) return Results.BadRequest();
        return await repository.SetBackendUpdatePolicyAsync(nodeId, serviceId, body.Policy, ct)
            ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> GetPublicEndpointAsync(Guid nodeId, Guid serviceId, HttpRequest request,
        AdminAuthorization authorization, SqliteServerRepository repository, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var endpoint = await repository.GetServicePublicEndpointAsync(nodeId, serviceId, ct);
        if (endpoint is not null)
        {
            return Results.Json(
                new ServicePublicEndpointResponse(endpoint.Host, endpoint.Port, endpoint.TlsServerName,
                    endpoint.UpdatedAtUtc),
                ServerJsonSerializerContext.Default.ServicePublicEndpointResponse);
        }

        var serviceExists = (await repository.GetServicesForNodeAsync(nodeId, ct))
            .Any(item => item.Service.Id == serviceId);
        return serviceExists ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> SetPublicEndpointAsync(Guid nodeId, Guid serviceId,
        ServicePublicEndpointRequest request, HttpRequest httpRequest, AdminAuthorization authorization,
        SqliteServerRepository repository, TimeProvider time, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        if (!TryHost(request.Host, out var host) || request.Port is < 1 or > 65535 ||
            !TryOptionalHost(request.TlsServerName, out var tlsServerName)) return Results.BadRequest();
        var endpoint = new ServicePublicEndpointRecord(serviceId, host, request.Port, tlsServerName, time.GetUtcNow());
        return await repository.SetServicePublicEndpointAsync(nodeId, endpoint, ct)
            ? Results.Json(new ServicePublicEndpointResponse(endpoint.Host, endpoint.Port, endpoint.TlsServerName,
                endpoint.UpdatedAtUtc), ServerJsonSerializerContext.Default.ServicePublicEndpointResponse)
            : Results.NotFound();
    }

    /// <summary>Removes a custom connection address so subscriptions fall back to the automatic one.</summary>
    private static async Task<IResult> ClearPublicEndpointAsync(Guid nodeId, Guid serviceId, HttpRequest httpRequest,
        AdminAuthorization authorization, SqliteServerRepository repository, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        await repository.ClearServicePublicEndpointAsync(nodeId, serviceId, ct);
        return Results.NoContent();
    }

    private static bool TryValidateCreate(CreateServiceRequest request, out string name, out string backendType,
        out string version, out string configJson)
        => TryValidateCreate(
            request.Name,
            request.BackendType,
            request.BackendVersion,
            request.ConfigSchemaVersion,
            request.ConfigJson,
            out name,
            out backendType,
            out version,
            out configJson);

    internal static bool TryValidateCreate(
        string? requestedName,
        string? requestedBackendType,
        string? requestedVersion,
        int configSchemaVersion,
        string? requestedConfigJson,
        out string name,
        out string backendType,
        out string version,
        out string configJson)
    {
        name = backendType = version = configJson = string.Empty;
        return configSchemaVersion == 1
               && AdminNodesEndpoints.TryNormalize(requestedName, MaximumNameLength, out name)
               && TryBackendType(requestedBackendType, out backendType)
               && AdminNodesEndpoints.TryNormalize(requestedVersion, MaximumVersionLength, out version)
               && TryNormalizeJson(requestedConfigJson, out configJson);
    }

    internal static bool TryBackendType(string? value, out string backendType)
    {
        backendType = value?.Trim().ToLowerInvariant() ?? string.Empty;
        return BackendDefinitionCatalog.TryGet(backendType, out _);
    }

    /// <summary>Port hopping is optional; when present it must be a valid port list or range set.</summary>
    internal static bool HasValidPortHopping(string backendType, string configJson)
    {
        if (!BackendDefinitionCatalog.Has(backendType, BackendFeatures.PortHopping)) return true;
        try
        {
            using var document = JsonDocument.Parse(configJson);
            if (!document.RootElement.TryGetProperty("portHopping", out var value) ||
                value.ValueKind == JsonValueKind.Null ||
                value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString())) return true;
            return value.ValueKind == JsonValueKind.String &&
                   PortSpec.TryParse(value.GetString(), out _);
        }
        catch (JsonException) { return false; }
    }

    internal static async Task<bool> HasValidCertificateAsync(string backendType, string configJson,
        SqliteServerRepository repository, CancellationToken ct)
    {
        if (!BackendDefinitionCatalog.TryGet(backendType, out var definition)
            || !definition.Has(BackendFeatures.Certificate)) return true;
        try
        {
            using var document = JsonDocument.Parse(configJson);
            if (!document.RootElement.TryGetProperty("certificateId", out var property) ||
                !Guid.TryParse(property.GetString(), out var id) ||
                await repository.GetCertificateWithKeyAsync(id, ct) is null) return false;
            // ACME certificates are obtained by the Panel and delivered like uploaded ones, so every engine takes them.
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool TryValidateUpdate(UpdateServiceRequest request, out string name, out string version,
        out string configJson)
    {
        name = version = configJson = string.Empty;
        return request.ConfigSchemaVersion > 0
               && AdminNodesEndpoints.TryNormalize(request.Name, MaximumNameLength, out name)
               && AdminNodesEndpoints.TryNormalize(request.BackendVersion, MaximumVersionLength, out version)
               && TryNormalizeJson(request.ConfigJson, out configJson);
    }

    internal static bool TryNormalizeJson(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumConfigLength) return false;
        try
        {
            using var document = JsonDocument.Parse(value);
            normalized = document.RootElement.GetRawText();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static AdminServiceResponse Map(ServiceInstanceWithRuntimeRecord item, BackendArtifactCatalog catalog)
    {
        var service = item.Service;
        var runtime = item.Runtime;
        return new AdminServiceResponse(service.Id, service.Name, service.BackendType, service.BackendVersion,
            service.Enabled, service.ConfigSchemaVersion, RedactPasswords(service.ConfigJson), service.CreatedAtUtc,
            service.UpdatedAtUtc,
            runtime is null
                ? null
                : new ServiceRuntimeResponse(runtime.Status, runtime.BackendVersion, runtime.AppliedConfigSha256,
                    runtime.TrafficUploadBytes, runtime.TrafficDownloadBytes, runtime.TrafficObservedAtUtc,
                    runtime.ObservedAtUtc, runtime.ErrorCode, runtime.ErrorMessage), service.BackendUpdatePolicy,
            catalog.GetLatestVersion(service.BackendType), service.Ipv6Entry);
    }

    internal static string RedactPasswords(string configJson)
    {
        var node = JsonNode.Parse(configJson);
        Redact(node);
        return node?.ToJsonString() ?? "null";
    }

    internal static bool TryMergeRedactedSecrets(string existingJson, string submittedJson, out string mergedJson)
    {
        mergedJson = string.Empty;
        try
        {
            var existing = JsonNode.Parse(existingJson);
            var submitted = JsonNode.Parse(submittedJson);
            MergeRedactedSecrets(existing, submitted);
            mergedJson = submitted?.ToJsonString() ?? "null";
            return mergedJson.Length <= MaximumConfigLength;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void MergeRedactedSecrets(JsonNode? existing, JsonNode? submitted)
    {
        // Lists of objects with an "id" (routes) are matched by id, so reordering or adding lines keeps passwords.
        if (existing is JsonArray existingArray && submitted is JsonArray submittedArray)
        {
            foreach (var item in submittedArray)
                if (item is JsonObject submittedItem && submittedItem["id"]?.GetValueKind() == JsonValueKind.String)
                    MergeRedactedSecrets(existingArray.OfType<JsonObject>().FirstOrDefault(candidate =>
                        candidate["id"]?.GetValueKind() == JsonValueKind.String
                        && string.Equals(candidate["id"]!.GetValue<string>(), submittedItem["id"]!.GetValue<string>(),
                            StringComparison.OrdinalIgnoreCase)), submittedItem);
            return;
        }
        if (existing is not JsonObject existingObject || submitted is not JsonObject submittedObject) return;
        foreach (var pair in submittedObject.ToArray())
        {
            if (pair.Value is JsonValue value && value.TryGetValue<string>(out var text) && text == "[REDACTED]" &&
                IsSecretName(pair.Key) && existingObject[pair.Key] is { } existingValue)
                submittedObject[pair.Key] = existingValue.DeepClone();
            else if (existingObject[pair.Key] is { } existingChild)
                MergeRedactedSecrets(existingChild, pair.Value);
        }
    }

    private static bool IsSecretName(string name) =>
        name.EndsWith("Password", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("realityPrivateKey", StringComparison.OrdinalIgnoreCase);

    private static void Redact(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (var pair in obj.ToArray())
            {
                if (IsSecretName(pair.Key))
                    obj[pair.Key] = "[REDACTED]";
                else Redact(pair.Value);
            }
        }
        else if (node is JsonArray array)
            foreach (var child in array)
                Redact(child);
    }

    private static bool TryOptionalHost(string? input, out string? value)
    {
        if (input is null)
        {
            value = null;
            return true;
        }

        value = string.Empty;
        if (!TryHost(input, out var host) || host.Length > 253) return false;
        value = host;
        return true;
    }

    private static bool TryHost(string? input, out string host)
    {
        host = string.Empty;
        if (string.IsNullOrWhiteSpace(input) || input.Length > 253 || input.Any(char.IsControl) ||
            input.Contains('/') || input.Contains('\\') || input.Contains("://", StringComparison.Ordinal) ||
            input.Any(char.IsWhiteSpace)) return false;
        if (IPAddress.TryParse(input, out _))
        {
            host = input;
            return true;
        }

        var candidate = input.EndsWith(".", StringComparison.Ordinal) ? input[..^1] : input;
        if (candidate.Length is < 1 or > 253) return false;
        foreach (var label in candidate.Split('.'))
        {
            if (label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-' ||
                label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) return false;
        }

        host = candidate;
        return true;
    }
}
