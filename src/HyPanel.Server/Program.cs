using System.Net;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using HyPanel.Server.Backup;
using HyPanel.Server.Endpoints;
using HyPanel.Server.Live;
using HyPanel.Server.Persistence;
using HyPanel.Server.Releases;
using HyPanel.Server.Security;
using HyPanel.Server.Updates;
using HyPanel.Shared.Serialization;
using Microsoft.AspNetCore.HttpOverrides;

namespace HyPanel.Server;

public static class Program
{
    public static async Task Main(string[] args)
    {
        if (args is ["--self-test"] or ["--version"])
        {
            Console.Out.WriteLine($"{ServerBuildInfo.Version}\t{ServerBuildInfo.RuntimeIdentifier}");
            return;
        }
        var builder = WebApplication.CreateBuilder(args);
        // Per-request framework logs are noise in journald; no appsettings.json ships with the binary.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, HyPanelJsonSerializerContext.Default);
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, ServerJsonSerializerContext.Default);
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, HealthJsonSerializerContext.Default);
        });
        builder.Services.Configure<ForwardedHeadersOptions>(ConfigureForwardedHeaders);
        builder.Services.AddRequestDecompression();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<AdminTokenAuthentication>();
        builder.Services.AddSingleton<AdminAuthorization>();
        builder.Services.AddSingleton<AgentAuthentication>();
        builder.Services.AddSingleton<UserAuthentication>();
        builder.Services.AddSingleton<PasswordService>();
        builder.Services.AddSingleton<HyPanel.Server.Security.LoginThrottle>();
        builder.Services.AddSingleton<WebAuthn>();
        builder.Services.AddHostedService<TrafficResetWorker>();
        builder.Services.AddSingleton<HyPanel.Server.Notifications.WebhookDispatcher>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<HyPanel.Server.Notifications.WebhookDispatcher>());
        builder.Services.AddHostedService<HyPanel.Server.Notifications.NotificationWatcher>();
        builder.Services.AddSingleton<ProxyCredentialProtector>();
        builder.Services.AddSingleton<ServerProcessControl>();
        builder.Services.AddSingleton<ServerOperationCoordinator>();
        builder.Services.AddSingleton<BackupRestoreService>();
        builder.Services.AddHttpClient("server-update", client => client.Timeout = TimeSpan.FromMinutes(10));
        builder.Services.AddSingleton<ServerUpdateService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ServerUpdateService>());
        builder.Services.AddSingleton<SqliteConnectionFactory>();
        builder.Services.AddSingleton<SqliteMigrationRunner>();
        builder.Services.AddSingleton<SqliteServerRepository>();
        builder.Services.AddSingleton<EnrollmentService>();
        builder.Services.AddSingleton<ReleaseCatalog>();
        builder.Services.AddHttpClient("release-sync", client => client.Timeout = TimeSpan.FromMinutes(10))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = true });
        builder.Services.AddSingleton<ReleaseSyncWorker>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ReleaseSyncWorker>());
        builder.Services.AddHostedService<CertificateSourceWatcher>();
        builder.Services.AddHttpClient("acme", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("HyPanel-ACME/1.0");
        });
        builder.Services.AddSingleton<HyPanel.Server.Acme.AcmeChallengeBoard>();
        builder.Services.AddSingleton<HyPanel.Server.Proxies.ProxyTestBoard>();
        builder.Services.AddSingleton<HyPanel.Server.Acme.AcmeIssuer>();
        builder.Services.AddSingleton<HyPanel.Server.Acme.AcmeWorker>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<HyPanel.Server.Acme.AcmeWorker>());
        builder.Services.AddSingleton<BackendArtifactCatalog>();
        builder.Services.AddHttpClient("backend-release-sync", client => client.Timeout = TimeSpan.FromMinutes(10));
        // Webhook targets are chat bots and the admin's own endpoints: short timeout, redirects not followed.
        builder.Services.AddHttpClient(HyPanel.Server.Notifications.WebhookDispatcher.HttpClientName,
                client => client.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        builder.Services.AddSingleton<BackendReleaseSyncWorker>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<BackendReleaseSyncWorker>());
        builder.Services.AddSingleton<InstallCodeService>();
        builder.Services.AddSingleton<ServiceLogStore>();
        builder.Services.AddSingleton<ChangeFeed>();
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("install-code", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    static _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 10,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));
            // Password and passkey sign-in: short passwords are allowed, so guessing is bounded per client address.
            options.AddPolicy("login", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    static _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 20,
                        Window = TimeSpan.FromMinutes(5),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));
        });

        var app = builder.Build();
        Directory.CreateDirectory(ServerDataDirectory.Resolve(app.Configuration));
        if (args.Length > 0 && args[0] is "backup" or "restore")
        {
            Environment.ExitCode = await RunBackupCliAsync(args, app.Services, app.Configuration);
            return;
        }
        using var processLock = ServerProcessLock.Acquire(ServerDataDirectory.Resolve(app.Configuration));
        await app.Services.GetRequiredService<BackupRestoreService>().ApplyPendingRestoreAsync(CancellationToken.None);

        app.UseForwardedHeaders();
        app.UseRateLimiter();
        // Only the Agent heartbeat accepts compressed uploads. The middleware also bounds the expanded
        // stream by the server's request size limit. Other routes (including backups) keep their own formats.
        app.UseWhen(context => context.Request.Path.Equals(AgentSyncEndpoints.SyncPath)
                               && HttpMethods.IsPost(context.Request.Method)
                               && string.Equals(context.Request.Headers.ContentEncoding, "gzip", StringComparison.OrdinalIgnoreCase),
            branch => branch.UseRequestDecompression());
        app.UseAdminChangeSignal();

        _ = app.Services.GetRequiredService<AdminTokenAuthentication>();
        _ = app.Services.GetRequiredService<ReleaseCatalog>();
        _ = app.Services.GetRequiredService<BackendArtifactCatalog>();
        _ = app.Services.GetRequiredService<ProxyCredentialProtector>();
        await app.Services.GetRequiredService<SqliteMigrationRunner>().MigrateAsync(CancellationToken.None);
        await app.Services.GetRequiredService<SqliteServerRepository>()
            .InitializeProxyCredentialsAsync(CancellationToken.None);
        await app.Services.GetRequiredService<SqliteServerRepository>()
            .InitializeCertificatesAsync(CancellationToken.None);
        await app.Services.GetRequiredService<SqliteServerRepository>()
            .SyncAllUserBindingsAsync(CancellationToken.None);

        app.MapGet("/health", static () =>
            Results.Json(HealthResponse.Instance, HealthJsonSerializerContext.Default.HealthResponse));
        AdminNodesEndpoints.Map(app);
        AdminProxyTestEndpoints.Map(app);
        AdminServicesEndpoints.Map(app);
        AdminCertificatesEndpoints.Map(app);
        AdminBackendEndpoints.Map(app);
        AdminGroupEndpoints.Map(app);
        AdminWebhookEndpoints.Map(app);
        AdminLoginEventsEndpoints.Map(app);
        SubscriptionTemplateEndpoints.Map(app);
        SubscriptionRulesEndpoints.Map(app);
        AdminObservationEndpoints.Map(app);
        AdminHealthSummaryEndpoints.Map(app);
        AdminDiagnosticsEndpoints.Map(app);
        AdminEnrollmentTokensEndpoints.Map(app);
        AgentEnrollmentEndpoints.Map(app);
        AgentSyncEndpoints.Map(app);
        LiveEndpoints.Map(app);
        UserEndpoints.Map(app);
        PasskeyEndpoints.Map(app);
        SubscriptionEndpoints.Map(app);
        ReleaseEndpoints.Map(app);
        ServerUpdateEndpoints.Map(app);
        GlobalSettingsEndpoints.Map(app);
        AdminBackupEndpoints.Map(app);
        EmbeddedWebEndpoints.Map(app);

        await app.RunAsync();
    }

    private static async Task<int> RunBackupCliAsync(string[] args, IServiceProvider services,
        IConfiguration configuration)
    {
        var backups = services.GetRequiredService<BackupRestoreService>();
        try
        {
            if (args is ["backup"])
            {
                var value = await backups.CreateAsync(CancellationToken.None);
                Console.WriteLine(Path.Combine(backups.BackupDirectory, value.Id));
                return 0;
            }
            if (args is ["backup", "validate", var validationPath])
            {
                var value = await backups.ValidateFileAsync(validationPath, CancellationToken.None);
                Console.WriteLine(value.Valid ? "valid" : value.Error);
                return value.Valid ? 0 : 2;
            }
            if (args is ["restore", var restorePath])
            {
                using var processLock = ServerProcessLock.Acquire(ServerDataDirectory.Resolve(configuration));
                await backups.RestoreFileOfflineAsync(restorePath, CancellationToken.None);
                Console.WriteLine("restore_succeeded");
                return 0;
            }
            Console.Error.WriteLine("Usage: HyPanel.Server backup | backup validate <archive> | restore <archive>");
            return 2;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception is BackupException backup ? backup.Code : exception.Message);
            return 1;
        }
    }

    internal static void ConfigureForwardedHeaders(ForwardedHeadersOptions options)
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor |
                                   ForwardedHeaders.XForwardedProto |
                                   ForwardedHeaders.XForwardedHost;
        options.ForwardLimit = 1;
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Add(IPAddress.Loopback);
        options.KnownProxies.Add(IPAddress.IPv6Loopback);
    }
}

internal sealed record HealthResponse(string Status)
{
    public static readonly HealthResponse Instance = new("ok");
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HealthResponse))]
internal sealed partial class HealthJsonSerializerContext : JsonSerializerContext;
