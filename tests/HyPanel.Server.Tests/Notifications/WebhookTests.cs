using System.Net;
using System.Text;
using System.Text.Json;
using HyPanel.Server.Endpoints;
using HyPanel.Server.Notifications;
using HyPanel.Server.Persistence;
using HyPanel.Server.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HyPanel.Server.Tests.Notifications;

[TestClass]
public sealed class WebhookTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-09-09T12:00:00+00:00");
    private static readonly HashSet<string> NoneHealthy = [];

    private static NotificationCondition Condition(string key, TimeSpan hold = default, string? healthyKey = null) =>
        new(key, "node.offline", "节点离线", key, new Dictionary<string, string>(), Hold: hold,
            RecoveryType: "node.online", RecoveryTitle: "节点恢复在线", RecoveryMessage: "back", HealthyKey: healthyKey);

    [TestMethod]
    public void Tracker_TreatsTheFirstSnapshotAsBaselineAndSendsEachOccurrenceOnce()
    {
        var tracker = new NotificationTracker();
        Assert.AreEqual(0, tracker.Step([Condition("a")], NoneHealthy, Start).Count, "already wrong at start-up");
        Assert.AreEqual(0, tracker.Step([Condition("a")], NoneHealthy, Start.AddSeconds(15)).Count);

        var raised = tracker.Step([Condition("a"), Condition("b")], NoneHealthy, Start.AddSeconds(30));
        Assert.AreEqual("b", raised.Single().Message);
        Assert.AreEqual(0, tracker.Step([Condition("a"), Condition("b")], NoneHealthy, Start.AddSeconds(45)).Count);
    }

    [TestMethod]
    public void Tracker_WaitsForTheHoldAndForgetsAConditionThatClearedMeanwhile()
    {
        var tracker = new NotificationTracker();
        tracker.Step([], NoneHealthy, Start);
        var hold = TimeSpan.FromMinutes(1);
        Assert.AreEqual(0, tracker.Step([Condition("s", hold)], NoneHealthy, Start.AddSeconds(15)).Count);
        Assert.AreEqual(0, tracker.Step([], NoneHealthy, Start.AddSeconds(30)).Count, "a blip is not news");
        Assert.AreEqual(0, tracker.Step([Condition("s", hold)], NoneHealthy, Start.AddSeconds(45)).Count, "the hold restarts");
        Assert.AreEqual(0, tracker.Step([Condition("s", hold)], NoneHealthy, Start.AddSeconds(90)).Count);
        Assert.AreEqual(1, tracker.Step([Condition("s", hold)], NoneHealthy, Start.AddSeconds(105)).Count);
    }

    [TestMethod]
    public void Tracker_SendsRecoveryOnlyWhenTheThingIsHealthyAgain()
    {
        var tracker = new NotificationTracker();
        tracker.Step([], NoneHealthy, Start);
        tracker.Step([Condition("x", healthyKey: "ok:x"), Condition("y", healthyKey: "ok:y")], NoneHealthy, Start.AddSeconds(15));

        var recovered = tracker.Step([], new HashSet<string> { "ok:x" }, Start.AddSeconds(30));
        Assert.AreEqual("node.online", recovered.Single().Type, "y went away without being healthy (deleted): no recovery");
        Assert.AreEqual(0, tracker.Step([], new HashSet<string> { "ok:x", "ok:y" }, Start.AddSeconds(45)).Count);
    }

    private static NotificationEvent Event() =>
        new(Guid.Parse("11111111-2222-3333-4444-555555555555"), "node.offline", "节点离线", "节点「hk」掉线了", Start,
            new Dictionary<string, string> { ["nodeId"] = "n1", ["nodeName"] = "hk" }, "#/nodes/n1/overview");

    [TestMethod]
    public void Template_PutsTheMessageEscapedForJsonAndTheUrl()
    {
        var request = WebhookPayload.Build("https://api.example/send?m={{message}}",
            """{"msgtype":"text","text":{"content":"{{ message }}"}}""",
            Event() with { Message = "说\"了\"\n第二行" }, "https://panel.example/");
        using var body = JsonDocument.Parse(request.Body);
        const string message = "【HyPanel】节点离线\n说\"了\"\n第二行\nhttps://panel.example/#/nodes/n1/overview";
        Assert.AreEqual(message, body.RootElement.GetProperty("text").GetProperty("content").GetString());
        StringAssert.Contains(request.Body, "节点离线", "Chinese is sent as is, not as \\u escapes");
        Assert.AreEqual("application/json", request.ContentType);
        Assert.AreEqual("https://api.example/send?m=" + Uri.EscapeDataString(message), request.Url.AbsoluteUri);
        Assert.AreEqual("node.offline", request.Headers["X-HyPanel-Event"]);
    }

    [TestMethod]
    public void Template_ThatIsNotJsonIsSentAsPlainText()
    {
        var request = WebhookPayload.Build("https://ntfy.example/topic", "{{message}}", Event(), null);
        Assert.AreEqual("【HyPanel】节点离线\n节点「hk」掉线了", request.Body, "no panel URL, no link");
        Assert.AreEqual("text/plain", request.ContentType);
    }

    [TestMethod]
    public void Template_ErrorsCatchOtherPlaceholdersAndBrokenJson()
    {
        Assert.IsNull(WebhookPayload.TemplateError(WebhookPayload.DefaultTemplate));
        Assert.IsNull(WebhookPayload.TemplateError("告警：{{message}}"));
        StringAssert.Contains(WebhookPayload.TemplateError("{\"t\":\"{{title}}\"}"), "{{title}}");
        StringAssert.Contains(WebhookPayload.TemplateError("{\"t\": {{message}} }"), "合法的 JSON");
        StringAssert.Contains(WebhookPayload.TemplateError("{\"t\": \"{{message}}\""), "合法的 JSON");
    }

    [TestMethod]
    [DataRow("{\"errcode\":0,\"errmsg\":\"ok\"}", null)]
    [DataRow("{\"errcode\":93000,\"errmsg\":\"invalid webhook url\"}", "errcode 93000：invalid webhook url")]
    [DataRow("{\"code\":19021,\"msg\":\"sign match fail\"}", "code 19021：sign match fail")]
    [DataRow("{\"ok\":false,\"description\":\"chat not found\"}", "chat not found")]
    [DataRow("ok", null)]
    [DataRow("", null)]
    public void Payload_ReadsErrorsChatBotsReturnWithStatus200(string body, string? expected) =>
        Assert.AreEqual(expected, WebhookPayload.BodyError(body));

    [TestMethod]
    public void Endpoints_ValidateAndPreviewUrlsWithoutTheirToken()
    {
        Assert.IsTrue(AdminWebhookEndpoints.IsValidUrl("https://qyapi.weixin.qq.com/cgi-bin/webhook/send?key=abc"));
        Assert.IsFalse(AdminWebhookEndpoints.IsValidUrl("ftp://example.com/x"));
        Assert.IsFalse(AdminWebhookEndpoints.IsValidUrl("not a url"));
        Assert.AreEqual("https://qyapi.weixin.qq.com/…",
            AdminWebhookEndpoints.Preview("https://qyapi.weixin.qq.com/cgi-bin/webhook/send?key=abc"));
        Assert.AreEqual("http://10.0.0.2:8080", AdminWebhookEndpoints.Preview("http://10.0.0.2:8080/"));
    }

    [TestMethod]
    public void Headers_AreCheckedAndRedactedValuesKeepTheStoredOnes()
    {
        WebhookHeader[] stored = [new("Authorization", "Bearer old")];
        Assert.IsNull(AdminWebhookEndpoints.ResolveHeaders(
            [new("authorization", "[REDACTED]"), new("X-Tag", " hy "), new("", "")], stored, out var headers));
        CollectionAssert.AreEqual(new[] { new WebhookHeader("authorization", "Bearer old"), new WebhookHeader("X-Tag", "hy") },
            headers, "blank rows are skipped, a redacted value keeps the saved one");

        Assert.IsNotNull(AdminWebhookEndpoints.ResolveHeaders([new("X-New", "[REDACTED]")], stored, out _), "nothing to keep");
        Assert.IsNotNull(AdminWebhookEndpoints.ResolveHeaders([new("Host", "x")], [], out _));
        Assert.IsNotNull(AdminWebhookEndpoints.ResolveHeaders([new("Bad Name", "x")], [], out _));
        Assert.IsNotNull(AdminWebhookEndpoints.ResolveHeaders([new("X-A", "1"), new("x-a", "2")], [], out _));
        Assert.IsNotNull(AdminWebhookEndpoints.ResolveHeaders([new("X-A", "a\r\nX-B: b")], [], out _));
        Assert.IsNotNull(AdminWebhookEndpoints.ResolveHeaders([new("X-A", "")], [], out _));
    }

    [TestMethod]
    public async Task Repository_EncryptsUrlAndHeadersAndKeepsThemOnPartialUpdate()
    {
        await using var fixture = await Fixture.CreateAsync();
        var id = Guid.NewGuid();
        Assert.IsTrue(await fixture.Repository.SaveWebhookAsync(id, "ops", "https://bot.example/send?key=TOKEN",
            WebhookPayload.DefaultTemplate, null, true, create: true, CancellationToken.None,
            [new WebhookHeader("Authorization", "Bearer SECRETVALUE")]));
        await using (var connection = await fixture.OpenAsync())
        await using (var raw = connection.CreateCommand())
        {
            raw.CommandText = "SELECT url_ciphertext, headers_ciphertext FROM webhooks;";
            await using var row = await raw.ExecuteReaderAsync();
            Assert.IsTrue(await row.ReadAsync());
            Assert.IsFalse(Encoding.UTF8.GetString((byte[])row[0]).Contains("TOKEN"), "the bot token is not stored in the clear");
            Assert.IsFalse(Encoding.UTF8.GetString((byte[])row[1]).Contains("SECRETVALUE"), "nor the header values");
        }
        CollectionAssert.AreEqual(new[] { new WebhookHeader("Authorization", "Bearer SECRETVALUE") },
            (await fixture.Repository.GetWebhooksAsync(CancellationToken.None)).Single().Headers.ToArray());

        Assert.IsTrue(await fixture.Repository.SaveWebhookAsync(id, "ops2", null, "{{message}}",
            [NotificationEvents.NodeOffline], false, create: false, CancellationToken.None));
        var hook = (await fixture.Repository.GetWebhooksAsync(CancellationToken.None)).Single();
        Assert.AreEqual(("ops2", "https://bot.example/send?key=TOKEN", "{{message}}", false),
            (hook.Name, hook.Url, hook.BodyTemplate, hook.Enabled), "a null URL keeps the stored one");
        CollectionAssert.AreEqual(new[] { NotificationEvents.NodeOffline }, hook.Events!.ToArray());
        Assert.IsFalse(await fixture.Repository.SaveWebhookAsync(Guid.NewGuid(), "x", null, "{{message}}",
            null, true, create: false, CancellationToken.None));

        await fixture.Repository.RecordWebhookDeliveryAsync(new WebhookDeliveryRecord(Guid.NewGuid(), id, "test", "测试",
            1, true, 200, null, Start), CancellationToken.None);
        Assert.AreEqual(1, (await fixture.Repository.GetWebhookDeliveriesAsync(50, CancellationToken.None)).Count);
        Assert.IsTrue(await fixture.Repository.DeleteWebhookAsync(id, CancellationToken.None));
        Assert.AreEqual(0, (await fixture.Repository.GetWebhookDeliveriesAsync(50, CancellationToken.None)).Count);
    }

    [TestMethod]
    public async Task LoginEvents_AreListedNewestFirstAndCanBeFilteredToFailures()
    {
        await using var fixture = await Fixture.CreateAsync();
        async Task Record(int minutes, string? username, string result) =>
            await fixture.Repository.RecordLoginEventAsync(new LoginEventRecord(Guid.NewGuid(), Start.AddMinutes(minutes),
                username, LoginMethods.Password, result, "203.0.113.9", "Mozilla/5.0"), CancellationToken.None);
        await Record(0, "admin", LoginResults.Failed);
        await Record(1, "admin", LoginResults.Success);
        await Record(2, null, LoginResults.Locked);

        var all = await fixture.Repository.GetLoginEventsAsync(10, false, CancellationToken.None);
        CollectionAssert.AreEqual(new[] { LoginResults.Locked, LoginResults.Success, LoginResults.Failed },
            all.Select(item => item.Result).ToArray());
        Assert.AreEqual(("203.0.113.9", "Mozilla/5.0"), (all[1].IpAddress, all[1].UserAgent));
        Assert.IsNull(all[0].Username);
        CollectionAssert.AreEqual(new[] { LoginResults.Locked, LoginResults.Failed },
            (await fixture.Repository.GetLoginEventsAsync(10, true, CancellationToken.None)).Select(item => item.Result).ToArray());
        Assert.AreEqual(1, (await fixture.Repository.GetLoginEventsAsync(1, false, CancellationToken.None)).Count);
    }

    [TestMethod]
    public async Task Dispatcher_PostsAndRecordsWhatTheReceiverSaid()
    {
        await using var fixture = await Fixture.CreateAsync();
        var handler = new RecordingHandler(HttpStatusCode.OK, "{\"errcode\":93000,\"errmsg\":\"invalid webhook url\"}");
        var dispatcher = new WebhookDispatcher(fixture.Repository, new SingleClientFactory(handler), fixture.Time,
            NullLogger<WebhookDispatcher>.Instance);
        var id = Guid.NewGuid();
        await fixture.Repository.SaveWebhookAsync(id, "wecom", "https://bot.example/send?key=k",
            """{"msgtype":"text","text":{"content":"{{message}}"}}""", null, true, create: true, CancellationToken.None,
            [new WebhookHeader("Authorization", "Bearer t"), new WebhookHeader("Content-Type", "application/vnd.bot+json")]);
        var hook = (await fixture.Repository.GetWebhooksAsync(CancellationToken.None)).Single();

        var failed = await dispatcher.SendAsync(hook, Event(), null, 1, CancellationToken.None);
        Assert.IsFalse(failed.Success, "a 200 with errcode is a rejection");
        Assert.AreEqual("errcode 93000：invalid webhook url", failed.Error);
        Assert.AreEqual(new Uri("https://bot.example/send?key=k"), handler.Requests.Single().Uri);
        Assert.AreEqual("Bearer t", handler.Requests.Single().Authorization);
        Assert.AreEqual("application/vnd.bot+json", handler.Requests.Single().ContentType, "the admin's Content-Type wins");
        StringAssert.Contains(handler.Requests.Single().Body, "\"msgtype\":\"text\"");

        handler.Respond(HttpStatusCode.InternalServerError, "boom");
        Assert.AreEqual("HTTP 500：boom", (await dispatcher.SendAsync(hook, Event(), null, 2, CancellationToken.None)).Error);
        handler.Respond(HttpStatusCode.OK, "{\"errcode\":0}");
        Assert.IsTrue((await dispatcher.SendAsync(hook, Event(), null, 3, CancellationToken.None)).Success);
        Assert.AreEqual(3, (await fixture.Repository.GetWebhookDeliveriesAsync(50, CancellationToken.None)).Count);
    }

    [TestMethod]
    public async Task Watcher_SeesOfflineNodesFailingServicesAndUsersOutOfTraffic()
    {
        await using var fixture = await Fixture.CreateAsync();
        var nodeId = Guid.NewGuid();
        await fixture.Repository.CreateNodeAsync(nodeId, "hk", CancellationToken.None);
        await fixture.Repository.CreateEnrollmentTokenAsync(Guid.NewGuid(), nodeId, "enroll", Start.AddMinutes(5), CancellationToken.None);
        var agentId = Guid.NewGuid();
        Assert.IsNotNull(await fixture.Repository.TryConsumeEnrollmentTokenAndCreateAgentAsync("enroll", agentId, "secret",
            "1.0.0", "linux-x64", CancellationToken.None));
        Assert.IsTrue(await fixture.Repository.TryUpdateAgentSyncAsync(agentId, "1.0.0", "linux-x64", 0, null, [], [],
            CancellationToken.None));
        await fixture.Repository.CreateUserAsync(Guid.NewGuid(), "Una", "una", "hash", "User", true, 100,
            Start.AddMinutes(1), "una-sub", CancellationToken.None);

        var (conditions, healthy) = await NotificationWatcher.CollectAsync(fixture.Repository, fixture.Time.GetUtcNow(), CancellationToken.None);
        Assert.AreEqual(0, conditions.Count);
        Assert.IsTrue(healthy.Contains($"node.online:{nodeId:D}"));

        fixture.Time.Advance(TimeSpan.FromMinutes(4));
        (conditions, _) = await NotificationWatcher.CollectAsync(fixture.Repository, fixture.Time.GetUtcNow(), CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { NotificationEvents.NodeOffline, NotificationEvents.UserExpired },
            conditions.Select(item => item.Type).ToArray());
        StringAssert.Contains(conditions.Single(item => item.Type == NotificationEvents.NodeOffline).Message, "「hk」");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string directory;
        private readonly SqliteConnectionFactory connections;

        private Fixture(string directory, SqliteConnectionFactory connections, FakeTimeProvider time)
        {
            this.directory = directory;
            this.connections = connections;
            Time = time;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HyPanel:Security:MasterKey"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray())
            }).Build();
            Repository = new SqliteServerRepository(connections, time, new ProxyCredentialProtector(configuration));
        }

        public FakeTimeProvider Time { get; }
        public SqliteServerRepository Repository { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), "HyPanel.Server.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:HyPanel"] = $"Data Source={Path.Combine(directory, "server.db")}",
            }).Build();
            var time = new FakeTimeProvider(Start);
            var connections = new SqliteConnectionFactory(configuration);
            await new SqliteMigrationRunner(connections, time).MigrateAsync(CancellationToken.None);
            return new Fixture(directory, connections, time);
        }

        public Task<Microsoft.Data.Sqlite.SqliteConnection> OpenAsync() => connections.OpenAsync(CancellationToken.None);

        public ValueTask DisposeAsync()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        private HttpStatusCode status = status;
        private string body = body;
        public List<(Uri Uri, string Body, string? Authorization, string? ContentType)> Requests { get; } = [];

        public void Respond(HttpStatusCode next, string nextBody) => (status, body) = (next, nextBody);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.RequestUri!, await request.Content!.ReadAsStringAsync(ct),
                request.Headers.TryGetValues("Authorization", out var auth) ? auth.Single() : null,
                request.Content.Headers.ContentType?.MediaType));
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset now = utcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan value) => now = now.Add(value);
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
