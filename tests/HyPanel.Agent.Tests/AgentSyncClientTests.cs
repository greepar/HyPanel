using System.IO.Compression;
using System.Net;
using System.Text.Json;
using HyPanel.Shared.Contracts;
using HyPanel.Shared.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HyPanel.Agent.Tests;

[TestClass]
public sealed class AgentSyncClientTests
{
    private static readonly AgentCredentials Credentials = new("https://panel.example", Guid.NewGuid(), "test", Guid.NewGuid(), 8);
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-19T14:00:00Z");
    private static readonly AgentSyncResponse Quiet = new(12, null, [], [], 8, AcceptsGzip: true, IdleSyncIntervalSeconds: 16);

    [TestMethod]
    public async Task SyncAsync_NegotiatesPerPanelAndReducesTwoServiceHeartbeat()
    {
        var handler = new Panel();
        using var http = new HttpClient(handler);
        var client = new AgentSyncClient(http, new Clock());
        var request = Heartbeat();
        await client.SyncAsync(Credentials, request, CancellationToken.None);
        await client.SyncAsync(Credentials, request, CancellationToken.None);
        var plain = handler.Sent[0];
        var gzip = handler.Sent[1];
        Console.WriteLine($"Two services, request body: {plain.Size} B -> {gzip.Size} B");
        Assert.IsFalse(plain.Compressed);
        Assert.IsTrue(gzip.Compressed);
        Assert.IsLessThan(plain.Size * 2 / 3, gzip.Size);
        CollectionAssert.AreEqual(plain.Json, gzip.Json);

        handler.Legacy = true;
        var moved = Credentials with { PanelBaseUrl = "https://other.example" };
        await client.SyncAsync(moved, request, CancellationToken.None);
        await client.SyncAsync(moved, request, CancellationToken.None);
        Assert.IsFalse(handler.Sent[2].Compressed);
        Assert.IsFalse(handler.Sent[3].Compressed);
        Assert.AreEqual(TimeSpan.Zero, client.IdleDelay(request));
    }

    [TestMethod]
    public async Task WatchAsync_DistinguishesChangesQuietLegacyAndInvalidReplies()
    {
        var handler = new Panel();
        using var http = new HttpClient(handler);
        var client = new AgentSyncClient(http, new Clock());
        Assert.AreEqual(false, await client.WatchAsync(Credentials, 12, CancellationToken.None));
        handler.WatchReply = """{"changed":true}""";
        Assert.AreEqual(true, await client.WatchAsync(Credentials, 12, CancellationToken.None));
        handler.WatchReply = null;
        Assert.IsNull(await client.WatchAsync(Credentials, 12, CancellationToken.None));
        handler.WatchReply = "null";
        await Assert.ThrowsExactlyAsync<JsonException>(() => client.WatchAsync(Credentials, 12, CancellationToken.None));
    }

    [TestMethod]
    [DataRow(HttpStatusCode.UnsupportedMediaType)]
    [DataRow(HttpStatusCode.BadRequest)]
    public async Task SyncAsync_RejectedGzipReusesBatchAndPausesCompression(HttpStatusCode rejection)
    {
        var handler = new Panel();
        using var http = new HttpClient(handler);
        var clock = new Clock();
        var client = new AgentSyncClient(http, clock);
        var request = Heartbeat();
        await client.SyncAsync(Credentials, request, CancellationToken.None);
        var id = Guid.NewGuid();
        var usage = new UsageBatch(id, Now, [new UserUsageDelta(Guid.NewGuid(), request.Services[0].ServiceId, 15, 2500)]);
        handler.Failure = rejection;
        handler.Response = Quiet with { AcceptedUsageBatchIds = [id] };
        var result = await client.SyncAsync(Credentials, request with { UsageBatches = [usage] }, CancellationToken.None);
        Assert.AreEqual(id, result.AcceptedUsageBatchIds.Single());
        Assert.HasCount(3, handler.Sent);
        Assert.IsTrue(handler.Sent[1].Compressed);
        Assert.IsFalse(handler.Sent[2].Compressed);
        CollectionAssert.AreEqual(handler.Sent[1].Json, handler.Sent[2].Json);
        var sent = JsonSerializer.Deserialize(handler.Sent[2].Json, HyPanelJsonSerializerContext.Default.AgentSyncRequest);
        Assert.AreEqual(id, sent!.UsageBatches.Single().BatchId);
        handler.Response = Quiet;
        await client.SyncAsync(Credentials, request, CancellationToken.None);
        Assert.IsFalse(handler.Sent[3].Compressed);
        var moved = Credentials with { PanelBaseUrl = "https://other.example" };
        await client.SyncAsync(moved, request, CancellationToken.None);
        await client.SyncAsync(moved, request, CancellationToken.None);
        Assert.IsFalse(handler.Sent[4].Compressed);
        Assert.IsTrue(handler.Sent[5].Compressed);
        await client.SyncAsync(Credentials, request, CancellationToken.None);
        clock.Advance(3601);
        await client.SyncAsync(Credentials, request, CancellationToken.None);
        Assert.IsTrue(handler.Sent[^1].Compressed);
    }

