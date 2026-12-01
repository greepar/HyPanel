namespace HyPanel.Server.Notifications;

/// <summary>Something worth telling the admin about, as it is posted to webhooks.</summary>
/// <param name="Link">A panel route such as <c>#/nodes/{id}/overview</c>, made absolute with the panel URL if known.</param>
internal sealed record NotificationEvent(Guid Id, string Type, string Title, string Message,
    DateTimeOffset OccurredAtUtc, IReadOnlyDictionary<string, string> Data, string? Link = null);

/// <summary>
/// The events webhooks can subscribe to. New events are added here and raised by <see cref="NotificationWatcher"/>
/// (or published directly to <see cref="WebhookDispatcher"/>); the admin page lists whatever this catalog holds.
/// </summary>
internal static class NotificationEvents
{
    public const string NodeOffline = "node.offline";
    public const string NodeOnline = "node.online";
    public const string NodeTrafficLimitReached = "node.traffic_limit_reached";
    public const string NodeTrafficLimitCleared = "node.traffic_limit_cleared";
    public const string ServiceFailed = "service.failed";
    public const string ServiceRecovered = "service.recovered";
    public const string UserTrafficExceeded = "user.traffic_exceeded";
    public const string UserExpired = "user.expired";
    public const string CertificateExpiring = "certificate.expiring";
    public const string CertificateIssueFailed = "certificate.issue_failed";
    public const string AgentUpdateFailed = "agent.update_failed";

    /// <summary>Sent by the test button only; every webhook accepts it whatever it subscribes to.</summary>
    public const string Test = "test";

    public static readonly IReadOnlyList<(string Type, string Group, string Label)> All =
    [
        (NodeOffline, "节点", "节点离线（超过 3 分钟）"),
        (NodeOnline, "节点", "节点恢复在线"),
        (NodeTrafficLimitReached, "节点", "节点流量达到上限，服务已停止"),
        (NodeTrafficLimitCleared, "节点", "节点流量上限解除，服务已恢复"),
        (AgentUpdateFailed, "节点", "Agent 更新失败"),
        (ServiceFailed, "服务", "服务无法启动（持续 1 分钟）"),
        (ServiceRecovered, "服务", "服务恢复运行"),
        (UserTrafficExceeded, "用户", "用户流量用完"),
        (UserExpired, "用户", "用户到期"),
        (CertificateExpiring, "证书", "证书 14 天内到期"),
        (CertificateIssueFailed, "证书", "证书签发或续期失败"),
    ];

    public static bool IsKnown(string type) => All.Any(item => item.Type == type);
}
