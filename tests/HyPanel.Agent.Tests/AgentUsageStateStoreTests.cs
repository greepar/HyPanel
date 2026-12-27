using System.Text.Json;
using HyPanel.Agent;
using HyPanel.Agent.Backends;
using HyPanel.Shared.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HyPanel.Agent.Tests;

[TestClass]
public sealed class AgentUsageStateStoreTests
{
    private string dataDirectory = null!;

    [TestInitialize]
    public void Initialize()
    {
        dataDirectory = Path.Combine(Path.GetTempPath(), "HyPanel.Agent.Tests", Guid.NewGuid().ToString("N"));
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(dataDirectory))
        {
            Directory.Delete(dataDirectory, recursive: true);
        }
    }

    [TestMethod]
    public async Task RecordCumulativeAsync_CommitsServicesTogetherAndRejectsPartialInvalidPoll()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var user = Guid.NewGuid();
        var store = CreateStore();
        var time = DateTimeOffset.UtcNow;
        BackendUserTraffic Value(long value) => new(user, value, value, time);
        await store.RecordCumulativeAsync([(first, [Value(0)]), (second, [Value(0)])], CancellationToken.None);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => store.RecordCumulativeAsync(
            [(first, [Value(10)]), (second, [Value(-1)])], CancellationToken.None));
        Assert.AreEqual(0, (await CreateStore().LoadAsync(CancellationToken.None)).PendingBatches.Count);
        await store.RecordCumulativeAsync([(first, [Value(12)]), (second, [Value(20)])], CancellationToken.None);
        var restored = await CreateStore().LoadAsync(CancellationToken.None);
        Assert.AreEqual(2, restored.PendingBatches.Count);
        var deltas = restored.PendingBatches.SelectMany(batch => batch.Records).ToDictionary(item => item.ServiceId);
        Assert.AreEqual(12L, deltas[first].UploadBytes);
        Assert.AreEqual(20L, deltas[second].DownloadBytes);
    }

    [TestMethod]
    public async Task EnqueueAndLoadAsync_PersistsPendingBatch()
    {
        var batch = CreateBatch(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        var store = CreateStore();
        await store.LoadAsync(CancellationToken.None);
        await store.EnqueueAsync(batch, CancellationToken.None);

        var loaded = await CreateStore().LoadAsync(CancellationToken.None);

        Assert.AreEqual(1, loaded.PendingBatches.Count);
        var loadedBatch = loaded.PendingBatches[0];
        Assert.AreEqual(batch.BatchId, loadedBatch.BatchId);
        Assert.AreEqual(batch.ObservedAt, loadedBatch.ObservedAt);
        CollectionAssert.AreEqual(batch.Records.ToArray(), loadedBatch.Records.ToArray());
    }

    [TestMethod]
    public async Task LoadAsync_MissingFile_ReturnsEmptyState()
    {
        var state = await CreateStore().LoadAsync(CancellationToken.None);

        Assert.AreEqual(0, state.PendingBatches.Count);
    }

    [TestMethod]
    public async Task EnqueueAsync_RejectsDuplicateAndOverCapacityBatches()
    {
        var store = CreateStore();
        await store.LoadAsync(CancellationToken.None);
        var batch = CreateBatch(Guid.NewGuid());
        await store.EnqueueAsync(batch, CancellationToken.None);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            store.EnqueueAsync(batch, CancellationToken.None));

        for (var index = 1; index < AgentUsageStateStore.MaxPendingBatches; index++)
        {
            await store.EnqueueAsync(CreateBatch(Guid.NewGuid()), CancellationToken.None);
        }

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            store.EnqueueAsync(CreateBatch(Guid.NewGuid()), CancellationToken.None));
    }

    [TestMethod]
    public async Task LoadAsync_RejectsBatchWithTooManyRecords()
    {
        Directory.CreateDirectory(dataDirectory);
        var batch = new UsageBatch(Guid.NewGuid(), DateTimeOffset.UtcNow,
            [.. Enumerable.Range(0, AgentUsageStateStore.MaxRecordsPerBatch + 1).Select(_ => new UserUsageDelta(Guid.NewGuid(), Guid.NewGuid(), 1, 2))]);
        await File.WriteAllTextAsync(Path.Combine(dataDirectory, "usage-state.json"),
            JsonSerializer.Serialize(new AgentUsageStoreState([batch])));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            CreateStore().LoadAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task EnqueueAsync_RejectsInvalidIdentityCountersAndNonUtcTimestamp()
    {
        var store = CreateStore();
        await store.LoadAsync(CancellationToken.None);
        var valid = CreateBatch(Guid.NewGuid());

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            store.EnqueueAsync(valid with { BatchId = Guid.Empty }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            store.EnqueueAsync(valid with
            {
                ObservedAt = new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.FromHours(1))
            }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            store.EnqueueAsync(valid with
            {
                Records = [valid.Records[0] with { UserId = Guid.Empty }]
            }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            store.EnqueueAsync(valid with
            {
                Records = [valid.Records[0] with { DownloadBytes = -1 }]
            }, CancellationToken.None));
        Assert.AreEqual(0, store.GetPendingBatchesSnapshot().Count);
    }

    [TestMethod]
    public async Task AcknowledgeAsync_RemovesOnlySentAcceptedBatches()
    {
        var store = CreateStore();
        await store.LoadAsync(CancellationToken.None);
        var sent = CreateBatch(Guid.NewGuid());
        var concurrent = CreateBatch(Guid.NewGuid());
        await store.EnqueueAsync(sent, CancellationToken.None);
        var snapshot = store.GetPendingBatchesSnapshot();
        await store.EnqueueAsync(concurrent, CancellationToken.None);

        await store.AcknowledgeAsync(snapshot, [sent.BatchId], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { concurrent.BatchId },
            store.GetPendingBatchesSnapshot().Select(batch => batch.BatchId).ToArray());
    }

    [TestMethod]
    public async Task AcknowledgeAsync_RejectsUnknownAcknowledgement()
    {
        var store = CreateStore();
        await store.LoadAsync(CancellationToken.None);
        await store.EnqueueAsync(CreateBatch(Guid.NewGuid()), CancellationToken.None);

        await Assert.ThrowsExactlyAsync<JsonException>(() =>
            store.AcknowledgeAsync(store.GetPendingBatchesSnapshot(), [Guid.NewGuid()], CancellationToken.None));
    }

    [TestMethod]
    public async Task RecordCumulativeAsync_PersistsBaselineAndEmitsOnlyPositiveDeltasAcrossRestartAndReset()
    {
        var serviceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var observedAt = DateTimeOffset.Parse("2026-09-10T12:34:56+00:00");
        var store = CreateStore();
        await store.LoadAsync(CancellationToken.None);

        await store.RecordCumulativeAsync(serviceId,
            [new BackendUserTraffic(userId, 100, 200, observedAt)], CancellationToken.None);
        Assert.AreEqual(0, store.GetPendingBatchesSnapshot().Count);

        store = CreateStore();
        await store.LoadAsync(CancellationToken.None);
        await store.RecordCumulativeAsync(serviceId,
            [new BackendUserTraffic(userId, 150, 260, observedAt.AddSeconds(8))], CancellationToken.None);
        var delta = store.GetPendingBatchesSnapshot().Single().Records.Single();
        Assert.AreEqual(50L, delta.UploadBytes);
        Assert.AreEqual(60L, delta.DownloadBytes);

        var sent = store.GetPendingBatchesSnapshot();
        await store.AcknowledgeAsync(sent, [sent.Single().BatchId], CancellationToken.None);
        await store.RecordCumulativeAsync(serviceId,
            [new BackendUserTraffic(userId, 10, 20, observedAt.AddSeconds(16))], CancellationToken.None);
        Assert.AreEqual(0, store.GetPendingBatchesSnapshot().Count, "A reset establishes a new baseline.");
        await store.RecordCumulativeAsync(serviceId,
            [new BackendUserTraffic(userId, 15, 25, observedAt.AddSeconds(24))], CancellationToken.None);
        delta = store.GetPendingBatchesSnapshot().Single().Records.Single();
        Assert.AreEqual(5L, delta.UploadBytes);
        Assert.AreEqual(5L, delta.DownloadBytes);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("{\"pendingBatches\":")]
    public async Task LoadAsync_CorruptFile_IsSetAsideInsteadOfStoppingTheAgent(string content)
    {
        Directory.CreateDirectory(dataDirectory);
        await File.WriteAllTextAsync(Path.Combine(dataDirectory, "usage-state.json"), content);

        var state = await CreateStore().LoadAsync(CancellationToken.None);

        Assert.AreEqual(0, state.PendingBatches.Count);
        Assert.IsFalse(File.Exists(Path.Combine(dataDirectory, "usage-state.json")));
        Assert.AreEqual(1, Directory.GetFiles(dataDirectory, "usage-state.corrupt-*.json").Length);
    }

    [TestMethod]
    public async Task RecordCumulativeAsync_UnchangedCountersDoNotRewriteTheFile()
    {
        var serviceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var observedAt = DateTimeOffset.Parse("2026-09-10T12:34:56+00:00");
        var store = CreateStore();
        await store.LoadAsync(CancellationToken.None);
        await store.RecordCumulativeAsync(serviceId,
            [new BackendUserTraffic(userId, 100, 200, observedAt)], CancellationToken.None);
        var path = Path.Combine(dataDirectory, "usage-state.json");
        var written = File.GetLastWriteTimeUtc(path);
        File.SetLastWriteTimeUtc(path, written.AddDays(-1));

        await store.RecordCumulativeAsync(serviceId,
            [new BackendUserTraffic(userId, 100, 200, observedAt.AddSeconds(8))], CancellationToken.None);

        Assert.AreEqual(written.AddDays(-1), File.GetLastWriteTimeUtc(path), "Idle counters must not touch the disk.");
        await store.RecordCumulativeAsync(serviceId,
            [new BackendUserTraffic(userId, 120, 200, observedAt.AddSeconds(16))], CancellationToken.None);
        Assert.AreNotEqual(written.AddDays(-1), File.GetLastWriteTimeUtc(path));
    }

    [TestMethod]
    public async Task RetainCountersAsync_DropsDeletedServicesButKeepsUnsentUsage()
    {
        var kept = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        var user = Guid.NewGuid();
        var observedAt = DateTimeOffset.Parse("2026-09-10T12:34:56+00:00");
        var store = CreateStore();
        await store.LoadAsync(CancellationToken.None);
        await store.RecordCumulativeAsync(kept, [new BackendUserTraffic(user, 10, 10, observedAt)], CancellationToken.None);
        await store.RecordCumulativeAsync(deleted, [new BackendUserTraffic(user, 10, 10, observedAt)], CancellationToken.None);
        await store.RecordCumulativeAsync(deleted, [new BackendUserTraffic(user, 50, 50, observedAt.AddSeconds(8))], CancellationToken.None);

        await store.RetainCountersAsync(new HashSet<(Guid, Guid)> { (kept, user) }, CancellationToken.None);

        var reloaded = await CreateStore().LoadAsync(CancellationToken.None);
        Assert.AreEqual(kept, reloaded.LastObserved!.Single().ServiceId);
        Assert.AreEqual(deleted, reloaded.PendingBatches.Single().Records.Single().ServiceId,
            "usage the Panel has not acknowledged is still sent");
    }

    [TestMethod]
    public async Task EnsureBaselinesAsync_CapturesFirstObservationAndDoesNotResetExistingCounter()
    {
        var serviceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var user = new BackendUser(userId, Guid.NewGuid().ToString("D"));
        var observedAt = DateTimeOffset.Parse("2026-09-10T12:34:56+00:00");
        var store = CreateStore();
        await store.LoadAsync(CancellationToken.None);

        await store.EnsureBaselinesAsync(serviceId, [user], CancellationToken.None);
        await store.RecordCumulativeAsync(serviceId,
            [new BackendUserTraffic(userId, 30, 40, observedAt)], CancellationToken.None);
        var first = store.GetPendingBatchesSnapshot().Single();
        Assert.AreEqual(30L, first.Records.Single().UploadBytes);
        Assert.AreEqual(40L, first.Records.Single().DownloadBytes);
        await store.AcknowledgeAsync([first], [first.BatchId], CancellationToken.None);

        await store.EnsureBaselinesAsync(serviceId, [user], CancellationToken.None);
        await store.RecordCumulativeAsync(serviceId,
            [new BackendUserTraffic(userId, 35, 45, observedAt.AddSeconds(8))], CancellationToken.None);
        var second = store.GetPendingBatchesSnapshot().Single().Records.Single();
        Assert.AreEqual(5L, second.UploadBytes);
        Assert.AreEqual(5L, second.DownloadBytes);
    }

    private AgentUsageStateStore CreateStore() =>
        new(new AgentEnrollmentOptions(null, null, dataDirectory));

    private static UsageBatch CreateBatch(Guid batchId) =>
        new(batchId, DateTimeOffset.Parse("2026-09-10T12:34:56+00:00"),
        [
            new UserUsageDelta(Guid.Parse("22222222-2222-2222-2222-222222222222"),
                Guid.Parse("33333333-3333-3333-3333-333333333333"), 100, 200)
        ]);
}
