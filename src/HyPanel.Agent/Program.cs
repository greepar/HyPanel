using System.Runtime.InteropServices;
using HyPanel.Agent.Backends;
using HyPanel.Agent.Backends.Hysteria2;
using HyPanel.Agent.Backends.Infrastructure;
using HyPanel.Agent.Backends.Mihomo;
using HyPanel.Agent.Backends.Xray;
using HyPanel.Agent.Networking;
using HyPanel.Agent.Reconciliation;
using HyPanel.Agent.Updates;

namespace HyPanel.Agent;

public static class Program
{
    public static async Task Main(string[] args)
    {
        if (AgentUpdateEntrypoint.TryRun(args, out var exitCode))
        {
            Environment.ExitCode = await exitCode;
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            // Keep the service control manager handshake and Windows event logging.
            var builder = Host.CreateApplicationBuilder(args);
            builder.Services.AddWindowsService(options => options.ServiceName = "HyPanelAgent");
            builder.Services.AddHostedService<WindowsWorker>();
            await builder.Build().RunAsync();
            return;
        }

        using var stopping = new CancellationTokenSource();
        void Stop(PosixSignalContext signal)
        {
            signal.Cancel = true;
            stopping.Cancel();
        }
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var quit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, Stop);
        using var config = new ConfigurationManager();
        config.AddEnvironmentVariables("DOTNET_");
        if (args.Length != 0) config.AddCommandLine(args);
        var environment = config["environment"] ?? Environments.Production;
        var root = config["contentRoot"] ?? Directory.GetCurrentDirectory();
        var settings = $"appsettings.{environment}.json";
        if (File.Exists(Path.Combine(root, "appsettings.json")) || File.Exists(Path.Combine(root, settings)))
        {
            config.SetBasePath(Path.GetFullPath(root))
                .AddJsonFile("appsettings.json", optional: true)
                .AddJsonFile(settings, optional: true);
        }
        config.AddEnvironmentVariables();
        if (args.Length != 0) config.AddCommandLine(args);
        try
        {
            await RunAsync(config, environment.Equals(Environments.Development, StringComparison.OrdinalIgnoreCase),
                null, stopping.Cancel, stopping.Token);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Agent stopped: {exception.Message}");
            Environment.ExitCode = 1;
        }
    }

    private sealed class WindowsWorker(IConfiguration config, IHostEnvironment environment,
        ILoggerFactory logs, IHostApplicationLifetime lifetime) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            Program.RunAsync(config, environment.IsDevelopment(), logs, lifetime.StopApplication, stoppingToken);
    }

    // Keep resource ownership here so shutdown drains supervised processes and listeners.
    private static async Task RunAsync(IConfiguration config, bool development, ILoggerFactory? logs,
        Action stopApplication, CancellationToken token)
    {
        ILogger<T> Log<T>() => logs?.CreateLogger<T>() ?? new AgentConsoleLogger<T>(config);
        var options = AgentEnrollmentOptions.FromConfiguration(config);
        var clock = TimeProvider.System;
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
            { Timeout = Timeout.InfiniteTimeSpan };
        var credentials = new AgentCredentialStore(options, Log<AgentCredentialStore>());
        var identity = new AgentIdentityManager(credentials, new EnrollmentClient(http), options, development,
            Log<AgentIdentityManager>());
        var state = new AgentStateStore(options);
        var usage = new AgentUsageStateStore(options);
        var updates = new AgentUpdateStateStore(options);
        var instances = new BackendInstanceStore(options);
        var providers = new BackendProviderRegistry([
            new Hysteria2Provider(http, clock, instances),
            new XrayProvider(clock),
            new XrayHysteria2Provider(clock, instances),
            new MihomoRealityProvider(http, clock),
            new MihomoAnyTlsProvider(http, clock, instances),
            new MihomoShadowsocksProvider(http, clock)
        ]);
        var binaries = new BackendBinaryManager(options, credentials, http, development, Log<BackendBinaryManager>(), clock);
        await using var supervisor = new BackendProcessSupervisor(Log<BackendProcessSupervisor>());
        using var udp = new UdpPortRelay(Log<UdpPortRelay>());
        using var tcp = new TcpPortRelay(Log<TcpPortRelay>());
        using var acme = new AcmeChallengeResponder();
        var reconciler = new ServiceReconciler(providers, binaries, instances, supervisor, state, usage, clock,
            Log<ServiceReconciler>());
        var updater = new AgentUpdater(Log<AgentUpdater>(), http, updates, supervisor, reconciler, stopApplication);
        var worker = new SyncWorker(Log<SyncWorker>(), identity, credentials, state, new AgentCommandStateStore(options),
            usage, updates, updater, new NodeMetricsCollector(options, clock), new PublicIpv4Resolver(http, clock),
            new PublicIpv6Resolver(clock), new UpstreamExitCountryProbe(Log<UpstreamExitCountryProbe>(), clock),
            new ServiceLogCollector(supervisor, instances), reconciler, supervisor,
            new PortHoppingManager(Log<PortHoppingManager>(), config, udp, providers), tcp,
            new FirewallManager(Log<FirewallManager>(), options, time: clock), acme, new ProxyTester(Log<ProxyTester>()),
            options, http, clock, stopApplication);
        await worker.RunAsync(token);
    }
}
