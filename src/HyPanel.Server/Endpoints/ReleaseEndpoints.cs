using HyPanel.Server.Persistence;
using HyPanel.Server.Releases;
using HyPanel.Shared.Serialization;

namespace HyPanel.Server.Endpoints;

internal static class ReleaseEndpoints
{
    private static readonly TimeSpan EnrollmentTokenLifetime = TimeSpan.FromMinutes(15);

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/releases/v1/manifest", GetManifest);
        endpoints.MapGet("/api/releases/v1/assets/{fileName}", GetAsset);
        endpoints.MapGet("/api/backend-releases/v1/assets/{fileName}", GetBackendAssetAsync);
        endpoints.MapGet("/install.sh", GetUnixInstaller);
        endpoints.MapGet("/install.ps1", GetPowerShellInstaller);
        endpoints.MapGet("/i/{code}", GetBootstrapInstaller).RequireRateLimiting("install-code");
        endpoints.MapPost("/api/admin/v1/nodes/{nodeId:guid}/install-command", CreateInstallCommandAsync);
    }

    private static IResult GetManifest(ReleaseCatalog catalog) =>
        catalog.Manifest is null
            ? Results.NotFound()
            : Results.Json(catalog.Manifest,
                HyPanelJsonSerializerContext.Default.AgentReleaseManifest);

    private static IResult GetAsset(string fileName, ReleaseCatalog catalog)
    {
        return catalog.TryGetAssetPath(fileName, out var path)
            ? Results.File(path, enableRangeProcessing: true)
            : Results.NotFound();
    }

    private static async Task<IResult> GetBackendAssetAsync(
        string fileName,
        HttpRequest request,
        AgentAuthentication authentication,
        BackendArtifactCatalog catalog,
        CancellationToken cancellationToken)
    {
        if (await authentication.AuthenticateAsync(request, cancellationToken) is null)
        {
            return Results.Unauthorized();
        }

        return catalog.TryGetAssetPath(fileName, out var path)
            ? Results.File(path, enableRangeProcessing: true)
            : Results.NotFound();
    }

    private static IResult GetUnixInstaller(ReleaseCatalog catalog) =>
        GetScript(catalog, "install.sh", "text/x-shellscript");

    private static IResult GetPowerShellInstaller(ReleaseCatalog catalog) =>
        GetScript(catalog, "install.ps1", "text/plain");

    private static async Task<IResult> GetBootstrapInstaller(
        string code,
        HttpResponse response,
        InstallCodeService installCodes,
        SqliteServerRepository repository,
        CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers.Pragma = "no-cache";
        response.Headers["Referrer-Policy"] = "no-referrer";
        var entry = await installCodes.LookupAsync(code, repository, cancellationToken);
        if (entry is null) return Results.NotFound();
        var script = entry.Platform == "unix"
            ? BuildUnixBootstrap(entry.BaseUrl, entry.EnrollmentToken)
            : BuildPowerShellBootstrap(entry.BaseUrl, entry.EnrollmentToken);
        return Results.Text(script, "text/plain; charset=utf-8");
    }

    private static IResult GetScript(ReleaseCatalog catalog, string fileName, string contentType)
    {
        var path = catalog.GetFixedScriptPath(fileName);
        return File.Exists(path) ? Results.File(path, contentType) : Results.NotFound();
    }

    private static async Task<IResult> CreateInstallCommandAsync(
        Guid nodeId,
        InstallCommandRequest request,
        HttpRequest httpRequest,
        IHostEnvironment environment,
        AdminAuthorization authorization,
        SqliteServerRepository repository,
        EnrollmentService enrollmentService,
        InstallCodeService installCodes,
        CancellationToken cancellationToken)
    {
        var access = await authorization.AuthorizeAsync(httpRequest, cancellationToken);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);

        if (request.Platform is not ("unix" or "powershell" or "docker"))
        {
            return InstallError("不支持该安装平台，请选择 Unix、PowerShell 或 Docker。");
        }

        if (await repository.GetNodeAsync(nodeId, cancellationToken) is null)
        {
            return Results.NotFound();
        }

        var configured = (await repository.GetGlobalSettingsAsync(cancellationToken)).PanelUrl;
        var baseUrl = ResolveInstallUrl(configured, httpRequest, environment.IsProduction());
        if (baseUrl is null)
            return InstallError(string.IsNullOrWhiteSpace(configured)
                ? "无法确认面板的 HTTPS 地址。请在「设置」中填写面板地址，或检查反向代理的 X-Forwarded-Proto 和 Host。"
                : "面板地址无效。请在「设置」中填写不带路径的 HTTPS 地址。");

        var token = await enrollmentService.IssueTokenAsync(nodeId, EnrollmentTokenLifetime, cancellationToken);
        if (request.Platform == "docker")
        {
            // The container enrols on first start, so the token goes straight into its environment.
            return Results.Json(new InstallCommandResponse(BuildDockerCommand(baseUrl, token.PlaintextToken)),
                ServerJsonSerializerContext.Default.InstallCommandResponse);
        }

        var installUrl = baseUrl + "/i/" + installCodes.Issue(
            request.Platform, token, baseUrl);
        var command = request.Platform == "unix"
            ? $"(bootstrap=$(curl -fsSL {ShellQuote(installUrl)}) && printf '%s\\n' \"$bootstrap\" | bash)"
            : $"irm {installUrl} | iex";
        return Results.Json(new InstallCommandResponse(command),
            ServerJsonSerializerContext.Default.InstallCommandResponse);
    }

    private static IResult InstallError(string message) =>
        Results.Json(new ApiErrorResponse(message), ServerJsonSerializerContext.Default.ApiErrorResponse,
            statusCode: StatusCodes.Status400BadRequest);

    internal static string? ResolveInstallUrl(string? configured, HttpRequest request, bool production)
    {
        // TLS may terminate at a proxy. Prefer the administrator's validated public origin.
        if (!string.IsNullOrWhiteSpace(configured))
            return PanelAddress.TryNormalize(configured, out var origin) ? origin : null;

        if ((production &&
             !string.Equals(request.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            || !Uri.CheckSchemeName(request.Scheme)
            || !request.Host.HasValue)
        {
            return null;
        }

        try
        {
            var builder = new UriBuilder(request.Scheme, request.Host.Host, request.Host.Port ?? -1);
            return builder.Uri.GetLeftPart(UriPartial.Authority);
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    private static string ShellQuote(string value) =>
        "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private static string PowerShellQuote(string value) =>
        "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    internal static string BuildUnixBootstrap(string baseUrl, string token) =>
        "#!/bin/sh\n" +
        "set -eu\n" +
        $"export HYPANEL_PANEL_URL={ShellQuote(baseUrl)}\n" +
        $"export HYPANEL_ENROLLMENT_TOKEN={ShellQuote(token)}\n" +
        $"installer=$(curl -fsSL {ShellQuote(baseUrl + "/install.sh")})\n" +
        "printf '%s\\n' \"$installer\" | sh\n";

    internal const string AgentImage = "ghcr.io/greepar/hypanel-agent:latest";

    /// <summary>
    /// Host networking lets the services the Panel deploys listen on any port; NET_ADMIN covers Hysteria2 port
    /// hopping.  <c>docker rm -f</c> first makes the same command work as a reinstall.
    /// </summary>
    internal static string BuildDockerCommand(string baseUrl, string token) =>
        "docker rm -f hypanel-agent >/dev/null 2>&1; " +
        "docker run -d --name hypanel-agent --restart unless-stopped --network host --cap-add NET_ADMIN " +
        "-v hypanel-agent:/data " +
        $"-e HYPANEL_PANEL_URL={ShellQuote(baseUrl)} -e HYPANEL_ENROLLMENT_TOKEN={ShellQuote(token)} " +
        AgentImage;

    internal static string BuildPowerShellBootstrap(string baseUrl, string token) =>
        $"$env:HYPANEL_PANEL_URL = {PowerShellQuote(baseUrl)}\n" +
        $"$env:HYPANEL_ENROLLMENT_TOKEN = {PowerShellQuote(token)}\n" +
        $"irm {PowerShellQuote(baseUrl + "/install.ps1")} | iex\n";
}
