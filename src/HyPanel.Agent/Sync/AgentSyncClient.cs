using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using HyPanel.Shared.Contracts;
using HyPanel.Shared.Serialization;

namespace HyPanel.Agent;

/// <summary>Negotiation and idle scheduling are local to the Agent's single sync loop, never persisted.</summary>
internal sealed class AgentSyncClient(HttpClient client, TimeProvider time)
{
    private static readonly TimeSpan SyncRequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WatchRequestTimeout = TimeSpan.FromSeconds(45);
    private const int MinimumCompressionBytes = 512;
    private const int MaximumIdleSeconds = 18; // The Panel marks the node offline after 30 seconds.
    private string? gzipPanel;
    private string? rejectedGzipPanel;
    private DateTimeOffset retryGzipAt;
    private AgentSyncRequest? lastIdle;
    private long sentAt;
    private int idleSeconds;

    // HTTPS negotiates HTTP/2 so the long poll and heartbeat can share a connection and header table.
    private static HttpRequestMessage Message(AgentCredentials credentials, HttpMethod method, string path)
    {
        var uri = new Uri(new Uri(credentials.PanelBaseUrl), path);
        var message = new HttpRequestMessage(method, uri);
        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            message.Version = HttpVersion.Version20;
            message.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        }
        message.Headers.Add("X-HyPanel-Agent-Id", credentials.AgentId.ToString("D"));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.AgentSecret);
        return message;
    }

    /// <summary>True on changes, false on a quiet long poll, null if this Panel has no watch endpoint.</summary>
    public async Task<bool?> WatchAsync(AgentCredentials credentials, long revision, CancellationToken ct)
    {
        using var message = Message(credentials, HttpMethod.Get, $"/api/agent/v1/watch?revision={revision}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(WatchRequestTimeout);
        using var response = await client.SendAsync(message, timeout.Token);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return null;
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        var watch = JsonSerializer.Deserialize(bytes, HyPanelJsonSerializerContext.Default.AgentWatchResponse)
                    ?? throw new JsonException("The watch response was empty.");
        return watch.Changed;
    }

    public async Task<AgentSyncResponse> SyncAsync(AgentCredentials credentials, AgentSyncRequest request, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(request, HyPanelJsonSerializerContext.Default.AgentSyncRequest);
        var compress = gzipPanel == credentials.PanelBaseUrl
                       && (rejectedGzipPanel != credentials.PanelBaseUrl || time.GetUtcNow() >= retryGzipAt);
        // A failed attempt, a different origin or a downgrade must all go back to plain JSON.
        gzipPanel = null;
        lastIdle = null;
        sentAt = time.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SyncRequestTimeout);
        using var response = await PostAsync(credentials, body, compress, timeout.Token);
        if (response.StatusCode == HttpStatusCode.Gone) throw new AgentRevokedException();
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new AgentCredentialException();
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        var result = JsonSerializer.Deserialize(bytes, HyPanelJsonSerializerContext.Default.AgentSyncResponse)
                     ?? throw new JsonException("The sync response was empty.");
        if (result.Commands is null || result.Commands.Any(command => !Enum.IsDefined(command.Type)))
            throw new JsonException("The sync response contains an unknown command type.");

        if (result.AcceptsGzip) gzipPanel = credentials.PanelBaseUrl;
        if (result.IdleSyncIntervalSeconds is > 0 and <= MaximumIdleSeconds
            && result.IdleSyncIntervalSeconds > result.SyncIntervalSeconds
            && result.DesiredRevision == request.AppliedRevision && result.DesiredState is null
            && result.Commands.Count == 0 && result.AgentUpdate is null && result.Relays is not { Count: > 0 }
            && result.ProxyTests is not { Count: > 0 } && result.AcmeChallenges is not { Count: > 0 }
            && IsQuiet(request))
        {
            lastIdle = request;
            idleSeconds = result.IdleSyncIntervalSeconds;
        }
        return result;
    }

    private async Task<HttpResponseMessage> PostAsync(AgentCredentials credentials, byte[] body, bool compress, CancellationToken ct)
    {
        using var message = Message(credentials, HttpMethod.Post, "/api/agent/v1/sync");
        message.Content = Content(body, compress);
        var response = await client.SendAsync(message, ct);
        if (message.Content.Headers.ContentEncoding.Count == 0 || response.StatusCode is not
            (HttpStatusCode.BadRequest or HttpStatusCode.UnsupportedMediaType))
            return response;

        // A reverse proxy may reject encoded bodies even though the Panel supports them. Retry the exact
        // same snapshot once (including batch IDs), never replay ambiguous failures such as a timeout or 5xx.
        response.Dispose();
        rejectedGzipPanel = credentials.PanelBaseUrl;
        retryGzipAt = time.GetUtcNow().AddHours(1);
        return await PostAsync(credentials, body, false, ct);
    }

    private static ByteArrayContent Content(byte[] body, bool compress)
    {
        ByteArrayContent? content = null;
        if (compress && body.Length >= MinimumCompressionBytes)
        {
            using var buffer = new MemoryStream();
            using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(body);
            if (buffer.Length + 32 < body.Length)
            {
                content = new ByteArrayContent(buffer.GetBuffer(), 0, (int)buffer.Length);
                content.Headers.ContentEncoding.Add("gzip");
            }
        }
        content ??= new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private static bool IsQuiet(AgentSyncRequest request) =>
        request.UsageBatches.Count == 0 && request.CommandResults.Count == 0
        && request.ServiceLogs is not { Count: > 0 } && request.AcmeChallenges is not { Count: > 0 }
        && request.ProxyTests is not { Count: > 0 } && request.AgentUpdate is null or { Status: AgentUpdateStatus.Succeeded }
        && request.Services.All(service => service.Status is ServiceRuntimeStatus.Running or ServiceRuntimeStatus.Stopped
                                          && service.ErrorCode is null && service.ErrorMessage is null);

    /// <summary>Only skip a regular metrics tick. Never defer twice or delay fresh usage, changes or a retry.</summary>
    public TimeSpan IdleDelay(AgentSyncRequest current)
    {
        var previous = lastIdle;
        lastIdle = null;
        if (previous is null || !IsQuiet(current) || previous.AppliedRevision != current.AppliedRevision
            || previous.PublicIpv4 != current.PublicIpv4 || previous.PublicIpv6 != current.PublicIpv6
            || previous.CountryCode != current.CountryCode || previous.City != current.City || previous.Region != current.Region
            || !(previous.AppliedBackendArtifacts ?? []).SequenceEqual(current.AppliedBackendArtifacts ?? [])
            || previous.AgentUpdate != current.AgentUpdate || previous.Services.Count != current.Services.Count)
            return TimeSpan.Zero;
        for (var i = 0; i < current.Services.Count; i++)
        {
            var before = previous.Services[i];
            var after = current.Services[i];
            if (before.ServiceId != after.ServiceId || before.Status != after.Status
                || before.AppliedConfigSha256 != after.AppliedConfigSha256
                || before.BackendVersion != after.BackendVersion || before.ExitCountryCode != after.ExitCountryCode
                || before.Traffic?.UploadBytes != after.Traffic?.UploadBytes
                || before.Traffic?.DownloadBytes != after.Traffic?.DownloadBytes
                || !(before.RouteExitCountries ?? []).SequenceEqual(after.RouteExitCountries ?? [])) return TimeSpan.Zero;
        }
        var remaining = TimeSpan.FromSeconds(idleSeconds) - time.GetElapsedTime(sentAt);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }
}

internal sealed class AgentCredentialException : Exception;
internal sealed class AgentRevokedException : Exception;
