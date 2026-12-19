using HyPanel.Shared.Versioning;

namespace HyPanel.Shared.Networking;

/// <summary>One direction of Xray's per-connection REALITY fallback limiter, expressed in KiB and KiB/s.</summary>
public static class RealityFallback
{
    public const string MinimumXrayVersion = "25.6.8";

    public static bool IsSupported(string version) => SemanticVersion.TryParse(version, out var current)
        && current.CompareTo(SemanticVersion.Parse(MinimumXrayVersion)) >= 0;

    // Xray treats a zero rate as disabled and a zero burst as one second's worth of traffic.
    public static bool IsValid(int rate, int after, int burst) =>
        rate == 0 ? after == 0 && burst == 0 : rate > 0 && after >= 0 && (burst == 0 || burst >= rate);
}
