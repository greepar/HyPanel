using HyPanel.Server.Persistence;
using HyPanel.Server.Releases;
using HyPanel.Shared.Versioning;

namespace HyPanel.Server.Endpoints;

internal static class AdminNodesEndpoints
{
    private const int MaximumDisplayNameLength = 128;

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/admin/v1/nodes", CreateAsync);
        endpoints.MapPut("/api/admin/v1/nodes/{nodeId:guid}/agent-update-policy", SetUpdatePolicyAsync);
        endpoints.MapPost("/api/admin/v1/nodes/{nodeId:guid}/agent-update", RequestUpdateAsync);
        endpoints.MapPost("/api/admin/v1/nodes/agent-update", RequestBatchUpdateAsync);
        endpoints.MapPost("/api/admin/v1/agent-releases/check", CheckReleasesAsync);
        endpoints.MapDelete("/api/admin/v1/nodes/{nodeId:guid}", DeleteAsync);
        endpoints.MapPut("/api/admin/v1/nodes/{nodeId:guid}/name", RenameAsync);
        endpoints.MapPut("/api/admin/v1/nodes/{nodeId:guid}/city", SetCityAsync);
        endpoints.MapPut("/api/admin/v1/nodes/{nodeId:guid}/traffic-reset-day", SetTrafficResetDayAsync);
        endpoints.MapPost("/api/admin/v1/nodes/{nodeId:guid}/traffic-reset", ResetTrafficAsync);
        endpoints.MapPut("/api/admin/v1/nodes/{nodeId:guid}/traffic-limit", SetTrafficLimitAsync);
    }

    /// <summary>The node's monthly traffic cap; reaching it stops every service on the node until the counter resets.</summary>
    private static async Task<IResult> SetTrafficLimitAsync(Guid nodeId, SetNodeTrafficLimitRequest request,
        HttpRequest httpRequest, AdminAuthorization authorization, SqliteServerRepository repository,
        CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        if (request.LimitBytes is <= 0 || !NodeTrafficBilling.IsValid(request.Billing)) return Results.BadRequest();
        return await repository.SetNodeTrafficLimitAsync(nodeId, request.LimitBytes, request.Billing, cancellationToken)
            ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> SetTrafficResetDayAsync(Guid nodeId, SetNodeTrafficResetDayRequest request,
        HttpRequest httpRequest, AdminAuthorization authorization, SqliteServerRepository repository,
        CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        if (request.Day is not (null or >= 1 and <= 28)) return Results.BadRequest();
        return await repository.SetNodeTrafficResetDayAsync(nodeId, request.Day, cancellationToken)
            ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> ResetTrafficAsync(Guid nodeId, HttpRequest httpRequest,
        AdminAuthorization authorization, SqliteServerRepository repository, CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        return await repository.ResetNodeTrafficAsync(nodeId, cancellationToken) ? Results.NoContent() : Results.NotFound();
    }

    /// <summary>Renames a node. The name is also what subscriptions show for it (e.g. the provider's name).</summary>
    private static async Task<IResult> RenameAsync(Guid nodeId, CreateNodeRequest request, HttpRequest httpRequest,
        AdminAuthorization authorization, SqliteServerRepository repository, CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        if (!TryNormalize(request.DisplayName, MaximumDisplayNameLength, out var displayName)) return Results.BadRequest();
        return await repository.RenameNodeAsync(nodeId, displayName, cancellationToken)
            ? Results.NoContent() : Results.NotFound();
    }

    /// <summary>The city subscriptions show for the node, replacing what the IP lookup found; empty goes back to it.</summary>
    private static async Task<IResult> SetCityAsync(Guid nodeId, SetNodeCityRequest request, HttpRequest httpRequest,
        AdminAuthorization authorization, SqliteServerRepository repository, CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var city = request.City?.Trim();
        if (city is { Length: > 32 } || city?.Any(char.IsControl) == true) return Results.BadRequest();
        return await repository.SetNodeCityAsync(nodeId, string.IsNullOrEmpty(city) ? null : city, cancellationToken)
            ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> DeleteAsync(Guid nodeId, HttpRequest httpRequest,
        AdminAuthorization authorization, SqliteServerRepository repository, CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        return await repository.DeleteNodeAsync(nodeId, cancellationToken) ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> SetUpdatePolicyAsync(Guid nodeId, SetAgentUpdatePolicyRequest request,
        HttpRequest httpRequest, AdminAuthorization authorization, SqliteServerRepository repository,
        CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        if (request.Policy is not ("Manual" or "Auto")) return Results.BadRequest();
        return await repository.SetAgentUpdatePolicyAsync(nodeId, request.Policy, cancellationToken)
            ? Results.NoContent() : Results.NotFound();
    }

    /// <summary>Looks for a new Agent release now instead of waiting for the next five-minute refresh.</summary>
    private static async Task<IResult> CheckReleasesAsync(HttpRequest httpRequest, AdminAuthorization authorization,
        ReleaseSyncWorker releaseSync, ReleaseCatalog catalog, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        string? error = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            await releaseSync.RefreshAsync(timeout.Token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The catalog keeps what it had; say why the check did not get through.
            error = exception is OperationCanceledException ? "连接 GitHub 超时。" : exception.Message;
            loggers.CreateLogger("ReleaseCheck").LogWarning(exception, "Agent release check failed.");
        }
        return Results.Json(new AgentReleaseCheckResponse(catalog.Manifest?.Version, error),
            ServerJsonSerializerContext.Default.AgentReleaseCheckResponse);
    }

    private static async Task<IResult> RequestUpdateAsync(Guid nodeId, HttpRequest httpRequest,
        AdminAuthorization authorization, SqliteServerRepository repository, ReleaseCatalog catalog,
        CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var manifest = catalog.Manifest;
        if (manifest is null) return Results.Conflict();
        var observation = (await repository.GetNodeObservationsAsync(cancellationToken))
            .SingleOrDefault(item => item.Id == nodeId);
        if (observation?.AgentId is null) return Results.NotFound();
        if (!AgentUpdatePlanner.CanRequestManualUpdate(observation.ReportedVersion, manifest.Version))
            return Results.Conflict();
        var updateId = Guid.NewGuid();
        if (!await repository.RequestAgentUpdateAsync(nodeId, manifest.Version, updateId, cancellationToken))
            return Results.NotFound();
        return Results.Json(new RequestAgentUpdateResponse(updateId, manifest.Version),
            ServerJsonSerializerContext.Default.RequestAgentUpdateResponse, statusCode: StatusCodes.Status202Accepted);
    }


    private static async Task<IResult> RequestBatchUpdateAsync(BatchAgentUpdateRequest request, HttpRequest httpRequest,
        AdminAuthorization authorization, SqliteServerRepository repository, ReleaseCatalog catalog,
        CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var manifest = catalog.Manifest;
        if (manifest is null || request.NodeIds is null || request.NodeIds.Length is < 1 or > 100
            || request.NodeIds.Distinct().Count() != request.NodeIds.Length) return Results.BadRequest();
        var latest = SemanticVersion.Parse(manifest.Version);
        var eligible = (await repository.GetNodeObservationsAsync(cancellationToken))
            .Where(item => request.NodeIds.Contains(item.Id) && item.AgentId is not null
                && SemanticVersion.TryParse(item.ReportedVersion, out var current) && current.CompareTo(latest) < 0)
            .ToArray();
        var count = 0;
        foreach (var node in eligible)
            if (await repository.RequestAgentUpdateAsync(node.Id, manifest.Version, Guid.NewGuid(), cancellationToken)) count++;
        return Results.Json(new BatchAgentUpdateResponse(manifest.Version, count),
            ServerJsonSerializerContext.Default.BatchAgentUpdateResponse);
    }

    private static async Task<IResult> CreateAsync(
        HttpRequest httpRequest,
        CreateNodeRequest request,
        AdminAuthorization authorization,
        SqliteServerRepository repository,
        CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);

        if (!TryNormalize(request.DisplayName, MaximumDisplayNameLength, out var displayName))
        {
            return Results.BadRequest();
        }

        var node = await repository.CreateNodeAsync(Guid.NewGuid(), displayName, cancellationToken);
        var response = new CreateNodeResponse(node.Id, node.DisplayName, node.CreatedAtUtc);
        return Results.Json(response, ServerJsonSerializerContext.Default.CreateNodeResponse,
            statusCode: StatusCodes.Status201Created);
    }

    internal static bool TryNormalize(string? value, int maximumLength, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        normalized = value.Trim();
        return normalized.Length <= maximumLength && !ContainsControlCharacter(normalized);
    }

    private static bool ContainsControlCharacter(string value)
    {
        foreach (var character in value)
        {
            if (char.IsControl(character))
            {
                return true;
            }
        }

        return false;
    }
}
