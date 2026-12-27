using HyPanel.Agent;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HyPanel.Agent.Tests;

[TestClass]
public sealed class NodeMetricsCollectorTests
{
    private sealed class Clock : TimeProvider
    {
        public long Seconds { get; set; }
        public override long GetTimestamp() => Seconds;
        public override long TimestampFrequency => 1;
    }

    [TestMethod]
    public void Collect_CoalescesEarlyWakeupsAndInvalidatesPortsOnChange()
    {
        var clock = new Clock();
        var collector = new NodeMetricsCollector(new AgentEnrollmentOptions(null, null, Path.GetTempPath()), clock);
        var initial = collector.Collect();
        clock.Seconds = 2;
        Assert.AreSame(initial, collector.Collect());
        clock.Seconds = 8;
        var next = collector.Collect();
        Assert.AreNotSame(initial, next);
        Assert.AreSame(initial.ListeningTcpPorts, next.ListeningTcpPorts);
        Assert.AreSame(initial.ListeningUdpPorts, next.ListeningUdpPorts);
        collector.Invalidate();
        Assert.AreNotSame(next, collector.Collect());
    }

    [TestMethod]
    public void Collect_ContinuousSamplesRemainWithinFrozenBounds()
    {
        var options = new AgentEnrollmentOptions(null, null, Path.Combine(Path.GetTempPath(), "HyPanel.Agent.Tests", Guid.NewGuid().ToString("N")));
        var collector = new NodeMetricsCollector(options, TimeProvider.System);

        for (var sample = 0; sample < 5; sample++)
        {
            var metrics = collector.Collect();

            Assert.IsTrue(double.IsFinite(metrics.CpuUsagePercent));
            Assert.IsTrue(metrics.CpuUsagePercent is >= 0 and <= 100);
            Assert.IsTrue(metrics.UptimeSeconds >= 0);
            Assert.IsTrue(metrics.MemoryTotalBytes >= 0);
            Assert.IsTrue(metrics.MemoryAvailableBytes >= 0);
            Assert.IsTrue(metrics.MemoryAvailableBytes <= metrics.MemoryTotalBytes);
            Assert.IsTrue(metrics.DiskTotalBytes >= 0);
            Assert.IsTrue(metrics.DiskAvailableBytes >= 0);
            Assert.IsTrue(metrics.DiskAvailableBytes <= metrics.DiskTotalBytes);
            Assert.IsTrue(metrics.NetworkUploadBytes >= 0);
            Assert.IsTrue(metrics.NetworkDownloadBytes >= 0);
            if (OperatingSystem.IsMacOS())
            {
                Assert.AreEqual(0d, metrics.CpuUsagePercent);
                Assert.AreEqual(0L, metrics.NetworkUploadBytes);
                Assert.AreEqual(0L, metrics.NetworkDownloadBytes);
            }
            Assert.IsTrue(Math.Abs(metrics.UptimeSeconds - Environment.TickCount64 / 1000) <= 2,
                "Uptime must represent the host/container clock, not Agent process lifetime.");
        }
    }
}
