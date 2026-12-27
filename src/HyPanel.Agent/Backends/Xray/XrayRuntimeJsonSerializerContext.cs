using System.Text.Json.Serialization;
using HyPanel.Shared.Networking;

namespace HyPanel.Agent.Backends.Xray;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(XrayRuntimeConfig))]
[JsonSerializable(typeof(XrayInbound))]
internal sealed partial class XrayRuntimeJsonSerializerContext : JsonSerializerContext;

internal sealed class XrayRuntimeConfig
{
    public required XrayLog Log { get; init; }
    public required XrayApi Api { get; init; }
    public required XrayStats Stats { get; init; }
    public required XrayPolicy Policy { get; init; }
    /// <summary>Built by each protocol (see <see cref="XrayEngineProvider{TConfig}"/>), so the engine stays protocol-agnostic.</summary>
    public required System.Text.Json.Nodes.JsonNode[] Inbounds { get; init; }
    public required XrayOutbound[] Outbounds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public XrayRouting? Routing { get; init; }
}

/// <summary>Sends each route's users to that route's outbound; everyone else takes the first outbound.</summary>
internal sealed class XrayRouting
{
    public required XrayRoutingRule[] Rules { get; init; }
}

internal sealed class XrayRoutingRule
{
    public required string Type { get; init; }
    public required string[] User { get; init; }
    public required string OutboundTag { get; init; }
}

internal sealed class XrayApi
{
    public required string Tag { get; init; }
    public required string Listen { get; init; }
    public required string[] Services { get; init; }
}

internal sealed class XrayStats;

internal sealed class XrayPolicy
{
    public required Dictionary<string, XrayLevelPolicy> Levels { get; init; }
}

internal sealed class XrayLevelPolicy
{
    public required bool StatsUserUplink { get; init; }
    public required bool StatsUserDownlink { get; init; }
}

internal sealed class XrayLog
{
    public required string LogLevel { get; init; }
}

internal sealed class XrayInbound
{
    public required string Listen { get; init; }
    public required int Port { get; init; }
    public required string Protocol { get; init; }
    public required XrayInboundSettings Settings { get; init; }
    public required XrayStreamSettings StreamSettings { get; init; }
}

internal sealed class XrayInboundSettings
{
    public required XrayClient[] Clients { get; init; }
    public required string Decryption { get; init; }
}

internal sealed class XrayClient
{
    public required string Id { get; init; }
    public required string Email { get; init; }
    public required string Flow { get; init; }
    public required int Level { get; init; }
}

internal sealed class XrayStreamSettings
{
    public required string Network { get; init; }
    public required string Security { get; init; }
    public required XrayRealitySettings RealitySettings { get; init; }
}

internal sealed class XrayRealitySettings
{
    public required bool Show { get; init; }
    public required string Dest { get; init; }
    public required int Xver { get; init; }
    public required string[] ServerNames { get; init; }
    public required string PrivateKey { get; init; }
    public required string[] ShortIds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public XrayFallbackLimit? LimitFallbackUpload { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public XrayFallbackLimit? LimitFallbackDownload { get; init; }
}

internal sealed record XrayFallbackLimit(long BytesPerSec, long AfterBytes, long BurstBytesPerSec)
{
    public static XrayFallbackLimit? FromKiB(int rate, int after, int burst) =>
        rate == 0 ? null : new(rate * 1024L, after * 1024L, burst * 1024L);
}

internal sealed class XrayOutbound
{
    public required string Protocol { get; init; }
    public required string Tag { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public XrayProxyOutboundSettings? Settings { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public XrayOutboundStream? StreamSettings { get; init; }

    /// <summary>
    /// Xray sends everything through the first outbound: the upstream proxy when one is configured (it fails closed,
    /// there is no fallback to a direct connection), otherwise a direct connection.
    /// </summary>
    public static XrayOutbound[] Create(UpstreamProxy? proxy, bool ipv4Only, bool flatProxy) =>
        [For(proxy, proxy is null ? "direct" : "upstream", ipv4Only, flatProxy), new XrayOutbound { Protocol = "blackhole", Tag = "blocked" }];

    /// <summary>One way out: a direct connection, or through the proxy (failing closed when it is down).</summary>
    public static XrayOutbound For(UpstreamProxy? proxy, string tag, bool ipv4Only, bool flatProxy)
    {
        if (proxy is null)
            return new XrayOutbound
            {
                Protocol = "freedom",
                Tag = tag,
                Settings = ipv4Only ? new XrayProxyOutboundSettings { DomainStrategy = "UseIPv4" } : null
            };
        var settings = flatProxy
            ? new XrayProxyOutboundSettings
            {
                Address = proxy.Host,
                Port = proxy.Port,
                User = proxy.Username,
                Pass = proxy.Username is null ? null : proxy.Password ?? ""
            }
            : new XrayProxyOutboundSettings
            {
                Servers = [new XrayProxyServer
                {
                    Address = proxy.Host,
                    Port = proxy.Port,
                    Users = proxy.Username is null ? null : [new XrayProxyUser { User = proxy.Username, Pass = proxy.Password ?? "" }]
                }]
            };
        return new XrayOutbound
        {
            Protocol = proxy.Type == UpstreamProxy.Socks5 ? "socks" : "http",
            Tag = tag,
            Settings = settings,
            StreamSettings = proxy.Type == UpstreamProxy.Https
                ? new XrayOutboundStream { Security = "tls", TlsSettings = new XrayTlsSettings { ServerName = proxy.Host } }
                : null
        };
    }
}

/// <summary>Flat or legacy proxy settings, or a domain strategy for a direct exit.</summary>
internal sealed class XrayProxyOutboundSettings
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Address { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Port { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? User { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Pass { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public XrayProxyServer[]? Servers { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DomainStrategy { get; init; }
}

internal sealed class XrayProxyServer
{
    public required string Address { get; init; }
    public required int Port { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public XrayProxyUser[]? Users { get; init; }
}

internal sealed class XrayProxyUser
{
    public required string User { get; init; }
    public required string Pass { get; init; }
}

internal sealed class XrayOutboundStream
{
    public required string Security { get; init; }
    public required XrayTlsSettings TlsSettings { get; init; }
}

internal sealed class XrayTlsSettings
{
    public required string ServerName { get; init; }
}