    [TestMethod]
    public async Task SyncAsync_ServerFailureDoesNotReplayOrDeferRetry()
    {
        var handler = new Panel();
        using var http = new HttpClient(handler);
        var client = new AgentSyncClient(http, new Clock());
        var request = Heartbeat();
        await client.SyncAsync(Credentials, request, CancellationToken.None);
        handler.Failure = HttpStatusCode.BadGateway;
        var ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.SyncAsync(Credentials, request, CancellationToken.None));
        Assert.AreEqual(HttpStatusCode.BadGateway, ex.StatusCode);
        Assert.HasCount(2, handler.Sent);
        Assert.AreEqual(TimeSpan.Zero, client.IdleDelay(request));
        await client.SyncAsync(Credentials, request, CancellationToken.None);
        Assert.IsFalse(handler.Sent[2].Compressed);
    }

    [TestMethod]
    public async Task IdleDelay_OnlyDefersOneMetricsTickAndCountsElapsedTime()
    {
        var handler = new Panel();
        using var http = new HttpClient(handler);
        var clock = new Clock();
        var client = new AgentSyncClient(http, clock);
        var request = Heartbeat();
        Assert.AreEqual(TimeSpan.Zero, client.IdleDelay(request));
        await client.SyncAsync(Credentials, request, CancellationToken.None);
        clock.Advance(9);
        var tick = request with
        {
            Metrics = request.Metrics with { CpuUsagePercent = 3, NetworkDownloadBytes = 5432100 },
            Services = [.. request.Services.Select(s => s with
            {
                ObservedAt = Now.AddSeconds(9), Traffic = s.Traffic! with { ObservedAt = Now.AddSeconds(9) }
            })]
        };
        Assert.AreEqual(TimeSpan.FromSeconds(7), client.IdleDelay(tick));
        Assert.AreEqual(TimeSpan.Zero, client.IdleDelay(tick));
        await client.SyncAsync(Credentials, request, CancellationToken.None);
        clock.Advance(17);
        Assert.AreEqual(TimeSpan.Zero, client.IdleDelay(tick));
        handler.Response = Quiet with { IdleSyncIntervalSeconds = 30 };
        await client.SyncAsync(Credentials, request, CancellationToken.None);
        clock.Advance(8);
        Assert.AreEqual(TimeSpan.Zero, client.IdleDelay(tick));
    }

    [TestMethod]
    public async Task IdleDelay_NeverDefersUsageLogsFailuresOrCommands()
    {
        var handler = new Panel();
        using var http = new HttpClient(handler);
        var client = new AgentSyncClient(http, new Clock());
        var request = Heartbeat();
        var service = request.Services[0];
        foreach (var busy in new[]
        {
            request with { UsageBatches = [new UsageBatch(Guid.NewGuid(), Now, [new UserUsageDelta(Guid.NewGuid(), service.ServiceId, 1, 0)])] },
            request with { ServiceLogs = [new ServiceLogChunk(service.ServiceId, 1, ["new line"])] },
            request with { Services = [service with { Status = ServiceRuntimeStatus.Failed }, request.Services[1]] },
            request with { Services = [service with { Status = ServiceRuntimeStatus.Stopped }, request.Services[1]] },
            request with { Services = [service with { Traffic = service.Traffic! with { DownloadBytes = 101 } }, request.Services[1]] },
            request with { AcmeChallenges = [new AcmeChallengeReport("token", true, null)] },
            request with { CommandResults = [new AgentCommandResult(Guid.NewGuid(), AgentCommandStatus.Succeeded, Now, Now, null, null)] },
            request with { ProxyTests = [new ProxyTestReport(Guid.NewGuid(), true, "203.0.113.1", null, null, 20, null)] },
            request with { AppliedRevision = 13 }
        })
        {
            await client.SyncAsync(Credentials, request, CancellationToken.None);
            Assert.AreEqual(TimeSpan.Zero, client.IdleDelay(busy));
        }
        handler.Response = Quiet with { Commands = [new AgentCommand(Guid.NewGuid(), AgentCommandType.RunHealthCheck, Now, null)] };
        await client.SyncAsync(Credentials, request, CancellationToken.None);
        Assert.AreEqual(TimeSpan.Zero, client.IdleDelay(request));
    }

    private static AgentSyncRequest Heartbeat()
    {
        static string Hash() => Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        static ServiceRuntimeState Service(string version) => new(Guid.NewGuid(), ServiceRuntimeStatus.Running,
            version, Hash(), new BackendTrafficSnapshot(50, 100, Now), Now, null, null);
        return new AgentSyncRequest("0.5.44", "linux-x64", 12,
            new NodeMetrics(Now, 129600, 1.5, 1073741824, 755023872, 15986688000, 9876543210, 2123456, 4234567,
                [106, 443, 20000, 20001], [443]), [Service("26.11.9"), Service("2.14.1")], [], [],
            new AgentUpdateReport(Guid.NewGuid(), AgentUpdateStatus.Succeeded, "0.5.44", "linux-x64", Now, "0.5.43", null),
            "203.0.113.42", "US", true,
            [new BackendArtifact("xray", "26.11.9", "linux-x64", "xray-26.11.9-linux-x64", Hash(), 30123456),
             new BackendArtifact("hysteria2", "2.14.1", "linux-x64", "hysteria2-2.14.1-linux-x64-avx", Hash(), 24123456, true)],
            null, Guid.NewGuid(), [], [], "Los Angeles", [], "California");
    }

    private sealed class Clock : TimeProvider
    {
        private long seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => seconds;
        public override DateTimeOffset GetUtcNow() => Now.AddSeconds(seconds);
        public void Advance(long value) => seconds += value;
    }

    private sealed class Panel : HttpMessageHandler
    {
        public List<(bool Compressed, int Size, byte[] Json)> Sent { get; } = [];
        public bool Legacy { get; set; }
        public string? WatchReply { get; set; } = """{"changed":false}""";
        public AgentSyncResponse Response { get; set; } = Quiet;
        public HttpStatusCode? Failure { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.AreEqual("/api/agent/v1/watch?revision=12", request.RequestUri!.PathAndQuery);
                return WatchReply is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(WatchReply) };
            }
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            var compressed = request.Content.Headers.ContentEncoding.Contains("gzip");
            using var data = new MemoryStream();
            if (compressed)
            {
                using var gzip = new GZipStream(new MemoryStream(body), CompressionMode.Decompress);
                await gzip.CopyToAsync(data, ct);
            }
            Sent.Add((compressed, body.Length, compressed ? data.ToArray() : body));
            if (Failure is { } status)
            {
                Failure = null;
                return new HttpResponseMessage(status);
            }
            var json = Legacy
                ? """{"desiredRevision":12,"commands":[],"acceptedUsageBatchIds":[],"syncIntervalSeconds":8}"""
                : JsonSerializer.Serialize(Response, HyPanelJsonSerializerContext.Default.AgentSyncResponse);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
}
