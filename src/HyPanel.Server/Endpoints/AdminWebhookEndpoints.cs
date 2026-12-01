using HyPanel.Server.Notifications;
using HyPanel.Server.Persistence;

namespace HyPanel.Server.Endpoints;

/// <summary>Webhooks the panel posts notification events to, with their recent deliveries and a test button.</summary>
internal static class AdminWebhookEndpoints
{
    private const int MaximumNameLength = 64;
    private const int MaximumUrlLength = 2048;
    private const int MaximumTemplateLength = 8192;
    private const int ListedDeliveries = 50;
    private const int MaximumHeaders = 20;
    private const int MaximumHeaderValueLength = 2048;
    internal const string Redacted = "[REDACTED]";

    /// <summary>Headers the HTTP client sets itself; letting the admin set them would only break the request.</summary>
    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
        { "Host", "Content-Length", "Transfer-Encoding", "Connection", "Expect", "Upgrade", "TE", "Trailer" };

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/admin/v1/webhooks", ListAsync);
        endpoints.MapPost("/api/admin/v1/webhooks", CreateAsync);
        endpoints.MapPut("/api/admin/v1/webhooks/{id:guid}", UpdateAsync);
        endpoints.MapDelete("/api/admin/v1/webhooks/{id:guid}", DeleteAsync);
        endpoints.MapPost("/api/admin/v1/webhooks/{id:guid}/test", TestAsync);
    }

    private static async Task<IResult> ListAsync(HttpRequest request, AdminAuthorization authorization,
        SqliteServerRepository repository, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var deliveries = await repository.GetWebhookDeliveriesAsync(ListedDeliveries, ct);
        var hooks = (await repository.GetWebhooksAsync(ct))
            .Select(hook => Map(hook, deliveries.FirstOrDefault(item => item.WebhookId == hook.Id)))
            .ToArray();
        return Results.Json(new WebhookListResponse(hooks,
                [.. NotificationEvents.All.Select(item => new WebhookEventResponse(item.Type, item.Group, item.Label))],
                [.. deliveries.Select(Map)],
                WebhookPayload.DefaultTemplate),
            ServerJsonSerializerContext.Default.WebhookListResponse);
    }

    private static Task<IResult> CreateAsync(WebhookSaveRequest body, HttpRequest request,
        AdminAuthorization authorization, SqliteServerRepository repository, CancellationToken ct) =>
        SaveAsync(Guid.NewGuid(), body, create: true, request, authorization, repository, ct);

    private static Task<IResult> UpdateAsync(Guid id, WebhookSaveRequest body, HttpRequest request,
        AdminAuthorization authorization, SqliteServerRepository repository, CancellationToken ct) =>
        SaveAsync(id, body, create: false, request, authorization, repository, ct);

    private static async Task<IResult> SaveAsync(Guid id, WebhookSaveRequest body, bool create, HttpRequest request,
        AdminAuthorization authorization, SqliteServerRepository repository, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var name = body.Name?.Trim() ?? "";
        var url = string.IsNullOrWhiteSpace(body.Url) ? null : body.Url.Trim();
        if (name.Length is 0 or > MaximumNameLength) return Error("名称不能为空，最多 64 个字符。");
        if (create && url is null) return Error("请填写 Webhook 地址。");
        if (url is not null && !IsValidUrl(url)) return Error("Webhook 地址需要是 http:// 或 https:// 开头的完整网址。");
        var template = body.BodyTemplate ?? "";
        if (template.Trim().Length == 0) return Error("请填写请求体模板。");
        if (template.Length > MaximumTemplateLength) return Error("请求体模板最多 8192 个字符。");
        if (WebhookPayload.TemplateError(template) is { } templateError) return Error(templateError);
        if (body.Events is { } events && (events.Length == 0 || events.Any(item => !NotificationEvents.IsKnown(item))))
            return Error("请至少选择一种事件。");
        var stored = create ? null : (await repository.GetWebhooksAsync(ct)).FirstOrDefault(item => item.Id == id);
        if (!create && stored is null) return Results.NotFound();
        if (ResolveHeaders(body.Headers ?? [], stored?.Headers ?? [], out var headers) is { } headerError)
            return Error(headerError);
        try
        {
            if (!await repository.SaveWebhookAsync(id, name, url, template, body.Events?.Distinct().ToArray(),
                    body.Enabled, create, ct, headers))
                return Results.NotFound();
        }
        catch (InvalidOperationException)
        {
            return Results.Json(new ApiErrorResponse("面板没有配置主密钥，无法加密保存 Webhook 地址。"),
                ServerJsonSerializerContext.Default.ApiErrorResponse, statusCode: StatusCodes.Status409Conflict);
        }

        var hook = (await repository.GetWebhooksAsync(ct)).Single(item => item.Id == id);
        return Results.Json(Map(hook, null), ServerJsonSerializerContext.Default.WebhookResponse,
            statusCode: create ? StatusCodes.Status201Created : StatusCodes.Status200OK);
    }

    private static async Task<IResult> DeleteAsync(Guid id, HttpRequest request, AdminAuthorization authorization,
        SqliteServerRepository repository, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        return await repository.DeleteWebhookAsync(id, ct) ? Results.NoContent() : Results.NotFound();
    }

    /// <summary>Sends a test message right away, whether or not the webhook is enabled, and returns how it went.</summary>
    private static async Task<IResult> TestAsync(Guid id, HttpRequest request, AdminAuthorization authorization,
        SqliteServerRepository repository, WebhookDispatcher dispatcher, TimeProvider timeProvider, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var hook = (await repository.GetWebhooksAsync(ct)).FirstOrDefault(item => item.Id == id);
        if (hook is null) return Results.NotFound();
        var notification = new NotificationEvent(Guid.NewGuid(), NotificationEvents.Test, "测试通知",
            $"这是来自 HyPanel 的测试消息，收到说明 Webhook「{hook.Name}」配置正确。", timeProvider.GetUtcNow(),
            new Dictionary<string, string> { ["webhookId"] = hook.Id.ToString("D") }, "#/webhooks");
        var panelUrl = (await repository.GetGlobalSettingsAsync(ct)).PanelUrl;
        var result = await dispatcher.SendAsync(hook, notification, panelUrl, 1, ct);
        return Results.Json(Map(result), ServerJsonSerializerContext.Default.WebhookDeliveryResponse);
    }

    /// <summary>
    /// Checks the headers and fills each [REDACTED] value with the stored value of the header with that name, so the
    /// page can save without ever having seen the secret. Returns why the headers cannot be saved, or null.
    /// </summary>
    internal static string? ResolveHeaders(IReadOnlyList<WebhookHeader> requested, IReadOnlyList<WebhookHeader> stored,
        out List<WebhookHeader> headers)
    {
        headers = [];
        if (requested.Count > MaximumHeaders) return $"自定义请求头最多 {MaximumHeaders} 个。";
        foreach (var header in requested)
        {
            var name = header.Name?.Trim() ?? "";
            var value = header.Value?.Trim() ?? "";
            if (name.Length == 0 && value.Length == 0) continue;
            if (name.Length is 0 or > 64 || !name.All(IsTokenChar)) return $"请求头名称“{name}”无效，只能用字母、数字和 - 等符号。";
            if (ReservedHeaders.Contains(name)) return $"请求头 {name} 由面板自动设置，不能自定义。";
            if (headers.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
                return $"请求头 {name} 重复了。";
            if (value == Redacted)
            {
                var kept = stored.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
                if (kept is null) return $"请填写请求头 {name} 的值。";
                value = kept.Value;
            }
            if (value.Length == 0) return $"请填写请求头 {name} 的值。";
            if (value.Length > MaximumHeaderValueLength || value.Any(char.IsControl)) return $"请求头 {name} 的值无效。";
            headers.Add(new WebhookHeader(name, value));
        }

        return null;
    }

    private static bool IsTokenChar(char c) => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c);

    internal static bool IsValidUrl(string url) =>
        url.Length <= MaximumUrlLength && Uri.TryCreate(url, UriKind.Absolute, out var uri)
                                       && uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host);

    /// <summary>Scheme and host only: chat-bot URLs carry their token in the path or query.</summary>
    internal static string Preview(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Authority}{(uri.PathAndQuery is "/" or "" ? "" : "/…")}"
            : "…";

    private static IResult Error(string message) =>
        Results.Json(new ApiErrorResponse(message), ServerJsonSerializerContext.Default.ApiErrorResponse,
            statusCode: StatusCodes.Status400BadRequest);

    private static WebhookResponse Map(WebhookRecord hook, WebhookDeliveryRecord? last) =>
        new(hook.Id, hook.Name, Preview(hook.Url), hook.BodyTemplate, hook.Events?.ToArray(),
            hook.Enabled, hook.CreatedAtUtc, hook.UpdatedAtUtc, last is null ? null : Map(last),
            [.. hook.Headers.Select(header => header with { Value = Redacted })]);

    private static WebhookDeliveryResponse Map(WebhookDeliveryRecord item) =>
        new(item.Id, item.WebhookId, item.Event, item.Title, item.Attempt, item.Success, item.StatusCode, item.Error,
            item.AttemptedAtUtc);
}
