using HyPanel.Server.Security;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HyPanel.Server.Tests.Security;

[TestClass]
public sealed class LoginThrottleTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-09-09T12:00:00+00:00");

    [TestMethod]
    public void LocksTheAddressOutOfTheAccountAfterFiveFailures()
    {
        var time = new ManualTime(Start);
        var throttle = new LoginThrottle(time);
        for (var i = 1; i <= 4; i++) Assert.AreEqual(5 - i, throttle.Failed("1.1.1.1", "admin"));
        Assert.IsNull(throttle.RetryAfter("1.1.1.1", "admin"));
        Assert.AreEqual(0, throttle.Failed("1.1.1.1", "admin"));
        Assert.AreEqual(TimeSpan.FromMinutes(15), throttle.RetryAfter("1.1.1.1", "admin"));

        Assert.IsNull(throttle.RetryAfter("2.2.2.2", "admin"), "another address can still sign in as admin");
        Assert.IsNull(throttle.RetryAfter("1.1.1.1", "alice"), "the address can still try other accounts");

        time.Now += TimeSpan.FromMinutes(15);
        Assert.IsNull(throttle.RetryAfter("1.1.1.1", "admin"));
        Assert.AreEqual(4, throttle.Failed("1.1.1.1", "admin"), "the count starts afresh after a lockout");
    }

    [TestMethod]
    public void SuccessForgetsFailuresAndOldFailuresExpire()
    {
        var time = new ManualTime(Start);
        var throttle = new LoginThrottle(time);
        throttle.Failed("1.1.1.1", "admin");
        throttle.Failed("1.1.1.1", "admin");
        throttle.Succeeded("1.1.1.1", "admin");
        Assert.AreEqual(4, throttle.Failed("1.1.1.1", "admin"));

        time.Now += TimeSpan.FromMinutes(16);
        Assert.AreEqual(4, throttle.Failed("1.1.1.1", "admin"), "failures older than the window no longer count");
    }

    [TestMethod]
    public void LocksTheAddressWhenItSpreadsGuessesOverAccounts()
    {
        var throttle = new LoginThrottle(new ManualTime(Start));
        for (var i = 0; i < 19; i++) throttle.Failed("1.1.1.1", $"user{i}");
        Assert.IsNull(throttle.RetryAfter("1.1.1.1", "someone"));
        Assert.AreEqual(0, throttle.Failed("1.1.1.1", null));
        Assert.IsNotNull(throttle.RetryAfter("1.1.1.1", "someone"));
        Assert.IsNotNull(throttle.RetryAfter("1.1.1.1", null));
        Assert.IsNull(throttle.RetryAfter("2.2.2.2", "someone"));
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
