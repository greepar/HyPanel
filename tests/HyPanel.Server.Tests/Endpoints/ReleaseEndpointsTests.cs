using HyPanel.Server.Endpoints;
using HyPanel.Server.Releases;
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
    public void InstallCode_IsSixDigitsAndCanBeConsumedOnlyOnce()
    {
        var service = new InstallCodeService(TimeProvider.System);
        var code = service.Issue("unix", Token, "https://panel.example", TimeSpan.FromMinutes(15));

        Assert.AreEqual(6, code.Length);
        Assert.IsTrue(code.All(char.IsAsciiDigit));
        Assert.IsTrue(service.TryConsume(code, out var entry));
        Assert.AreEqual("unix", entry.Platform);
        Assert.AreEqual(Token, entry.EnrollmentToken);
        Assert.AreEqual("https://panel.example", entry.BaseUrl);
        Assert.IsFalse(service.TryConsume(code, out _));
    }

    [TestMethod]
    public void InstallCode_RejectsExpiredCode()
    {
        var time = new TestTimeProvider(DateTimeOffset.Parse("2026-09-12T00:00:00Z"));
        var service = new InstallCodeService(time);
        var code = service.Issue("powershell", Token, "https://panel.example", TimeSpan.FromMinutes(15));
        time.Advance(TimeSpan.FromMinutes(15));

        Assert.IsFalse(service.TryConsume(code, out _));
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

    private sealed class TestTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
        public void Advance(TimeSpan value) => utcNow += value;
    }
}
