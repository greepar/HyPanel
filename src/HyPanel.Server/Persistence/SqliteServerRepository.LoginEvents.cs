namespace HyPanel.Server.Persistence;

/// <summary>One sign-in attempt. <see cref="Username"/> is what was typed (null for a passkey that did not verify).</summary>
internal sealed record LoginEventRecord(Guid Id, DateTimeOffset OccurredAtUtc, string? Username, string Method,
    string Result, string IpAddress, string? UserAgent);

internal static class LoginMethods
{
    public const string Password = "Password";
    public const string Passkey = "Passkey";
    public const string Setup = "Setup";
}

internal static class LoginResults
{
    public const string Success = "Success";
    public const string Failed = "Failed";

    /// <summary>Refused without checking: the address is locked out after too many failures.</summary>
    public const string Locked = "Locked";
}

internal sealed partial class SqliteServerRepository
{
    private const int MaximumLoginEvents = 1000;

    /// <summary>Records an attempt and keeps only the latest <see cref="MaximumLoginEvents"/>.</summary>
    public async Task RecordLoginEventAsync(LoginEventRecord login, CancellationToken ct)
    {
        await using var c = await connectionFactory.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
                          INSERT INTO login_events (id,occurred_at_utc,username,method,result,ip_address,user_agent)
                          VALUES (@id,@at,@username,@method,@result,@ip,@agent);
                          DELETE FROM login_events WHERE id NOT IN (
                              SELECT id FROM login_events ORDER BY occurred_at_utc DESC, id LIMIT @keep);
                          """;
        cmd.Parameters.AddWithValue("@id", login.Id.ToString("D"));
        cmd.Parameters.AddWithValue("@at", SqliteValue.ToUtcText(login.OccurredAtUtc));
        cmd.Parameters.AddWithValue("@username", login.Username is null ? DBNull.Value : login.Username);
        cmd.Parameters.AddWithValue("@method", login.Method);
        cmd.Parameters.AddWithValue("@result", login.Result);
        cmd.Parameters.AddWithValue("@ip", login.IpAddress);
        cmd.Parameters.AddWithValue("@agent", login.UserAgent is null ? DBNull.Value : login.UserAgent);
        cmd.Parameters.AddWithValue("@keep", MaximumLoginEvents);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The latest attempts, newest first; <paramref name="failuresOnly"/> leaves out successful ones.</summary>
    public async Task<IReadOnlyList<LoginEventRecord>> GetLoginEventsAsync(int limit, bool failuresOnly, CancellationToken ct)
    {
        var events = new List<LoginEventRecord>();
        await using var c = await connectionFactory.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
                          SELECT id,occurred_at_utc,username,method,result,ip_address,user_agent FROM login_events
                          WHERE @failures=0 OR result<>'Success'
                          ORDER BY occurred_at_utc DESC, id LIMIT @limit;
                          """;
        cmd.Parameters.AddWithValue("@failures", failuresOnly ? 1 : 0);
        cmd.Parameters.AddWithValue("@limit", limit);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            events.Add(new LoginEventRecord(SqliteValue.ToGuid(r.GetString(0)), SqliteValue.ToDateTimeOffset(r.GetString(1)),
                r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                r.IsDBNull(6) ? null : r.GetString(6)));
        return events;
    }
}
