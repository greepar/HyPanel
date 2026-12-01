using System.Globalization;
using HyPanel.Server.Persistence;
using HyPanel.Shared.Contracts;

namespace HyPanel.Server.Notifications;

/// <summary>
/// Looks at the panel's state every 15 seconds and posts what changed (a node going offline, a service that cannot
/// start, a user out of traffic...) to the webhooks. Watching state instead of hooking each code path keeps the
/// rest of the panel unaware of notifications; a new event only needs a condition here.
/// </summary>
internal sealed class NotificationWatcher(
    SqliteServerRepository repository,
    WebhookDispatcher dispatcher,
    TimeProvider timeProvider,
    ILogger<NotificationWatcher> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan OfflineAfter = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan ServiceFailureHold = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan CertificateWarning = TimeSpan.FromDays(14);

    private readonly NotificationTracker tracker = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = timeProvider.GetUtcNow();
                var (conditions, healthy) = await CollectAsync(repository, now, stoppingToken);
                foreach (var notification in tracker.Step(conditions, healthy, now)) dispatcher.Publish(notification);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Checking for notification events failed.");
            }

            await Task.Delay(Interval, timeProvider, stoppingToken);
        }
    }

    internal static async Task<(List<NotificationCondition> Conditions, HashSet<string> Healthy)> CollectAsync(
        SqliteServerRepository repository, DateTimeOffset now, CancellationToken ct)
    {
        var conditions = new List<NotificationCondition>();
        var healthy = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in await repository.GetNodeObservationsAsync(ct))
        {
            var data = new Dictionary<string, string> { ["nodeId"] = node.Id.ToString("D"), ["nodeName"] = node.DisplayName };
            var link = $"#/nodes/{node.Id:D}/overview";
            var offline = node.AgentId is not null && node.LastSeenAtUtc is { } seen && now - seen >= OfflineAfter;
            if (offline)
                conditions.Add(new NotificationCondition($"node.offline:{node.Id:D}", NotificationEvents.NodeOffline,
                    "节点离线", $"节点「{node.DisplayName}」已经 {Minutes(now - node.LastSeenAtUtc!.Value)} 没有连上面板，最后在线时间 {Time(node.LastSeenAtUtc!.Value)}。",
                    data, link, RecoveryType: NotificationEvents.NodeOnline, RecoveryTitle: "节点恢复在线",
                    RecoveryMessage: $"节点「{node.DisplayName}」重新连上了面板。", HealthyKey: $"node.online:{node.Id:D}"));
            else if (node.AgentId is not null && node.LastSeenAtUtc is not null)
                healthy.Add($"node.online:{node.Id:D}");

            if (node.TrafficSuspended)
            {
                var billed = NodeTrafficBilling.Billed(node.TrafficUploadBytes, node.TrafficDownloadBytes, node.TrafficBilling);
                conditions.Add(new NotificationCondition($"node.traffic:{node.Id:D}", NotificationEvents.NodeTrafficLimitReached,
                    "节点流量达到上限",
                    $"节点「{node.DisplayName}」本期已计 {Bytes(billed)}，达到上限 {Bytes(node.TrafficLimitBytes ?? 0)}，节点上的服务已全部停止。到重置日、清零流量或调高上限后会自动恢复。",
                    data, link, RecoveryType: NotificationEvents.NodeTrafficLimitCleared, RecoveryTitle: "节点流量上限解除",
                    RecoveryMessage: $"节点「{node.DisplayName}」的流量已低于上限，服务已恢复运行。",
                    HealthyKey: $"node.unsuspended:{node.Id:D}"));
            }
            else healthy.Add($"node.unsuspended:{node.Id:D}");

            if (node.UpdateStatus == "Failed")
                conditions.Add(new NotificationCondition($"agent.update:{node.Id:D}:{node.UpdateTargetVersion}",
                    NotificationEvents.AgentUpdateFailed, "Agent 更新失败",
                    $"节点「{node.DisplayName}」的 Agent 没能更新到 {node.UpdateTargetVersion ?? "新版本"}：{node.UpdateError ?? "未知原因"}",
                    data, $"#/nodes/{node.Id:D}/settings"));
        }

        foreach (var service in await repository.GetNotificationServicesAsync(ct))
        {
            if (service.Status == (int)ServiceRuntimeStatus.Running) healthy.Add($"service:{service.Id:D}");
            if (service.Status is not ((int)ServiceRuntimeStatus.Failed or (int)ServiceRuntimeStatus.Backoff)) continue;
            var data = new Dictionary<string, string>
            {
                ["nodeId"] = service.NodeId.ToString("D"), ["nodeName"] = service.NodeName,
                ["serviceId"] = service.Id.ToString("D"), ["serviceName"] = service.Name,
            };
            if (service.ErrorMessage is { } error) data["error"] = error;
            conditions.Add(new NotificationCondition($"service:{service.Id:D}", NotificationEvents.ServiceFailed,
                "服务无法启动",
                $"节点「{service.NodeName}」上的服务「{service.Name}」没能运行：{service.ErrorMessage ?? "未知原因"}",
                data, $"#/nodes/{service.NodeId:D}/services", ServiceFailureHold,
                NotificationEvents.ServiceRecovered, "服务恢复运行",
                $"节点「{service.NodeName}」上的服务「{service.Name}」已恢复运行。"));
        }

        foreach (var user in await repository.GetNotificationUsersAsync(ct))
        {
            var data = new Dictionary<string, string> { ["userId"] = user.Id.ToString("D"), ["username"] = user.Username };
            if (user.TrafficLimitBytes is { } limit && user.UsedBytes >= limit)
                conditions.Add(new NotificationCondition($"user.traffic:{user.Id:D}", NotificationEvents.UserTrafficExceeded,
                    "用户流量用完",
                    $"用户「{user.Username}」已用 {Bytes(user.UsedBytes)}，达到上限 {Bytes(limit)}，节点已停止为该用户提供服务。",
                    data, "#/users"));
            if (user.ExpiresAtUtc is { } expires && expires <= now)
                conditions.Add(new NotificationCondition($"user.expired:{user.Id:D}:{expires.UtcTicks}",
                    NotificationEvents.UserExpired, "用户到期",
                    $"用户「{user.Username}」已于 {Time(expires)} 到期，节点已停止为该用户提供服务。", data, "#/users"));
        }

        foreach (var certificate in await repository.GetNotificationCertificatesAsync(ct))
        {
            var data = new Dictionary<string, string>
                { ["certificateId"] = certificate.Id.ToString("D"), ["certificateName"] = certificate.Name };
            if (certificate.ExpiresAtUtc is { } expires && expires > now && expires - now <= CertificateWarning)
                conditions.Add(new NotificationCondition($"certificate.expiring:{certificate.Id:D}:{expires.UtcTicks}",
                    NotificationEvents.CertificateExpiring, "证书即将到期",
                    $"证书「{certificate.Name}」将在 {Math.Max(1, (int)Math.Ceiling((expires - now).TotalDays))} 天后（{Time(expires)}）到期。",
                    data, "#/certificates"));
            if (certificate.AcmeStatus == HyPanel.Server.Acme.AcmeStatus.Failed)
                conditions.Add(new NotificationCondition($"certificate.failed:{certificate.Id:D}",
                    NotificationEvents.CertificateIssueFailed, "证书签发失败",
                    $"证书「{certificate.Name}」签发或续期失败：{certificate.AcmeError ?? "未知原因"}", data, "#/certificates"));
        }

        return (conditions, healthy);
    }

    internal static string Bytes(long value)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double size = value;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return unit == 0 ? $"{value} B" : $"{size.ToString(size >= 100 ? "0" : "0.##", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    /// <summary>Times read in Beijing time, which is what the panel's admins go by.</summary>
    internal static string Time(DateTimeOffset value) =>
        value.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "（北京时间）";

    private static string Minutes(TimeSpan value) =>
        value.TotalHours >= 1 ? $"{(int)value.TotalHours} 小时 {value.Minutes} 分钟" : $"{Math.Max(1, (int)value.TotalMinutes)} 分钟";
}
