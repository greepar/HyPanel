using HyPanel.Server.Backends;

namespace HyPanel.Server.Persistence;

internal sealed record NodeRecord(Guid Id, string DisplayName, long DesiredRevision, DateTimeOffset CreatedAtUtc);

internal sealed record AgentRecord(
    Guid Id,
    Guid NodeId,
    DateTimeOffset EnrolledAtUtc,
    DateTimeOffset? LastSeenAtUtc,
    string? ReportedVersion,
    string? ReportedPlatform,
    long AppliedRevision,
    string? LatestMetricSnapshotJson,
    string? PublicIpv4 = null);

internal sealed record EnrollmentTokenRecord(
    Guid Id,
    Guid NodeId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset? ConsumedAtUtc,
    Guid? ConsumedByAgentId);

internal sealed record AgentCommandRecord(
    Guid Id,
    Guid AgentId,
    string Type,
    string Status,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset? ExpiresAtUtc,
    Guid? TargetServiceId,
    string? Output);

internal sealed record EnrollmentTokenIssue(EnrollmentTokenRecord Token, string PlaintextToken);

internal sealed record AgentEnrollmentResult(Guid AgentId, Guid NodeId);

internal sealed record AgentAuthenticationRecord(Guid AgentId, Guid NodeId, byte[] SecretHash);

internal sealed record NodeObservationRecord(
    Guid Id,
    string DisplayName,
    long DesiredRevision,
    Guid? AgentId,
    DateTimeOffset? LastSeenAtUtc,
    string? ReportedVersion,
    string? ReportedPlatform,
    long? AppliedRevision,
    string? LatestMetricSnapshotJson = null,
    string AgentUpdatePolicy = "Manual",
    string? DesiredAgentVersion = null,
    Guid? AgentUpdateId = null,
    string? UpdateStatus = null,
    string? UpdateTargetVersion = null,
    DateTimeOffset? UpdateStartedAtUtc = null,
    string? UpdateError = null,
    string? PublicIpv4 = null,
    string? CountryCode = null,
    string? PublicIpv6 = null,
    long TrafficUploadBytes = 0,
    long TrafficDownloadBytes = 0,
    int? TrafficResetDay = null,
    DateTimeOffset? TrafficPeriodStartUtc = null,
    string? City = null,
    string? Region = null,
    string? CityOverride = null,
    long? TrafficLimitBytes = null,
    string TrafficBilling = NodeTrafficBilling.Both,
    bool TrafficSuspended = false);

/// <summary>How the node's provider bills traffic, which sets how proxy traffic counts against the node's cap.</summary>
internal static class NodeTrafficBilling
{
    /// <summary>In and out both billed: each proxied byte crosses the network card twice, so it counts double.</summary>
    public const string Both = "Both";

    /// <summary>Only outbound billed: each proxied byte leaves the node once.</summary>
    public const string Outbound = "Outbound";

    public static bool IsValid(string? value) => value is Both or Outbound;

    /// <summary>The traffic the provider bills for this much proxy traffic; saturates instead of overflowing.</summary>
    public static long Billed(long uploadBytes, long downloadBytes, string billing)
    {
        var total = uploadBytes > long.MaxValue - downloadBytes ? long.MaxValue : uploadBytes + downloadBytes;
        return billing == Both ? (total > long.MaxValue / 2 ? long.MaxValue : total * 2) : total;
    }
}

internal sealed record AgentUpdateTargetRecord(
    Guid NodeId,
    Guid AgentId,
    string ReportedVersion,
    string ReportedRid,
    string Policy,
    string? DesiredVersion,
    Guid? UpdateId);

internal sealed record ServiceInstanceRecord(
    Guid Id,
    Guid NodeId,
    string Name,
    string BackendType,
    string BackendVersion,
    bool Enabled,
    int ConfigSchemaVersion,
    string ConfigJson,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string BackendUpdatePolicy = "Manual",
    bool Ipv6Entry = true);

internal sealed record BackendUpdateTargetRecord(Guid NodeId, Guid ServiceId, string BackendType,
    string DesiredVersion, string ReportedRid, string Policy);
internal sealed record GlobalSettingsRecord(string AgentUpdateDefaultPolicy, string BackendUpdateDefaultPolicy,
    string? GithubMirrorBaseUrl, DateTimeOffset UpdatedAtUtc, string? PanelUrl = null);
/// <summary>
/// A TLS certificate source. <c>Upload</c> carries PEM (validity/fingerprint known); <c>Path</c> and <c>Acme</c> carry
/// the domain in <see cref="San"/> (<c>DNS:name</c>) so subscriptions can derive SNI the same way.
/// </summary>
internal sealed record CertificateRecord(Guid Id, string Name, string Kind, string? CertificatePem,
    DateTimeOffset CreatedAtUtc, DateTimeOffset? NotBeforeUtc, DateTimeOffset? ExpiresAtUtc, string? Fingerprint,
    string? Subject, string San, int UsedBy, string? PrivateKeyPem = null, string? CertificatePath = null,
    string? PrivateKeyPath = null, string? AcmeEmail = null, string? AcmeChallenge = null,
    string? AcmeDnsToken = null, bool HasAcmeDnsToken = false, DateTimeOffset? SourceCheckedAtUtc = null,
    string? SourceError = null, string? AcmeStatus = null, string? AcmeError = null, DateTimeOffset? AcmeAttemptedAtUtc = null);

internal sealed record ServiceRuntimeStateRecord(
    Guid ServiceId,
    int Status,
    string? BackendVersion,
    string? AppliedConfigSha256,
    long? TrafficUploadBytes,
    long? TrafficDownloadBytes,
    DateTimeOffset? TrafficObservedAtUtc,
    DateTimeOffset ObservedAtUtc,
    string? ErrorCode,
    string? ErrorMessage);

internal sealed record ServiceInstanceWithRuntimeRecord(ServiceInstanceRecord Service, ServiceRuntimeStateRecord? Runtime);

internal sealed record HealthServiceRecord(
    Guid Id,
    Guid NodeId,
    string Name,
    int? RuntimeStatus,
    string? ErrorCode,
    string? ErrorMessage);


internal sealed record ServicePublicEndpointRecord(
    Guid ServiceId,
    string Host,
    int Port,
    string? TlsServerName,
    DateTimeOffset UpdatedAtUtc);

internal sealed record SubscriptionServiceRecord(
    Guid UserId,
    Guid ServiceId,
    string Name,
    string BackendType,
    string ConfigJson,
    string Credential,
    ServicePublicEndpointRecord PublicEndpoint,
    string? PinnedCertificateSha256 = null,
    IReadOnlyList<SubscriptionRouteEntry>? Routes = null,
    bool IncludeDefault = true,
    SubscriptionGroup DefaultGroup = SubscriptionGroup.Direct);

/// <summary>An extra line of a REALITY service as a subscription entry: same server, its own name and UUID.</summary>
internal sealed record SubscriptionRouteEntry(Guid RouteId, string Name,
    SubscriptionGroup Group = SubscriptionGroup.Direct);

/// <summary>The period a user's latest traffic reset closed, with what each service carried in it.</summary>
internal sealed record PreviousUsagePeriodRecord(Guid UserId, DateTimeOffset StartUtc, DateTimeOffset EndUtc,
    IReadOnlyList<PreviousUsageEntryRecord> Entries);

internal sealed record PreviousUsageEntryRecord(Guid ServiceId, string NodeName, string ServiceName, string? CountryCode,
    long UploadBytes, long DownloadBytes);
