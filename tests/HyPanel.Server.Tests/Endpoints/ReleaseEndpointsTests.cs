using HyPanel.Server.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HyPanel.Server.Tests.Endpoints;

[TestClass]
public sealed class ReleaseEndpointsTests
{
    private const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [TestMethod]
    [DataRow("https://panel.example:8443/", "http", "https://panel.example:8443")]
    [DataRow("https://panel.example", "https", "https://panel.example")]
    [DataRow(null, "https", "https://internal.example:8080")]
    [DataRow(null, "http", null)]
    [DataRow("http://panel.example", "https", null)]
    public void InstallUrlUsesConfiguredHttpsOriginBeforeProxyRequest(string? configured, string scheme, string? expected)
    {
        var request = new DefaultHttpContext().Request;
        request.Host = new HostString("internal.example", 8080);
        request.Scheme = scheme;
        request.Headers["X-Forwarded-Proto"] = "https";
        Assert.AreEqual(expected, ReleaseEndpoints.ResolveInstallUrl(configured, request, production: true));
    }

    [TestMethod]
    public void BuildUnixBootstrap_ExportsCredentialsAndLoadsCanonicalInstaller()
    {
        var script = ReleaseEndpoints.BuildUnixBootstrap("https://panel.example", Token);
        StringAssert.Contains(script, "export HYPANEL_PANEL_URL='https://panel.example'");
        StringAssert.Contains(script, $"export HYPANEL_ENROLLMENT_TOKEN='{Token}'");
    }

    [TestMethod]
    public void BuildPowerShellBootstrap_SetsCredentialsAndLoadsCanonicalInstaller()
    {
        var script = ReleaseEndpoints.BuildPowerShellBootstrap("https://panel.example", Token);
        StringAssert.Contains(script, "$env:HYPANEL_PANEL_URL = 'https://panel.example'");
        StringAssert.Contains(script, $"$env:HYPANEL_ENROLLMENT_TOKEN = '{Token}'");
    }

    [TestMethod]
    public void BuildDockerCommand_RunsHostNetworkedAgentWithEnrollmentEnvironment()
    {
        var command = ReleaseEndpoints.BuildDockerCommand("https://panel.example", Token);
        StringAssert.StartsWith(command, "docker rm -f hypanel-agent");
        StringAssert.Contains(command, "--network host --cap-add NET_ADMIN -v hypanel-agent:/data");
        StringAssert.Contains(command, "-e HYPANEL_PANEL_URL='https://panel.example'");
        StringAssert.Contains(command, $"-e HYPANEL_ENROLLMENT_TOKEN='{Token}'");
        StringAssert.EndsWith(command, ReleaseEndpoints.AgentImage);
    }
}
