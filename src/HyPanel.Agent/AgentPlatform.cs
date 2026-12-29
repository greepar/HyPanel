using System.Runtime.InteropServices;

namespace HyPanel.Agent;

internal static class AgentPlatform
{
    internal static string Resolve(string published)
    {
        var rid = string.IsNullOrEmpty(published) ? RuntimeInformation.RuntimeIdentifier : published;
#if AGENT_STATIC_MUSL
        return Canonical(rid);
#else
        return rid;
#endif
    }

    internal static string ForCachedRid(string rid) =>
        Canonical(rid) == BuildInfo.RuntimeIdentifier ? BuildInfo.RuntimeIdentifier : rid;

    internal static string Canonical(string rid) => rid switch
    {
        "linux-musl-x64" => "linux-x64",
        "linux-musl-arm64" => "linux-arm64",
        _ => rid
    };
}
