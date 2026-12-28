using System.Runtime.InteropServices;

namespace HyPanel.Agent;

internal static class AgentPlatform
{
    // The old updater compares --self-test with the host RID. Keep it for backend caches too.
    internal static string Resolve(string published)
    {
#if AGENT_STATIC_MUSL
        var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        var musl = File.Exists("/etc/openwrt_release") || File.Exists("/etc/alpine-release")
            || File.Exists("/lib/ld-musl-x86_64.so.1") || File.Exists("/lib/ld-musl-aarch64.so.1");
        return musl ? $"linux-musl-{arch}" : $"linux-{arch}";
#else
        return string.IsNullOrEmpty(published) ? RuntimeInformation.RuntimeIdentifier : published;
#endif
    }
}
