using System.Net.Http.Headers;
using System.Threading.Channels;
using HyPanel.Server.Persistence;

namespace HyPanel.Server.Notifications;

/// <summary>
/// Posts notification events to every enabled webhook that subscribes to them. A failed delivery is retried after
/// 10 seconds, 1 minute and 5 minutes; every attempt is recorded for the webhooks page.
/// </summary>
internal sealed class WebhookDispatcher(
    SqliteServerRepository repository,
    IHttpClientFactory httpClientFactory,
    TimeProvider timeProvider,
    ILogger<WebhookDispatcher> logger) : BackgroundService
{
    public const string HttpClientName = "webhook";
    private const int MaximumErrorLength = 300;
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];

    private readonly Channel<NotificationEvent> queue = Channel.CreateBounded<NotificationEvent>(
        new BoundedChannelOptions(512) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly SemaphoreSlim concurrency = new(4);

    public void Publish(NotificationEvent notification) => queue.Writer.TryWrite(notification);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var notification in queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                var panelUrl = (await repository.GetGlobalSettingsAsync(stoppingToken)).PanelUrl;
                foreach (var hook in await repository.GetWebhooksAsync(stoppingToken))
                    if (hook.Enabled && (hook.Events is null || hook.Events.Contains(notification.Type)))
                        _ = DeliverWithRetriesAsync(hook, notification, panelUrl, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not dispatch notification {Event}.", notification.Type);
            }
        }
    }

    private async Task DeliverWithRetriesAsync(WebhookRecord hook, NotificationEvent notification, string? panelUrl,
        CancellationToken ct)
    {
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                WebhookDeliveryRecord result;
                await concurrency.WaitAsync(ct);
                try { result = await SendAsync(hook, notification, panelUrl, attempt, ct); }
                finally { concurrency.Release(); }
                if (result.Success || attempt > RetryDelays.Length) return;
                await Task.Delay(RetryDelays[attempt - 1], timeProvider, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Webhook {Webhook} delivery failed.", hook.Name);
        }
    }

    /// <summary>Sends one attempt and records it. Never throws for a failed delivery; the record says what went wrong.</summary>
    public async Task<WebhookDeliveryRecord> SendAsync(WebhookRecord hook, NotificationEvent notification,
        string? panelUrl, int attempt, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        int? status = null;
        string? error;
        try
        {
            var request = WebhookPayload.Build(hook.Url, hook.BodyTemplate, notification, panelUrl);
            using var message = new HttpRequestMessage(HttpMethod.Post, request.Url);
            message.Content = new StringContent(request.Body, System.Text.Encoding.UTF8);
            message.Content.Headers.ContentType = new MediaTypeHeaderValue(request.ContentType) { CharSet = "utf-8" };
            foreach (var (name, value) in request.Headers) message.Headers.TryAddWithoutValidation(name, value);
            // The admin's own headers come last so they can replace ours, Content-Type included.
            foreach (var header in hook.Headers)
            {
                if (string.Equals(header.Name, "Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    message.Content.Headers.Remove("Content-Type");
                    message.Content.Headers.TryAddWithoutValidation("Content-Type", header.Value);
                    continue;
                }
                message.Headers.Remove(header.Name);
                if (!message.Headers.TryAddWithoutValidation(header.Name, header.Value))
                    message.Content.Headers.TryAddWithoutValidation(header.Name, header.Value);
            }
            using var response = await httpClientFactory.CreateClient(HttpClientName).SendAsync(message, ct);
            status = (int)response.StatusCode;
            var body = await response.Content.ReadAsStringAsync(ct);
            error = response.IsSuccessStatusCode
                ? WebhookPayload.BodyError(body)
                : $"HTTP {status}{(string.IsNullOrWhiteSpace(body) ? "" : $"：{body.Trim()}")}";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            error = "请求超时（10 秒）";
        }
        catch (HttpRequestException ex)
        {
            error = ex.InnerException?.Message ?? ex.Message;
        }
        catch (UriFormatException ex)
        {
            error = ex.Message;
        }

        if (error is { Length: > MaximumErrorLength }) error = error[..MaximumErrorLength] + "…";
        var record = new WebhookDeliveryRecord(Guid.NewGuid(), hook.Id, notification.Type, notification.Title, attempt,
            error is null, status, error, now);
        await repository.RecordWebhookDeliveryAsync(record, CancellationToken.None);
        return record;
    }
}
