using System.Text.Json;
using HyPanel.Server.Security;
using Microsoft.Data.Sqlite;

namespace HyPanel.Server.Persistence;

/// <summary>A webhook: where to POST and the body, with {{placeholders}} filled in per event.</summary>
internal sealed record WebhookRecord(Guid Id, string Name, string Url, string BodyTemplate,
    IReadOnlyList<string>? Events, bool Enabled, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc,
    IReadOnlyList<WebhookHeader> Headers);

/// <summary>An extra request header the admin added, such as Authorization.</summary>
internal sealed record WebhookHeader(string Name, string Value);

internal sealed record WebhookDeliveryRecord(Guid Id, Guid WebhookId, string Event, string Title, int Attempt,
    bool Success, int? StatusCode, string? Error, DateTimeOffset AttemptedAtUtc);

/// <summary>A service's latest reported state, as the notification watcher sees it.</summary>
internal sealed record NotificationServiceRow(Guid Id, string Name, Guid NodeId, string NodeName, int? Status,
    string? ErrorMessage);

internal sealed record NotificationUserRow(Guid Id, string Username, long? TrafficLimitBytes, long UsedBytes,
    DateTimeOffset? ExpiresAtUtc);

internal sealed record NotificationCertificateRow(Guid Id, string Name, DateTimeOffset? ExpiresAtUtc,
    string? AcmeStatus, string? AcmeError);

internal sealed partial class SqliteServerRepository
{
    private const int MaximumWebhookDeliveries = 200;

