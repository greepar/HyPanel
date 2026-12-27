using System.Net.WebSockets;
using System.Text.Json;

namespace HyPanel.Agent.Backends.Mihomo;

/// <summary>
/// Keeps a WebSocket to one multi-user instance's <c>/connections</c> stream. Polls every 500 ms while active,
/// every 2 s after 30 quiet seconds. Seeing each connection until shortly before it closes leaves only the last fraction of a
/// second to the process-total reconciliation in <see cref="MihomoTrafficTracker"/>, so the split between users stays
/// close to exact. Stops by itself when nobody has asked for the traffic for a while (the service is gone).
/// </summary>
internal sealed class MihomoConnectionWatcher : IDisposable
{
    public const int Interval = 500;
    private const int QuietInterval = 2000;
    private const int QuietSamples = 60;
    private const int MaximumMessageBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(2);
    private readonly MihomoTrafficTracker tracker = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly TimeProvider clock;
    private IReadOnlyDictionary<string, Guid> names = new Dictionary<string, Guid>();
    private long lastWanted;
    private long lastMessage;

    public MihomoConnectionWatcher(int port, string secret, TimeProvider clock, Action<MihomoConnectionWatcher> stopped)
    {
        Port = port;
        Secret = secret;
        this.clock = clock;
        lastWanted = clock.GetTimestamp();
        var token = stopping.Token;
        _ = Task.Run(async () =>
        {
            try { await RunAsync(token); }
            finally { stopped(this); }
        });
    }

    public int Port { get; }

    public string Secret { get; }

    /// <summary>True while snapshots arrive; otherwise the caller polls once itself.</summary>
    public bool IsStreaming => lastMessage != 0 && clock.GetElapsedTime(Interlocked.Read(ref lastMessage)) < TimeSpan.FromSeconds(5);

    /// <summary>Updates who the login names belong to and keeps the watcher alive.</summary>
    public void Want(IReadOnlyDictionary<string, Guid> loginNames, IReadOnlySet<Guid> users)
    {
        Interlocked.Exchange(ref lastWanted, clock.GetTimestamp());
        lock (tracker)
        {
            names = loginNames;
            tracker.Retain(users);
        }
    }

    /// <summary>Takes in one snapshot (from the stream or a fallback poll), or none, and returns the users' totals.</summary>
    public IReadOnlyDictionary<Guid, (long Upload, long Download)> Observe(MihomoConnections? snapshot)
    {
        lock (tracker)
        {
            if (snapshot is not null) tracker.Observe(snapshot, UserOf);
            // A copy, so the caller reads it outside the lock while the stream keeps counting.
            return new Dictionary<Guid, (long Upload, long Download)>(tracker.Totals);
        }
    }

    private Guid? UserOf(string? name) => name is not null && names.TryGetValue(name, out var id) ? id : null;

    public void Dispose()
    {
        stopping.Cancel();
        stopping.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var interval = Interval;
        var quiet = 0;
        long upload = 0, download = 0;
        var buffer = new byte[16 * 1024];
        while (!cancellationToken.IsCancellationRequested
               && clock.GetElapsedTime(Interlocked.Read(ref lastWanted)) < IdleTimeout)
        {
            try
            {
                using var socket = new ClientWebSocket();
                socket.Options.SetRequestHeader("Authorization", $"Bearer {Secret}");
                using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    connect.CancelAfter(TimeSpan.FromSeconds(5));
                    await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{Port}/connections?interval={interval}"), connect.Token);
                }
                using var message = new MemoryStream();
                var smallMessageMilliseconds = 0;
                var connectedInterval = interval;
                while (socket.State == WebSocketState.Open
                       && clock.GetElapsedTime(Interlocked.Read(ref lastWanted)) < IdleTimeout)
                {
                    var result = await socket.ReceiveAsync(buffer, cancellationToken);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                    message.Write(buffer, 0, result.Count);
                    if (message.Length > MaximumMessageBytes) break;
                    if (!result.EndOfMessage) continue;
                    MihomoConnections? snapshot = null;
                    try
                    {
                        snapshot = JsonSerializer.Deserialize(message.GetBuffer().AsSpan(0, (int)message.Length),
                            MihomoApiJsonSerializerContext.Default.MihomoConnections);
                    }
                    catch (JsonException)
                    {
                    }
                    // Let occasional large snapshots go after 30 seconds of smaller messages.
                    smallMessageMilliseconds = message.Capacity > 128 * 1024 && message.Length < message.Capacity / 8
                        ? smallMessageMilliseconds + interval : 0;
                    message.SetLength(0);
                    if (smallMessageMilliseconds >= 30_000)
                    {
                        message.Capacity = 0;
                        smallMessageMilliseconds = 0;
                    }
                    if (snapshot is null) continue;
                    lock (tracker) tracker.Observe(snapshot, UserOf);
                    Interlocked.Exchange(ref lastMessage, clock.GetTimestamp());

                    // The interval is negotiated at connection time. Activity includes short connections
                    // visible only in the totals. Switch back immediately without the failure backoff.
                    var active = snapshot.Connections is { Length: > 0 } ||
                        snapshot.UploadTotal != upload || snapshot.DownloadTotal != download;
                    upload = snapshot.UploadTotal;
                    download = snapshot.DownloadTotal;
                    quiet = active ? 0 : Math.Min(quiet + 1, QuietSamples);
                    var next = quiet == QuietSamples ? QuietInterval : Interval;
                    if (interval == next) continue;
                    interval = next;
                    break;
                }
                if (connectedInterval != interval) continue;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException
                                                  or HttpRequestException or IOException)
            {
                // Mihomo is (re)starting; try again shortly.
            }
            try { await Task.Delay(ReconnectDelay, clock, cancellationToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}
