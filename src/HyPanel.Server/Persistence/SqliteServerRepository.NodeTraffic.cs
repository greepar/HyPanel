namespace HyPanel.Server.Persistence;

internal sealed partial class SqliteServerRepository
{
    /// <summary>
    /// Sets the day of month (1-28) the node's traffic counter restarts, or null to never reset. Like a user's reset
    /// day, changing it does not wipe the current period.
    /// </summary>
    public async Task<bool> RenameNodeAsync(Guid nodeId, string displayName, CancellationToken ct)
    {
        await using var c = await connectionFactory.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE nodes SET display_name=@name WHERE id=@id;";
        cmd.Parameters.AddWithValue("@id", nodeId.ToString("D"));
        cmd.Parameters.AddWithValue("@name", displayName);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> SetNodeCityAsync(Guid nodeId, string? city, CancellationToken ct)
    {
        await using var c = await connectionFactory.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE nodes SET city_override=@city WHERE id=@id;";
        cmd.Parameters.AddWithValue("@id", nodeId.ToString("D"));
        cmd.Parameters.AddWithValue("@city", city is null ? DBNull.Value : city);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> SetNodeTrafficResetDayAsync(Guid nodeId, int? day, CancellationToken ct)
    {
        await using var c = await connectionFactory.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE nodes SET traffic_reset_day=@day, traffic_reset_at_utc=COALESCE(traffic_reset_at_utc,@now) WHERE id=@id;";
        cmd.Parameters.AddWithValue("@id", nodeId.ToString("D"));
        cmd.Parameters.AddWithValue("@day", day is null ? DBNull.Value : day.Value);
        cmd.Parameters.AddWithValue("@now", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>
    /// 1 when the node's billed traffic (proxy traffic, doubled when both directions are billed) has reached its cap,
    /// else 0; written against the <c>nodes</c> row being updated.
    /// </summary>
    internal const string NodeOverTrafficLimitSql =
        "(CASE WHEN traffic_limit_bytes IS NOT NULL AND (traffic_upload_bytes + traffic_download_bytes)"
        + " * (CASE traffic_billing WHEN 'Both' THEN 2 ELSE 1 END) >= traffic_limit_bytes THEN 1 ELSE 0 END)";

    /// <summary>
    /// Sets the node's monthly traffic cap (null for none) and how its provider bills. The node stops or resumes on
    /// its next sync; the counter is not touched.
    /// </summary>
    public async Task<bool> SetNodeTrafficLimitAsync(Guid nodeId, long? limitBytes, string billing,
        CancellationToken ct)
    {
        await using var c = await connectionFactory.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE nodes SET traffic_limit_bytes=@limit, traffic_billing=@billing WHERE id=@id;";
        cmd.Parameters.AddWithValue("@id", nodeId.ToString("D"));
        cmd.Parameters.AddWithValue("@limit", limitBytes is null ? DBNull.Value : limitBytes.Value);
        cmd.Parameters.AddWithValue("@billing", billing);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>Clears the node's traffic counter now. Users' usage and limits are not touched.</summary>
    public async Task<bool> ResetNodeTrafficAsync(Guid nodeId, CancellationToken ct)
    {
        await using var c = await connectionFactory.OpenAsync(ct);
        return await ResetNodeTrafficAsync(c, nodeId, timeProvider.GetUtcNow(), ct);
    }

    /// <summary>Clears the counter of every node whose monthly reset boundary (00:00 UTC) passed since its last reset.</summary>
    public async Task<int> ResetDueNodeTrafficAsync(CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        var due = new List<Guid>();
        await using var c = await connectionFactory.OpenAsync(ct);
        await using (var select = c.CreateCommand())
        {
            select.CommandText =
                "SELECT id,traffic_reset_day,COALESCE(traffic_reset_at_utc,created_at_utc) FROM nodes WHERE traffic_reset_day IS NOT NULL;";
            await using var r = await select.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                if (SqliteValue.ToDateTimeOffset(r.GetString(2)) < LastTrafficResetBoundary(now, r.GetInt32(1)))
                    due.Add(SqliteValue.ToGuid(r.GetString(0)));
        }

        foreach (var nodeId in due) await ResetNodeTrafficAsync(c, nodeId, now, ct);
        return due.Count;
    }

    private static async Task<bool> ResetNodeTrafficAsync(Microsoft.Data.Sqlite.SqliteConnection c, Guid nodeId,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText =
            "UPDATE nodes SET traffic_upload_bytes=0, traffic_download_bytes=0, traffic_reset_at_utc=@now WHERE id=@id;";
        cmd.Parameters.AddWithValue("@id", nodeId.ToString("D"));
        cmd.Parameters.AddWithValue("@now", SqliteValue.ToUtcText(now));
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }
}