    public async Task<IReadOnlyList<WebhookRecord>> GetWebhooksAsync(CancellationToken ct)
    {
        var hooks = new List<WebhookRecord>();
        await using var c = await connectionFactory.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
                          SELECT id,name,body_template,events_json,enabled,url_nonce,url_ciphertext,url_tag,
                                 created_at_utc,updated_at_utc,headers_nonce,headers_ciphertext,headers_tag
                          FROM webhooks ORDER BY created_at_utc,id;
                          """;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var id = SqliteValue.ToGuid(r.GetString(0));
            var url = credentialProtector.UnprotectWebhookUrl(id,
                new ProtectedCredential((byte[])r[5], (byte[])r[6], (byte[])r[7]));
            var events = r.IsDBNull(3) ? null : JsonSerializer.Deserialize(r.GetString(3),
                HyPanel.Server.Endpoints.ServerJsonSerializerContext.Default.StringArray);
            var headers = r.IsDBNull(10) ? null : JsonSerializer.Deserialize(
                credentialProtector.UnprotectWebhookHeaders(id, new ProtectedCredential((byte[])r[10], (byte[])r[11], (byte[])r[12])),
                HyPanel.Server.Endpoints.ServerJsonSerializerContext.Default.WebhookHeaderArray);
            hooks.Add(new WebhookRecord(id, r.GetString(1), url, r.GetString(2), events, r.GetInt64(4) != 0,
                SqliteValue.ToDateTimeOffset(r.GetString(8)), SqliteValue.ToDateTimeOffset(r.GetString(9)),
                headers ?? []));
        }

        return hooks;
    }

    /// <summary>Creates or replaces a webhook. On replace, a null <paramref name="url"/> keeps the stored one.</summary>
    public async Task<bool> SaveWebhookAsync(Guid id, string name, string? url, string bodyTemplate,
        IReadOnlyList<string>? events, bool enabled, bool create, CancellationToken ct,
        IReadOnlyList<WebhookHeader>? headers = null)
    {
        if (create && url is null) throw new ArgumentNullException(nameof(url));
        var now = SqliteValue.ToUtcText(timeProvider.GetUtcNow());
        await using var c = await connectionFactory.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = create
            ? """
              INSERT INTO webhooks (id,name,body_template,events_json,enabled,url_nonce,url_ciphertext,url_tag,
                                    headers_nonce,headers_ciphertext,headers_tag,created_at_utc,updated_at_utc)
              VALUES (@id,@name,@template,@events,@enabled,@urlNonce,@urlCipher,@urlTag,
                      @headersNonce,@headersCipher,@headersTag,@now,@now);
              """
            : $"""
               UPDATE webhooks SET name=@name,body_template=@template,events_json=@events,enabled=@enabled,updated_at_utc=@now,
                 headers_nonce=@headersNonce,headers_ciphertext=@headersCipher,headers_tag=@headersTag
                 {(url is not null ? ",url_nonce=@urlNonce,url_ciphertext=@urlCipher,url_tag=@urlTag" : "")}
               WHERE id=@id;
               """;
        cmd.Parameters.AddWithValue("@id", id.ToString("D"));
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@template", bodyTemplate);
        cmd.Parameters.AddWithValue("@events", events is null ? DBNull.Value
            : JsonSerializer.Serialize(events.ToArray(), HyPanel.Server.Endpoints.ServerJsonSerializerContext.Default.StringArray));
        cmd.Parameters.AddWithValue("@enabled", enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("@now", now);
        if (url is not null)
        {
            var protectedUrl = credentialProtector.ProtectWebhookUrl(id, url);
            cmd.Parameters.Add("@urlNonce", SqliteType.Blob).Value = protectedUrl.Nonce;
            cmd.Parameters.Add("@urlCipher", SqliteType.Blob).Value = protectedUrl.Ciphertext;
            cmd.Parameters.Add("@urlTag", SqliteType.Blob).Value = protectedUrl.Tag;
        }

        var protectedHeaders = headers is not { Count: > 0 } ? null
            : credentialProtector.ProtectWebhookHeaders(id, JsonSerializer.Serialize(headers.ToArray(),
                HyPanel.Server.Endpoints.ServerJsonSerializerContext.Default.WebhookHeaderArray));
        cmd.Parameters.Add("@headersNonce", SqliteType.Blob).Value = (object?)protectedHeaders?.Nonce ?? DBNull.Value;
        cmd.Parameters.Add("@headersCipher", SqliteType.Blob).Value = (object?)protectedHeaders?.Ciphertext ?? DBNull.Value;
        cmd.Parameters.Add("@headersTag", SqliteType.Blob).Value = (object?)protectedHeaders?.Tag ?? DBNull.Value;
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> DeleteWebhookAsync(Guid id, CancellationToken ct)
    {
        await using var c = await connectionFactory.OpenAsync(ct);
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
        await using var deliveries = c.CreateCommand();
        deliveries.Transaction = tx;
        deliveries.CommandText = "DELETE FROM webhook_deliveries WHERE webhook_id=@id;";
        deliveries.Parameters.AddWithValue("@id", id.ToString("D"));
        await deliveries.ExecuteNonQueryAsync(ct);
        await using var hook = c.CreateCommand();
        hook.Transaction = tx;
        hook.CommandText = "DELETE FROM webhooks WHERE id=@id;";
        hook.Parameters.AddWithValue("@id", id.ToString("D"));
        var deleted = await hook.ExecuteNonQueryAsync(ct) == 1;
        await tx.CommitAsync(ct);
        return deleted;
    }

    /// <summary>Records one delivery attempt and keeps only the latest attempts across all webhooks.</summary>
    public async Task RecordWebhookDeliveryAsync(WebhookDeliveryRecord delivery, CancellationToken ct)
    {
        await using var c = await connectionFactory.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
                          INSERT INTO webhook_deliveries (id,webhook_id,event,title,attempt,success,status_code,error,attempted_at_utc)
                          SELECT @id,@hook,@event,@title,@attempt,@success,@status,@error,@at
                          WHERE EXISTS (SELECT 1 FROM webhooks WHERE id=@hook);
                          DELETE FROM webhook_deliveries WHERE id NOT IN (
                              SELECT id FROM webhook_deliveries ORDER BY attempted_at_utc DESC, id LIMIT @keep);
                          """;
        cmd.Parameters.AddWithValue("@id", delivery.Id.ToString("D"));
        cmd.Parameters.AddWithValue("@hook", delivery.WebhookId.ToString("D"));
        cmd.Parameters.AddWithValue("@event", delivery.Event);
        cmd.Parameters.AddWithValue("@title", delivery.Title);
        cmd.Parameters.AddWithValue("@attempt", delivery.Attempt);
        cmd.Parameters.AddWithValue("@success", delivery.Success ? 1 : 0);
        cmd.Parameters.AddWithValue("@status", delivery.StatusCode is { } code ? code : DBNull.Value);
        cmd.Parameters.AddWithValue("@error", delivery.Error is null ? DBNull.Value : delivery.Error);
        cmd.Parameters.AddWithValue("@at", SqliteValue.ToUtcText(delivery.AttemptedAtUtc));
        cmd.Parameters.AddWithValue("@keep", MaximumWebhookDeliveries);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<WebhookDeliveryRecord>> GetWebhookDeliveriesAsync(int limit, CancellationToken ct)
    {
        var deliveries = new List<WebhookDeliveryRecord>();
        await using var c = await connectionFactory.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
                          SELECT id,webhook_id,event,title,attempt,success,status_code,error,attempted_at_utc
                          FROM webhook_deliveries ORDER BY attempted_at_utc DESC, id LIMIT @limit;
                          """;
        cmd.Parameters.AddWithValue("@limit", limit);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            deliveries.Add(new WebhookDeliveryRecord(SqliteValue.ToGuid(r.GetString(0)), SqliteValue.ToGuid(r.GetString(1)),
                r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetInt64(5) != 0,
                r.IsDBNull(6) ? null : r.GetInt32(6), r.IsDBNull(7) ? null : r.GetString(7),
                SqliteValue.ToDateTimeOffset(r.GetString(8))));
        return deliveries;
    }

    /// <summary>Enabled services on nodes that are not stopped by their traffic cap, with their latest report.</summary>
    public async Task<IReadOnlyList<NotificationServiceRow>> GetNotificationServicesAsync(CancellationToken ct)
    {
        var rows = new List<NotificationServiceRow>();
        await using var c = await connectionFactory.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
                          SELECT s.id,s.name,n.id,n.display_name,rs.status,rs.error_message
                          FROM service_instances s
                          JOIN nodes n ON n.id=s.node_id
                          LEFT JOIN service_runtime_states rs ON rs.service_id=s.id
                          WHERE s.enabled=1 AND n.traffic_suspended=0;
                          """;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            rows.Add(new NotificationServiceRow(SqliteValue.ToGuid(r.GetString(0)), r.GetString(1),
                SqliteValue.ToGuid(r.GetString(2)), r.GetString(3), r.IsDBNull(4) ? null : r.GetInt32(4),
                r.IsDBNull(5) ? null : r.GetString(5)));
        return rows;
    }

    /// <summary>Enabled users with a traffic limit or an expiry, and what they have used.</summary>
    public async Task<IReadOnlyList<NotificationUserRow>> GetNotificationUsersAsync(CancellationToken ct)
    {
        var rows = new List<NotificationUserRow>();
        await using var c = await connectionFactory.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
                          SELECT u.id,u.username,u.traffic_limit_bytes,
                                 COALESCE((SELECT SUM(t.upload_bytes+t.download_bytes) FROM usage_totals t WHERE t.user_id=u.id),0),
                                 u.expires_at_utc
                          FROM users u
                          WHERE u.enabled=1 AND (u.traffic_limit_bytes IS NOT NULL OR u.expires_at_utc IS NOT NULL);
                          """;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            rows.Add(new NotificationUserRow(SqliteValue.ToGuid(r.GetString(0)), r.GetString(1),
                r.IsDBNull(2) ? null : r.GetInt64(2), r.GetInt64(3),
                r.IsDBNull(4) ? null : SqliteValue.ToDateTimeOffset(r.GetString(4))));
        return rows;
    }

    public async Task<IReadOnlyList<NotificationCertificateRow>> GetNotificationCertificatesAsync(CancellationToken ct)
    {
        var rows = new List<NotificationCertificateRow>();
        await using var c = await connectionFactory.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,name,expires_at_utc,acme_status,acme_error FROM certificates;";
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            rows.Add(new NotificationCertificateRow(SqliteValue.ToGuid(r.GetString(0)), r.GetString(1),
                r.IsDBNull(2) ? null : SqliteValue.ToDateTimeOffset(r.GetString(2)),
                r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
        return rows;
    }
}
