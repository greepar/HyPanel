using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HyPanel.Server.Notifications;

/// <summary>An HTTP request ready to send to a webhook.</summary>
internal sealed record WebhookRequest(Uri Url, string Body, string ContentType, IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// Turns an event into a webhook request by putting the message where the admin's template says <c>{{message}}</c>.
/// A body that is JSON (starts with <c>{</c> or <c>[</c>) gets the message escaped for a JSON string and is sent as
/// <c>application/json</c>; anything else is sent as plain text. In the URL the message is URL-encoded.
/// </summary>
internal static partial class WebhookPayload
{
    public const string DefaultTemplate = """{"text": "{{message}}"}""";

    [GeneratedRegex(@"\{\{\s*([A-Za-z][A-Za-z0-9_]*)\s*\}\}")]
    private static partial Regex Placeholder();

    /// <summary>JSON starts with { or [; a template starting with {{message}} is plain text.</summary>
    public static bool IsJson(string template) =>
        template.TrimStart() is ['[', ..] or ['{', not '{', ..] or ['{'];

    /// <summary>The one message: 【HyPanel】 and the title, what happened, and a link to the panel if its URL is set.</summary>
    public static string Message(NotificationEvent notification, string? panelUrl)
    {
        var text = $"【HyPanel】{notification.Title}\n{notification.Message}";
        return notification.Link is null || string.IsNullOrWhiteSpace(panelUrl)
            ? text
            : $"{text}\n{panelUrl.TrimEnd('/')}/{notification.Link}";
    }

    public static string Render(string template, string message, Func<string, string> encode) =>
        Placeholder().Replace(template, _ => encode(message));

    public static WebhookRequest Build(string url, string template, NotificationEvent notification, string? panelUrl)
    {
        var message = Message(notification, panelUrl);
        var json = IsJson(template);
        var body = Render(template, message, json ? JavaScriptEncoder.UnsafeRelaxedJsonEscaping.Encode : value => value);
        return new WebhookRequest(new Uri(Render(url, message, Uri.EscapeDataString)), body,
            json ? "application/json" : "text/plain",
            new Dictionary<string, string>
            {
                ["X-HyPanel-Event"] = notification.Type,
                ["X-HyPanel-Delivery"] = notification.Id.ToString("D"),
            });
    }

    /// <summary>
    /// Why a template cannot be saved: a placeholder other than {{message}} (a typo), or a JSON body that is not
    /// valid JSON once the message is in. Null when it is fine.
    /// </summary>
    public static string? TemplateError(string template)
    {
        var unknown = Placeholder().Matches(template).Select(match => match.Groups[1].Value)
            .Where(name => name != "message").Distinct().ToArray();
        if (unknown.Length > 0)
            return $"只支持 {{{{message}}}}，不认识：{string.Join("、", unknown.Select(name => "{{" + name + "}}"))}";
        if (!IsJson(template)) return null;
        // A message with quotes, a backslash and line breaks: a placeholder outside quotes breaks the JSON here.
        var filled = Render(template, "【HyPanel】\"测试\"\n第二行\\", JavaScriptEncoder.UnsafeRelaxedJsonEscaping.Encode);
        try
        {
            using var _ = JsonDocument.Parse(filled);
            return null;
        }
        catch (JsonException)
        {
            return "模板以 { 或 [ 开头，但填入消息后不是合法的 JSON。{{message}} 要放在双引号里，例如 \"{{message}}\"。";
        }
    }

    /// <summary>
    /// Chat bots answer 200 even when they reject a message and put the reason in the body (errcode / code), so a 2xx
    /// response only counts as delivered when the body carries no such error.
    /// </summary>
    public static string? BodyError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var (codeName, messageName) in new[] { ("errcode", "errmsg"), ("code", "msg"), ("StatusCode", "StatusMessage") })
            {
                if (!document.RootElement.TryGetProperty(codeName, out var code) || code.ValueKind != JsonValueKind.Number
                    || code.GetInt64() == 0) continue;
                var message = document.RootElement.TryGetProperty(messageName, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() : null;
                return $"{codeName} {code.GetInt64()}{(message is null ? "" : $"：{message}")}";
            }
            if (document.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
                return document.RootElement.TryGetProperty("description", out var description) ? description.GetString() : "ok: false";
        }
        catch (JsonException)
        {
        }

        return null;
    }
}
