using System.Security.Cryptography;
using HyPanel.Server.Security;
using HyPanel.Shared.Contracts;
using HyPanel.Shared.Serialization;
using Microsoft.Data.Sqlite;

namespace HyPanel.Server.Persistence;

internal sealed partial class SqliteServerRepository(
    SqliteConnectionFactory connectionFactory,
    TimeProvider timeProvider,
    ProxyCredentialProtector credentialProtector)
{
    public async Task<NodeRecord> CreateNodeAsync(Guid id, string displayName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);

        var createdAtUtc = timeProvider.GetUtcNow();
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
                               INSERT INTO nodes (id, display_name, desired_revision, created_at_utc, agent_update_policy)
                               VALUES (@id, @displayName, @desiredRevision, @createdAtUtc,
                                 (SELECT agent_update_default_policy FROM global_settings WHERE singleton=1));
                              """;
        command.Parameters.AddWithValue("@id", id.ToString("D"));
        command.Parameters.AddWithValue("@displayName", displayName);
        command.Parameters.AddWithValue("@desiredRevision", 0L);
        command.Parameters.AddWithValue("@createdAtUtc", SqliteValue.ToUtcText(createdAtUtc));
        await command.ExecuteNonQueryAsync(cancellationToken);
        return new NodeRecord(id, displayName, 0, createdAtUtc);
    }

    public async Task<NodeRecord?> GetNodeAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, display_name, desired_revision, created_at_utc FROM nodes WHERE id = @id;";
        command.Parameters.AddWithValue("@id", id.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadNode(reader) : null;
    }

    public async Task<bool> TrySetNodeDesiredRevisionAsync(Guid nodeId, long desiredRevision,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(desiredRevision);

        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE nodes SET desired_revision = @desiredRevision WHERE id = @id;";
        command.Parameters.AddWithValue("@id", nodeId.ToString("D"));
        command.Parameters.AddWithValue("@desiredRevision", desiredRevision);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<EnrollmentTokenIssue> CreateEnrollmentTokenAsync(Guid tokenId, Guid nodeId, string plaintextToken,
        DateTimeOffset expiresAtUtc, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(plaintextToken);

        var createdAtUtc = timeProvider.GetUtcNow();
        if (expiresAtUtc <= createdAtUtc)
        {
            throw new ArgumentOutOfRangeException(nameof(expiresAtUtc), "Expiration must be in the future.");
        }

        var tokenHash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(plaintextToken));
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
                              INSERT INTO enrollment_tokens (id, token_hash, node_id, created_at_utc, expires_at_utc, consumed_at_utc, consumed_by_agent_id)
                              VALUES (@id, @tokenHash, @nodeId, @createdAtUtc, @expiresAtUtc, NULL, NULL);
                              """;
        command.Parameters.AddWithValue("@id", tokenId.ToString("D"));
        command.Parameters.Add("@tokenHash", SqliteType.Blob).Value = tokenHash;
        command.Parameters.AddWithValue("@nodeId", nodeId.ToString("D"));
        command.Parameters.AddWithValue("@createdAtUtc", SqliteValue.ToUtcText(createdAtUtc));
        command.Parameters.AddWithValue("@expiresAtUtc", SqliteValue.ToUtcText(expiresAtUtc));
        await command.ExecuteNonQueryAsync(cancellationToken);

        return new EnrollmentTokenIssue(
            new EnrollmentTokenRecord(tokenId, nodeId, createdAtUtc, expiresAtUtc, null, null),
            plaintextToken);
    }

    public async Task<EnrollmentTokenRecord?> GetEnrollmentTokenAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
                              SELECT id, node_id, created_at_utc, expires_at_utc, consumed_at_utc, consumed_by_agent_id
                              FROM enrollment_tokens
                              WHERE id = @id;
                              """;
        command.Parameters.AddWithValue("@id", id.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadEnrollmentToken(reader) : null;
    }

    public async Task<AgentEnrollmentResult?> TryConsumeEnrollmentTokenAndCreateAgentAsync(
        string plaintextToken,
        Guid agentId,
        string plaintextAgentSecret,
        string reportedVersion,
        string reportedPlatform,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(plaintextToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(plaintextAgentSecret);
        ArgumentException.ThrowIfNullOrWhiteSpace(reportedVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(reportedPlatform);

        var tokenHash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(plaintextToken));
        var secretHash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(plaintextAgentSecret));
        var nowUtc = timeProvider.GetUtcNow();

        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        var nodeId = await GetEligibleTokenNodeIdAsync(connection, transaction, tokenHash, nowUtc, cancellationToken);
        if (nodeId is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        Guid enrolledAgentId;
        await using (var upsertAgent = connection.CreateCommand())
        {
            upsertAgent.Transaction = transaction;
            upsertAgent.CommandText = """
                                       INSERT INTO agents (
                                           id, node_id, secret_hash, enrolled_at_utc, last_seen_at_utc,
                                           reported_version, reported_platform, applied_revision, latest_metric_snapshot_json)
                                       VALUES (@id, @nodeId, @secretHash, @enrolledAtUtc, NULL, @reportedVersion, @reportedPlatform, 0, NULL)
                                       ON CONFLICT(node_id) DO UPDATE SET
                                           secret_hash = excluded.secret_hash,
                                           enrolled_at_utc = excluded.enrolled_at_utc,
                                           last_seen_at_utc = NULL,
                                           reported_version = excluded.reported_version,
                                           reported_platform = excluded.reported_platform,
                                           applied_revision = 0,
                                           latest_metric_snapshot_json = NULL
                                       RETURNING id;
                                       """;
            upsertAgent.Parameters.AddWithValue("@id", agentId.ToString("D"));
            upsertAgent.Parameters.AddWithValue("@nodeId", nodeId.Value.ToString("D"));
            upsertAgent.Parameters.Add("@secretHash", SqliteType.Blob).Value = secretHash;
            upsertAgent.Parameters.AddWithValue("@enrolledAtUtc", SqliteValue.ToUtcText(nowUtc));
            upsertAgent.Parameters.AddWithValue("@reportedVersion", reportedVersion);
            upsertAgent.Parameters.AddWithValue("@reportedPlatform", reportedPlatform);
            enrolledAgentId = SqliteValue.ToGuid((string)(await upsertAgent.ExecuteScalarAsync(cancellationToken)
                ?? throw new InvalidOperationException("Agent enrollment did not return an identity.")));
        }

        if (!await TryConsumeTokenAsync(connection, transaction, tokenHash, enrolledAgentId, nowUtc, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await transaction.CommitAsync(cancellationToken);
        return new AgentEnrollmentResult(enrolledAgentId, nodeId.Value);
    }

    public async Task<AgentRecord?> GetAgentAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
                               SELECT id, node_id, enrolled_at_utc, last_seen_at_utc, reported_version,
                                      reported_platform, applied_revision, latest_metric_snapshot_json, public_ipv4
                               FROM agents WHERE id = @id;
                               """;
        command.Parameters.AddWithValue("@id", id.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAgent(reader) : null;
    }

    public async Task<AgentAuthenticationRecord?> GetAgentAuthenticationAsync(Guid agentId,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, node_id, secret_hash FROM agents WHERE id = @id;";
        command.Parameters.AddWithValue("@id", agentId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new AgentAuthenticationRecord(
            SqliteValue.ToGuid(reader.GetString(0)),
            SqliteValue.ToGuid(reader.GetString(1)),
            reader.GetFieldValue<byte[]>(2));
    }

    public async Task<byte[]?> GetRevokedAgentSecretHashAsync(Guid agentId, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT secret_hash FROM revoked_agents WHERE agent_id = @id;";
        command.Parameters.AddWithValue("@id", agentId.ToString("D"));
        return await command.ExecuteScalarAsync(cancellationToken) as byte[];
    }

    /// <summary>
    /// Removes a Node together with its Agent identity, services and every row that references them.
    /// The Agent's secret hash is kept as a tombstone so the Agent can be told to stand down.
    /// </summary>
    public async Task<bool> DeleteNodeAsync(Guid nodeId, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var node = nodeId.ToString("D");
            async Task<int> ExecAsync(SqliteConnection db, SqliteTransaction tx, string sql)
            {
                await using var command = db.CreateCommand();
                command.Transaction = tx;
                command.CommandText = sql;
                command.Parameters.AddWithValue("@node", node);
                command.Parameters.AddWithValue("@now", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
                return await command.ExecuteNonQueryAsync(cancellationToken);
            }

            const string services = "SELECT id FROM service_instances WHERE node_id = @node";
            const string agents = "SELECT id FROM agents WHERE node_id = @node";
            await ExecAsync(connection, transaction, $"DELETE FROM agent_commands WHERE agent_id IN ({agents}) OR target_service_id IN ({services});");
            foreach (var table in new[]
                     {
                         "usage_totals", "user_service_credentials", "user_service_bindings", "service_public_endpoints",
                         "service_runtime_states", "user_group_services"
                     })
                await ExecAsync(connection, transaction, $"DELETE FROM {table} WHERE service_id IN ({services});");
            await ExecAsync(connection, transaction, "DELETE FROM service_instances WHERE node_id = @node;");
            await ExecAsync(connection, transaction, $"DELETE FROM usage_batches WHERE agent_id IN ({agents});");
            await ExecAsync(connection, transaction, "DELETE FROM enrollment_tokens WHERE node_id = @node;");
            await ExecAsync(connection, transaction, $"""
                INSERT OR REPLACE INTO revoked_agents (agent_id, secret_hash, revoked_at_utc)
                SELECT id, secret_hash, @now FROM agents WHERE node_id = @node;
                """);
            await ExecAsync(connection, transaction, "DELETE FROM agents WHERE node_id = @node;");
            if (await ExecAsync(connection, transaction, "DELETE FROM nodes WHERE id = @node;") != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<bool> TryUpdateAgentReportAsync(
        Guid agentId,
        string reportedVersion,
        string reportedPlatform,
        long appliedRevision,
        string? latestMetricSnapshotJson,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportedVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(reportedPlatform);
        ArgumentOutOfRangeException.ThrowIfNegative(appliedRevision);

        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
                              UPDATE agents
                              SET last_seen_at_utc = @lastSeenAtUtc,
                                  reported_version = @reportedVersion,
                                  reported_platform = @reportedPlatform,
                                  applied_revision = @appliedRevision,
                                  latest_metric_snapshot_json = @latestMetricSnapshotJson
                              WHERE id = @id;
                              """;
        command.Parameters.AddWithValue("@id", agentId.ToString("D"));
        command.Parameters.AddWithValue("@lastSeenAtUtc", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
        command.Parameters.AddWithValue("@reportedVersion", reportedVersion);
        command.Parameters.AddWithValue("@reportedPlatform", reportedPlatform);
        command.Parameters.AddWithValue("@appliedRevision", appliedRevision);
        command.Parameters.AddWithValue("@latestMetricSnapshotJson", SqliteValue.ToDbValue(latestMetricSnapshotJson));
        return await command.ExecuteNonQueryAsync(cancellationToken) >= 1;
    }

    public async Task<IReadOnlyList<NodeObservationRecord>> GetNodeObservationsAsync(
        CancellationToken cancellationToken)
    {
        var observations = new List<NodeObservationRecord>();
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
                              SELECT n.id, n.display_name, n.desired_revision,
                                     a.id, a.last_seen_at_utc, a.reported_version, a.reported_platform, a.applied_revision,
                                      a.latest_metric_snapshot_json, n.agent_update_policy, n.desired_agent_version,
                                      n.agent_update_id, a.update_status, a.update_target_version,
                                       a.update_started_at_utc, a.update_error, a.public_ipv4, a.country_code,
                                       a.public_ipv6, n.traffic_upload_bytes, n.traffic_download_bytes,
                                       n.traffic_reset_day, COALESCE(n.traffic_reset_at_utc, n.created_at_utc),
                                       a.city, a.region, n.city_override,
                                       n.traffic_limit_bytes, n.traffic_billing, n.traffic_suspended
                              FROM nodes n
                              LEFT JOIN agents a ON a.node_id = n.id
                              ORDER BY n.created_at_utc, n.id;
                              """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            observations.Add(new NodeObservationRecord(
                SqliteValue.ToGuid(reader.GetString(0)),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.IsDBNull(3) ? null : SqliteValue.ToGuid(reader.GetString(3)),
                reader.IsDBNull(4) ? null : SqliteValue.ToDateTimeOffset(reader.GetString(4)),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : SqliteValue.ToGuid(reader.GetString(11)),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.IsDBNull(13) ? null : reader.GetString(13),
                reader.IsDBNull(14) ? null : SqliteValue.ToDateTimeOffset(reader.GetString(14)),
                reader.IsDBNull(15) ? null : reader.GetString(15),
                reader.IsDBNull(16) ? null : reader.GetString(16),
                reader.IsDBNull(17) ? null : reader.GetString(17),
                reader.IsDBNull(18) ? null : reader.GetString(18),
                reader.GetInt64(19),
                reader.GetInt64(20),
                reader.IsDBNull(21) ? null : reader.GetInt32(21),
                SqliteValue.ToDateTimeOffset(reader.GetString(22)),
                reader.IsDBNull(23) ? null : reader.GetString(23),
                reader.IsDBNull(24) ? null : reader.GetString(24),
                reader.IsDBNull(25) ? null : reader.GetString(25),
                reader.IsDBNull(26) ? null : reader.GetInt64(26),
                reader.GetString(27),
                reader.GetInt64(28) != 0));
        }

        return observations;
    }

    public async Task<AgentUpdateTargetRecord?> GetAgentUpdateTargetAsync(Guid agentId,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT n.id, a.id, a.reported_version, a.reported_platform, n.agent_update_policy,
                   n.desired_agent_version, n.agent_update_id
            FROM agents a INNER JOIN nodes n ON n.id = a.node_id WHERE a.id = @agentId;
            """;
        command.Parameters.AddWithValue("@agentId", agentId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(2) || reader.IsDBNull(3)) return null;
        return new AgentUpdateTargetRecord(SqliteValue.ToGuid(reader.GetString(0)),
            SqliteValue.ToGuid(reader.GetString(1)), reader.GetString(2), reader.GetString(3), reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : SqliteValue.ToGuid(reader.GetString(6)));
    }

    public async Task<bool> SetAgentUpdatePolicyAsync(Guid nodeId, string policy,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE nodes SET agent_update_policy = @policy WHERE id = @nodeId;";
        command.Parameters.AddWithValue("@nodeId", nodeId.ToString("D"));
        command.Parameters.AddWithValue("@policy", policy);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> RequestAgentUpdateAsync(Guid nodeId, string version, Guid updateId,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE nodes SET desired_agent_version = @version, agent_update_id = @updateId
            WHERE id = @nodeId AND EXISTS (SELECT 1 FROM agents WHERE node_id = @nodeId);
            UPDATE agents SET update_status = NULL, update_target_version = NULL,
                update_started_at_utc = NULL, update_error = NULL
            WHERE node_id = @nodeId AND changes() = 1;
            """;
        command.Parameters.AddWithValue("@nodeId", nodeId.ToString("D"));
        command.Parameters.AddWithValue("@version", version);
        command.Parameters.AddWithValue("@updateId", updateId.ToString("D"));
        return await command.ExecuteNonQueryAsync(cancellationToken) >= 1;
    }

    public async Task RecordAgentUpdateReportAsync(Guid agentId, AgentUpdateReport? report,
        CancellationToken cancellationToken)
    {
        if (report is null) return;
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE agents SET update_status = @status, update_target_version = @target,
                update_started_at_utc = @started, update_error = @error
            WHERE id = @agentId AND EXISTS (
                SELECT 1 FROM nodes n WHERE n.id = agents.node_id AND n.agent_update_id = @updateId);
            """;
        command.Parameters.AddWithValue("@agentId", agentId.ToString("D"));
        command.Parameters.AddWithValue("@updateId", report.UpdateId.ToString("D"));
        command.Parameters.AddWithValue("@status", report.Status.ToString());
        command.Parameters.AddWithValue("@target", report.TargetVersion);
        command.Parameters.AddWithValue("@started", SqliteValue.ToUtcText(report.StartedAt));
        command.Parameters.AddWithValue("@error", SqliteValue.ToDbValue(report.LastError));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<AgentCommandRecord?> CreateRunHealthCheckCommandAsync(
        Guid commandId,
        Guid agentId,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken)
    {
        var createdAtUtc = timeProvider.GetUtcNow();
        if (expiresAtUtc <= createdAtUtc)
        {
            throw new ArgumentOutOfRangeException(nameof(expiresAtUtc), "Expiration must be in the future.");
        }

        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
                              INSERT INTO agent_commands (
                                  id, agent_id, type, status, created_at_utc, started_at_utc, completed_at_utc, error_code, error_message, expires_at_utc)
                              SELECT @id, @agentId, 'RunHealthCheck', 'Pending', @createdAtUtc, NULL, NULL, NULL, NULL, @expiresAtUtc
                              WHERE EXISTS (SELECT 1 FROM agents WHERE id = @agentId);
                              """;
        command.Parameters.AddWithValue("@id", commandId.ToString("D"));
        command.Parameters.AddWithValue("@agentId", agentId.ToString("D"));
        command.Parameters.AddWithValue("@createdAtUtc", SqliteValue.ToUtcText(createdAtUtc));
        command.Parameters.AddWithValue("@expiresAtUtc", SqliteValue.ToUtcText(expiresAtUtc));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            return null;
        }

        return new AgentCommandRecord(
            commandId,
            agentId,
            "RunHealthCheck",
            "Pending",
            createdAtUtc,
            null,
            null,
            null,
            null,
            expiresAtUtc,
            null,
            null);
    }

    public async Task<AgentCommandRecord?> CreateCollectServiceLogsCommandAsync(
        Guid commandId, Guid nodeId, Guid serviceId, DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken)
    {
        var createdAtUtc = timeProvider.GetUtcNow();
        if (expiresAtUtc <= createdAtUtc)
            throw new ArgumentOutOfRangeException(nameof(expiresAtUtc), "Expiration must be in the future.");
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
                              INSERT INTO agent_commands (
                                  id, agent_id, type, status, created_at_utc, started_at_utc, completed_at_utc,
                                  error_code, error_message, expires_at_utc, target_service_id, output)
                              SELECT @id, a.id, 'CollectServiceLogs', 'Pending', @created, NULL, NULL,
                                     NULL, NULL, @expires, s.id, NULL
                              FROM service_instances s
                              INNER JOIN agents a ON a.node_id = @node
                              WHERE s.id = @service AND s.node_id = @node
                                AND NOT EXISTS (
                                  SELECT 1 FROM agent_commands active
                                  WHERE active.target_service_id = s.id
                                    AND active.agent_id = a.id
                                    AND active.type = 'CollectServiceLogs'
                                    AND active.status IN ('Pending', 'Running')
                                    AND (active.expires_at_utc IS NULL OR active.expires_at_utc > @created));
                              """;
        command.Parameters.AddWithValue("@id", commandId.ToString("D"));
        command.Parameters.AddWithValue("@node", nodeId.ToString("D"));
        command.Parameters.AddWithValue("@service", serviceId.ToString("D"));
        command.Parameters.AddWithValue("@created", SqliteValue.ToUtcText(createdAtUtc));
        command.Parameters.AddWithValue("@expires", SqliteValue.ToUtcText(expiresAtUtc));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await using var prune = connection.CreateCommand();
        prune.Transaction = transaction;
        prune.CommandText = """
                            DELETE FROM agent_commands
                            WHERE target_service_id = @service
                              AND type = 'CollectServiceLogs'
                              AND status IN ('Pending', 'Running')
                              AND expires_at_utc IS NOT NULL
                              AND expires_at_utc <= @created;
                            DELETE FROM agent_commands
                            WHERE target_service_id = @service AND type = 'CollectServiceLogs'
                              AND status IN ('Succeeded', 'Failed')
                              AND id NOT IN (
                                SELECT id FROM agent_commands
                                WHERE target_service_id = @service AND type = 'CollectServiceLogs'
                                  AND status IN ('Succeeded', 'Failed')
                                ORDER BY created_at_utc DESC LIMIT 20);
                            """;
        prune.Parameters.AddWithValue("@service", serviceId.ToString("D"));
        prune.Parameters.AddWithValue("@created", SqliteValue.ToUtcText(createdAtUtc));
        await prune.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetAgentCommandAsync(commandId, cancellationToken);
    }

    public async Task<bool> TryUpdateAgentSyncAsync(
        Guid agentId,
        string reportedVersion,
        string reportedPlatform,
        long appliedRevision,
        string? latestMetricSnapshotJson,
        IReadOnlyList<ServiceRuntimeState> serviceStates,
        IReadOnlyList<AgentCommandResult> commandResults,
        CancellationToken cancellationToken,
        IReadOnlyList<UsageBatch>? usageBatches = null,
        string? publicIpv4 = null,
        string? countryCode = null,
        string? publicIpv6 = null,
        string? city = null,
        string? region = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportedVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(reportedPlatform);
        ArgumentOutOfRangeException.ThrowIfNegative(appliedRevision);
        ArgumentNullException.ThrowIfNull(commandResults);
        ArgumentNullException.ThrowIfNull(serviceStates);

        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (var updateAgent = connection.CreateCommand())
            {
                updateAgent.Transaction = transaction;
                updateAgent.CommandText = """
                                          UPDATE agents
                                          SET last_seen_at_utc = @lastSeenAtUtc,
                                              reported_version = @reportedVersion,
                                               reported_platform = @reportedPlatform,
                                               applied_revision = @appliedRevision,
                                               latest_metric_snapshot_json = @latestMetricSnapshotJson,
                                               public_ipv4 = COALESCE(@publicIpv4, public_ipv4),
                                               country_code = COALESCE(@countryCode, country_code),
                                               city = COALESCE(@city, city),
                                               region = COALESCE(@region, region),
                                               -- Not coalesced: the Agent forgets an IPv6 that stopped working, and
                                               -- the Panel must stop handing out entries for it.
                                               public_ipv6 = @publicIpv6
                                          WHERE id = @id;
                                          """;
                updateAgent.Parameters.AddWithValue("@id", agentId.ToString("D"));
                updateAgent.Parameters.AddWithValue("@lastSeenAtUtc", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
                updateAgent.Parameters.AddWithValue("@reportedVersion", reportedVersion);
                updateAgent.Parameters.AddWithValue("@reportedPlatform", reportedPlatform);
                updateAgent.Parameters.AddWithValue("@appliedRevision", appliedRevision);
                updateAgent.Parameters.AddWithValue("@latestMetricSnapshotJson",
                    SqliteValue.ToDbValue(latestMetricSnapshotJson));
                updateAgent.Parameters.AddWithValue("@publicIpv4", SqliteValue.ToDbValue(publicIpv4));
                updateAgent.Parameters.AddWithValue("@countryCode", SqliteValue.ToDbValue(countryCode));
                updateAgent.Parameters.AddWithValue("@city", SqliteValue.ToDbValue(city));
                updateAgent.Parameters.AddWithValue("@region", SqliteValue.ToDbValue(region));
                updateAgent.Parameters.AddWithValue("@publicIpv6", SqliteValue.ToDbValue(publicIpv6));
                if (await updateAgent.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return false;
                }
            }

            foreach (var result in commandResults)
            {
                if (!await RecordCommandResultAsync(connection, transaction, agentId, result, cancellationToken))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return false;
                }
            }

            foreach (var state in serviceStates)
            {
                await UpsertServiceRuntimeStateAsync(connection, transaction, agentId, state, cancellationToken);
            }

            if (usageBatches is not null)
            {
                foreach (var batch in usageBatches)
                {
                    if (!await RecordUsageBatchAsync(connection, transaction, agentId, batch, cancellationToken))
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        return false;
                    }
                }
            }

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<long?> GetNodeDesiredRevisionForAgentAsync(Guid agentId, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT n.desired_revision FROM agents a INNER JOIN nodes n ON n.id = a.node_id WHERE a.id = @agentId;";
        command.Parameters.AddWithValue("@agentId", agentId.ToString("D"));
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is long revision ? revision : null;
    }

    public async Task<IReadOnlyList<ServiceInstanceWithRuntimeRecord>> GetServicesForNodeAsync(Guid nodeId,
        CancellationToken cancellationToken)
    {
        var services = new List<ServiceInstanceWithRuntimeRecord>();
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
                               SELECT s.id, s.node_id, s.name, s.backend_type, s.backend_version, s.enabled, s.config_schema_version, s.config_json, s.created_at_utc, s.updated_at_utc, s.backend_update_policy,
                                     r.service_id, r.status, r.backend_version, r.applied_config_sha256, r.traffic_upload_bytes, r.traffic_download_bytes, r.traffic_observed_at_utc, r.observed_at_utc, r.error_code, r.error_message,
                                     s.ipv6_entry
                              FROM service_instances s
                              LEFT JOIN service_runtime_states r ON r.service_id = s.id
                              WHERE s.node_id = @nodeId
                              ORDER BY s.created_at_utc, s.id;
                              """;
        command.Parameters.AddWithValue("@nodeId", nodeId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var service = new ServiceInstanceRecord(SqliteValue.ToGuid(reader.GetString(0)),
                SqliteValue.ToGuid(reader.GetString(1)), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetInt64(5) != 0, reader.GetInt32(6), reader.GetString(7),
                SqliteValue.ToDateTimeOffset(reader.GetString(8)), SqliteValue.ToDateTimeOffset(reader.GetString(9)),
                reader.GetString(10), reader.GetInt64(21) != 0);
            ServiceRuntimeStateRecord? runtime = reader.IsDBNull(11)
                ? null
                : new ServiceRuntimeStateRecord(SqliteValue.ToGuid(reader.GetString(11)), reader.GetInt32(12),
                    reader.IsDBNull(13) ? null : reader.GetString(13),
                    reader.IsDBNull(14) ? null : reader.GetString(14), reader.IsDBNull(15) ? null : reader.GetInt64(15),
                    reader.IsDBNull(16) ? null : reader.GetInt64(16),
                    reader.IsDBNull(17) ? null : SqliteValue.ToDateTimeOffset(reader.GetString(17)),
                    SqliteValue.ToDateTimeOffset(reader.GetString(18)),
                    reader.IsDBNull(19) ? null : reader.GetString(19),
                    reader.IsDBNull(20) ? null : reader.GetString(20));
            services.Add(new ServiceInstanceWithRuntimeRecord(service, runtime));
        }

        return services;
    }

    public async Task<IReadOnlyList<HealthServiceRecord>> GetHealthServicesAsync(CancellationToken cancellationToken)
    {
        var services = new List<HealthServiceRecord>();
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT s.id,s.node_id,s.name,r.status,r.error_code,r.error_message FROM service_instances s LEFT JOIN service_runtime_states r ON r.service_id=s.id;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            services.Add(new HealthServiceRecord(SqliteValue.ToGuid(reader.GetString(0)),
                SqliteValue.ToGuid(reader.GetString(1)), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        return services;
    }

    public async Task<(ServiceInstanceRecord? Service, long Revision)> CreateServiceAsync(ServiceInstanceRecord service,
        CancellationToken cancellationToken) =>
        await MutateServiceAsync(service.NodeId, async (connection, transaction) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                                   INSERT INTO service_instances (id, node_id, name, backend_type, backend_version, enabled, config_schema_version, config_json, created_at_utc, updated_at_utc, backend_update_policy)
                                   SELECT @id, @nodeId, @name, @backendType, @backendVersion, @enabled, @configSchemaVersion, @configJson, @createdAtUtc, @updatedAtUtc,
                                     (SELECT backend_update_default_policy FROM global_settings WHERE singleton=1)
                                  WHERE EXISTS (SELECT 1 FROM nodes WHERE id = @nodeId);
                                  """;
            AddServiceParameters(command, service);
            return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        }, service, cancellationToken);

    public async Task<(ServiceInstanceRecord? Service, long Revision)> UpdateServiceAsync(ServiceInstanceRecord service,
        CancellationToken cancellationToken) =>
        await MutateServiceAsync(service.NodeId, async (connection, transaction) =>
        {
            await ReencryptCredentialsAsync(connection, transaction, service, cancellationToken);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                                  UPDATE service_instances
                                  SET name = @name, backend_type = @backendType, backend_version = @backendVersion, enabled = @enabled, config_schema_version = @configSchemaVersion, config_json = @configJson, updated_at_utc = @updatedAtUtc
                                  WHERE id = @id AND node_id = @nodeId;
                                  """;
            AddServiceParameters(command, service);
            return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        }, service, cancellationToken);

    public async Task<long?> DeleteServiceAsync(Guid nodeId, Guid serviceId, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            foreach (var table in new[]
                     {
                         "agent_commands",
                          "usage_totals", "user_service_credentials", "user_service_bindings", "service_public_endpoints",
                         "service_runtime_states", "user_group_services"
                     })
            {
                await using var child = connection.CreateCommand();
                child.Transaction = transaction;
                child.CommandText = table == "agent_commands"
                    ? "DELETE FROM agent_commands WHERE target_service_id = @id;"
                    : $"DELETE FROM {table} WHERE service_id = @id;";
                child.Parameters.AddWithValue("@id", serviceId.ToString("D"));
                await child.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM service_instances WHERE id = @id AND node_id = @nodeId;";
            command.Parameters.AddWithValue("@id", serviceId.ToString("D"));
            command.Parameters.AddWithValue("@nodeId", nodeId.ToString("D"));
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            var revision = await IncrementRevisionAsync(connection, transaction, nodeId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return revision;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>Whether subscriptions offer the node's IPv6 for this service. Panel-only, so no revision bump.</summary>
    public async Task<bool> SetServiceIpv6EntryAsync(Guid nodeId, Guid serviceId, bool enabled,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE service_instances SET ipv6_entry=@enabled WHERE id=@id AND node_id=@node;";
        command.Parameters.AddWithValue("@enabled", enabled ? 1 : 0);
        command.Parameters.AddWithValue("@id", serviceId.ToString("D"));
        command.Parameters.AddWithValue("@node", nodeId.ToString("D"));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<long?> SetServiceEnabledAsync(Guid nodeId, Guid serviceId, bool enabled,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                "UPDATE service_instances SET enabled = @enabled, updated_at_utc = @updatedAtUtc WHERE id = @id AND node_id = @nodeId;";
            command.Parameters.AddWithValue("@enabled", enabled ? 1 : 0);
            command.Parameters.AddWithValue("@updatedAtUtc", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            command.Parameters.AddWithValue("@id", serviceId.ToString("D"));
            command.Parameters.AddWithValue("@nodeId", nodeId.ToString("D"));
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            var revision = await IncrementRevisionAsync(connection, transaction, nodeId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return revision;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>Distinct (backend type, version) pairs that any service is set to run.</summary>
    public async Task<IReadOnlyList<(string BackendType, string Version)>> GetBackendVersionsInUseAsync(
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT backend_type, backend_version FROM service_instances;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var versions = new List<(string, string)>();
        while (await reader.ReadAsync(cancellationToken)) versions.Add((reader.GetString(0), reader.GetString(1)));
        return versions;
    }

    public async Task<BackendUpdateTargetRecord?> GetBackendUpdateTargetAsync(Guid nodeId, Guid serviceId,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.node_id,s.id,s.backend_type,s.backend_version,a.reported_platform,s.backend_update_policy
            FROM service_instances s JOIN agents a ON a.node_id=s.node_id
            WHERE s.node_id=@node AND s.id=@service;
            """;
        command.Parameters.AddWithValue("@node", nodeId.ToString("D"));
        command.Parameters.AddWithValue("@service", serviceId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(4)
            ? new BackendUpdateTargetRecord(SqliteValue.ToGuid(reader.GetString(0)),
                SqliteValue.ToGuid(reader.GetString(1)), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5)) : null;
    }

    public async Task<long?> RequestBackendUpdateAsync(Guid nodeId, Guid serviceId, string version,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE service_instances SET backend_version=@version,updated_at_utc=@now WHERE id=@service AND node_id=@node;";
        update.Parameters.AddWithValue("@version", version);
        update.Parameters.AddWithValue("@now", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
        update.Parameters.AddWithValue("@service", serviceId.ToString("D"));
        update.Parameters.AddWithValue("@node", nodeId.ToString("D"));
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1) { await transaction.RollbackAsync(cancellationToken); return null; }
        var revision = await IncrementRevisionAsync(connection, transaction, nodeId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return revision;
    }

    public async Task<bool> SetBackendUpdatePolicyAsync(Guid nodeId, Guid serviceId, string policy,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE service_instances SET backend_update_policy=@policy,updated_at_utc=@now WHERE id=@service AND node_id=@node;";
        command.Parameters.AddWithValue("@policy", policy);
        command.Parameters.AddWithValue("@now", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
        command.Parameters.AddWithValue("@service", serviceId.ToString("D"));
        command.Parameters.AddWithValue("@node", nodeId.ToString("D"));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public const int FirstControlPort = 20_000;
    public const int LastControlPort = 20_255;

    /// <summary>
    /// Returns each service's loopback control port, assigning the lowest free port on the node to services that
    /// have none yet. Assignments are persisted, so a service keeps its port for its whole lifetime.
    /// </summary>
    public async Task<Dictionary<Guid, int>> EnsureControlPortsAsync(Guid nodeId, IReadOnlyList<Guid> serviceIds,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var assigned = new Dictionary<Guid, int>();
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT id,control_port FROM service_instances WHERE node_id=@node AND control_port IS NOT NULL;";
            read.Parameters.AddWithValue("@node", nodeId.ToString("D"));
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                assigned[SqliteValue.ToGuid(reader.GetString(0))] = reader.GetInt32(1);
        }
        var used = assigned.Values.ToHashSet();
        var next = FirstControlPort;
        foreach (var serviceId in serviceIds.Where(id => !assigned.ContainsKey(id)))
        {
            while (used.Contains(next) && next <= LastControlPort) next++;
            if (next > LastControlPort) throw new InvalidOperationException("No free control port on this node.");
            await using var write = connection.CreateCommand();
            write.Transaction = transaction;
            write.CommandText = "UPDATE service_instances SET control_port=@port WHERE id=@id AND node_id=@node;";
            write.Parameters.AddWithValue("@port", next);
            write.Parameters.AddWithValue("@id", serviceId.ToString("D"));
            write.Parameters.AddWithValue("@node", nodeId.ToString("D"));
            await write.ExecuteNonQueryAsync(cancellationToken);
            assigned[serviceId] = next;
            used.Add(next);
        }
        await transaction.CommitAsync(cancellationToken);
        return assigned;
    }

    /// <summary>The admin's custom Mihomo template, or null when the built-in default is in use.</summary>
    public async Task<string?> GetMihomoTemplateAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT mihomo_template FROM global_settings WHERE singleton=1;";
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task SetMihomoTemplateAsync(string? template, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE global_settings SET mihomo_template=@template,updated_at_utc=@now WHERE singleton=1;";
        command.Parameters.AddWithValue("@template", template is null ? DBNull.Value : template);
        command.Parameters.AddWithValue("@now", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The rules-page settings of the built-in profile; defaults when never saved or unreadable.</summary>
    public async Task<HyPanel.Server.Subscriptions.SubscriptionRules> GetSubscriptionRulesAsync(CancellationToken ct)
    {
        await using var connection = await connectionFactory.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT subscription_rules_json FROM global_settings WHERE singleton=1;";
        if (await command.ExecuteScalarAsync(ct) is not string json) return HyPanel.Server.Subscriptions.SubscriptionRules.Default;
        try
        {
            var rules = System.Text.Json.JsonSerializer.Deserialize(json,
                HyPanel.Server.Endpoints.ServerJsonSerializerContext.Default.SubscriptionRules);
            return rules is null ? HyPanel.Server.Subscriptions.SubscriptionRules.Default
                : new HyPanel.Server.Subscriptions.SubscriptionRules(rules.Disabled ?? [], rules.CustomRules ?? []);
        }
        catch (System.Text.Json.JsonException)
        {
            return HyPanel.Server.Subscriptions.SubscriptionRules.Default;
        }
    }

    public async Task SetSubscriptionRulesAsync(HyPanel.Server.Subscriptions.SubscriptionRules rules, CancellationToken ct)
    {
        await using var connection = await connectionFactory.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE global_settings SET subscription_rules_json=@rules,updated_at_utc=@now WHERE singleton=1;";
        command.Parameters.AddWithValue("@rules", System.Text.Json.JsonSerializer.Serialize(rules,
            HyPanel.Server.Endpoints.ServerJsonSerializerContext.Default.SubscriptionRules));
        command.Parameters.AddWithValue("@now", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<GlobalSettingsRecord> GetGlobalSettingsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT agent_update_default_policy,backend_update_default_policy,github_mirror_base_url,updated_at_utc,panel_url FROM global_settings WHERE singleton=1;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Global settings are missing.");
        return new GlobalSettingsRecord(reader.GetString(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2), SqliteValue.ToDateTimeOffset(reader.GetString(3)),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    public async Task SetPanelUrlAsync(string? panelUrl, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE global_settings SET panel_url=@url,updated_at_utc=@now WHERE singleton=1;";
        command.Parameters.AddWithValue("@url", panelUrl is null ? DBNull.Value : panelUrl);
        command.Parameters.AddWithValue("@now", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<GlobalSettingsRecord> UpdateGlobalSettingsAsync(string agentPolicy, string backendPolicy,
        string? mirror, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE global_settings SET agent_update_default_policy=@agent,backend_update_default_policy=@backend,github_mirror_base_url=@mirror,updated_at_utc=@now WHERE singleton=1;";
        command.Parameters.AddWithValue("@agent", agentPolicy);
        command.Parameters.AddWithValue("@backend", backendPolicy);
        command.Parameters.AddWithValue("@mirror", mirror is null ? DBNull.Value : mirror);
        command.Parameters.AddWithValue("@now", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
        await command.ExecuteNonQueryAsync(cancellationToken);
        return await GetGlobalSettingsAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<BackendUpdateTargetRecord>> GetAutomaticBackendUpdateTargetsAsync(
        CancellationToken cancellationToken)
    {
        var targets = new List<BackendUpdateTargetRecord>();
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.node_id,s.id,s.backend_type,s.backend_version,a.reported_platform,s.backend_update_policy
            FROM service_instances s JOIN agents a ON a.node_id=s.node_id
            WHERE s.backend_update_policy='Auto' AND a.reported_platform IS NOT NULL;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            targets.Add(new BackendUpdateTargetRecord(SqliteValue.ToGuid(reader.GetString(0)),
                SqliteValue.ToGuid(reader.GetString(1)), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5)));
        return targets;
    }

    public async Task<(long Revision, IReadOnlyList<ServiceInstanceRecord> Services)?> GetDesiredStateForAgentAsync(
        Guid agentId, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
                               SELECT n.desired_revision, s.id, s.node_id, s.name, s.backend_type, s.backend_version, s.enabled, s.config_schema_version, s.config_json, s.created_at_utc, s.updated_at_utc, s.backend_update_policy, n.traffic_suspended
                              FROM agents a INNER JOIN nodes n ON n.id = a.node_id LEFT JOIN service_instances s ON s.node_id = n.id
                              WHERE a.id = @agentId ORDER BY s.created_at_utc, s.id;
                              """;
        command.Parameters.AddWithValue("@agentId", agentId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var revision = reader.GetInt64(0);
        // A node stopped by its traffic cap keeps its services configured but runs none of them.
        var suspended = reader.GetInt64(12) != 0;
        var services = new List<ServiceInstanceRecord>();
        do
        {
            if (!reader.IsDBNull(1))
                services.Add(new ServiceInstanceRecord(SqliteValue.ToGuid(reader.GetString(1)),
                    SqliteValue.ToGuid(reader.GetString(2)), reader.GetString(3), reader.GetString(4),
                    reader.GetString(5), reader.GetInt64(6) != 0 && !suspended, reader.GetInt32(7), reader.GetString(8),
                    SqliteValue.ToDateTimeOffset(reader.GetString(9)),
                    SqliteValue.ToDateTimeOffset(reader.GetString(10)), reader.GetString(11)));
        } while (await reader.ReadAsync(cancellationToken));

        return (revision, services);
    }

    public async Task RefreshCredentialEligibilityAsync(Guid agentId, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var now = SqliteValue.ToUtcText(timeProvider.GetUtcNow());
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE user_service_credentials
            SET desired_eligible = CASE WHEN status='Active'
              AND EXISTS (SELECT 1 FROM users u WHERE u.id=user_id AND u.enabled=1
                AND (u.expires_at_utc IS NULL OR u.expires_at_utc>@now)
                AND (u.traffic_limit_bytes IS NULL OR COALESCE((SELECT SUM(t.upload_bytes+t.download_bytes) FROM usage_totals t WHERE t.user_id=u.id),0)<u.traffic_limit_bytes))
              THEN 1 ELSE 0 END,
              updated_at_utc=@now
            WHERE service_id IN (
              SELECT s.id FROM service_instances s JOIN agents a ON a.node_id=s.node_id WHERE a.id=@agent)
              AND desired_eligible <> CASE WHEN status='Active'
                AND EXISTS (SELECT 1 FROM users u WHERE u.id=user_id AND u.enabled=1
                  AND (u.expires_at_utc IS NULL OR u.expires_at_utc>@now)
                  AND (u.traffic_limit_bytes IS NULL OR COALESCE((SELECT SUM(t.upload_bytes+t.download_bytes) FROM usage_totals t WHERE t.user_id=u.id),0)<u.traffic_limit_bytes))
                THEN 1 ELSE 0 END;
            """;
        update.Parameters.AddWithValue("@agent", agentId.ToString("D"));
        update.Parameters.AddWithValue("@now", now);
        var changed = await update.ExecuteNonQueryAsync(cancellationToken);
        await using (var cap = connection.CreateCommand())
        {
            // Whether the node has reached its traffic cap; a change bumps the revision once, like eligibility.
            cap.Transaction = transaction;
            cap.CommandText = $"""
                UPDATE nodes SET traffic_suspended = {NodeOverTrafficLimitSql}
                WHERE id=(SELECT node_id FROM agents WHERE id=@agent)
                  AND traffic_suspended <> {NodeOverTrafficLimitSql};
                """;
            cap.Parameters.AddWithValue("@agent", agentId.ToString("D"));
            changed += await cap.ExecuteNonQueryAsync(cancellationToken);
        }
        if (changed > 0)
        {
            await using var revision = connection.CreateCommand();
            revision.Transaction = transaction;
            revision.CommandText = "UPDATE nodes SET desired_revision=desired_revision+1 WHERE id=(SELECT node_id FROM agents WHERE id=@agent);";
            revision.Parameters.AddWithValue("@agent", agentId.ToString("D"));
            await revision.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AgentCommandRecord>> GetActiveCommandsAsync(Guid agentId,
        CancellationToken cancellationToken)
    {
        var nowUtc = timeProvider.GetUtcNow();
        var commands = new List<AgentCommandRecord>();
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
                              SELECT id, agent_id, type, status, created_at_utc, started_at_utc, completed_at_utc, error_code, error_message, expires_at_utc, target_service_id, output
                              FROM agent_commands
                              WHERE agent_id = @agentId
                                AND type IN ('RunHealthCheck', 'CollectServiceLogs')
                                AND status IN ('Pending', 'Running')
                                AND (expires_at_utc IS NULL OR expires_at_utc > @nowUtc)
                              ORDER BY created_at_utc;
                              """;
        command.Parameters.AddWithValue("@agentId", agentId.ToString("D"));
        command.Parameters.AddWithValue("@nowUtc", SqliteValue.ToUtcText(nowUtc));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            commands.Add(ReadAgentCommand(reader));
        }

        return commands;
    }

    public async Task<IReadOnlyList<AgentCommandRecord>> GetActiveHealthCheckCommandsAsync(Guid agentId,
        CancellationToken cancellationToken)
    {
        var commands = await GetActiveCommandsAsync(agentId, cancellationToken);
        return [.. commands.Where(static command => command.Type == "RunHealthCheck")];
    }

    public async Task<IReadOnlyList<AgentCommandRecord>> GetServiceDiagnosticsAsync(Guid nodeId, Guid serviceId,
        CancellationToken cancellationToken)
    {
        var records = new List<AgentCommandRecord>();
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
                              SELECT c.id, c.agent_id, c.type, c.status, c.created_at_utc, c.started_at_utc,
                                     c.completed_at_utc, c.error_code, c.error_message, c.expires_at_utc,
                                     c.target_service_id, c.output
                              FROM agent_commands c
                              INNER JOIN service_instances s ON s.id = c.target_service_id
                              WHERE s.node_id = @node AND s.id = @service AND c.type = 'CollectServiceLogs'
                              ORDER BY c.created_at_utc DESC LIMIT 20;
                              """;
        command.Parameters.AddWithValue("@node", nodeId.ToString("D"));
        command.Parameters.AddWithValue("@service", serviceId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) records.Add(ReadAgentCommand(reader));
        return records;
    }

    public async Task<AgentCommandRecord?> GetAgentCommandAsync(Guid commandId, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
                              SELECT id, agent_id, type, status, created_at_utc, started_at_utc, completed_at_utc, error_code, error_message, expires_at_utc, target_service_id, output
                              FROM agent_commands WHERE id = @id;
                              """;
        command.Parameters.AddWithValue("@id", commandId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAgentCommand(reader) : null;
    }

    private static async Task<bool> RecordCommandResultAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid agentId,
        AgentCommandResult result,
        CancellationToken cancellationToken)
    {
        string? output = null;
        if (result.Output is not null)
        {
            // Output is only valid as the terminal success payload of this Agent's own CollectServiceLogs
            // command. Anything else is a contract violation and rejects the whole sync transaction rather
            // than being silently discarded.
            if (result.Status != AgentCommandStatus.Succeeded) return false;
            await using var ownership = connection.CreateCommand();
            ownership.Transaction = transaction;
            ownership.CommandText = "SELECT 1 FROM agent_commands WHERE id = @id AND agent_id = @agentId AND type = 'CollectServiceLogs';";
            ownership.Parameters.AddWithValue("@id", result.CommandId.ToString("D"));
            ownership.Parameters.AddWithValue("@agentId", agentId.ToString("D"));
            if (await ownership.ExecuteScalarAsync(cancellationToken) is null)
            {
                // A service deletion or retention cleanup may remove a command before its result arrives.
                // Discard only missing commands; existing commands still enforce Agent ownership and type.
                ownership.CommandText = "SELECT 1 FROM agent_commands WHERE id=@id;";
                return await ownership.ExecuteScalarAsync(cancellationToken) is null;
            }
            output = result.Output;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = result.Status == AgentCommandStatus.Running
            ? """
              UPDATE agent_commands
              SET status = 'Running',
                  started_at_utc = COALESCE(started_at_utc, @startedAtUtc)
              WHERE id = @id
                AND agent_id = @agentId
                AND status IN ('Pending', 'Running');
              """
            : """
              UPDATE agent_commands
              SET status = @status,
                  started_at_utc = COALESCE(started_at_utc, @startedAtUtc),
                  completed_at_utc = @completedAtUtc,
                  error_code = @errorCode,
                  error_message = @errorMessage,
                  output = @output
              WHERE id = @id
                AND agent_id = @agentId
                AND status NOT IN ('Succeeded', 'Failed');
              """;
        command.Parameters.AddWithValue("@id", result.CommandId.ToString("D"));
        command.Parameters.AddWithValue("@agentId", agentId.ToString("D"));
        command.Parameters.AddWithValue("@status", result.Status.ToString());
        command.Parameters.AddWithValue("@startedAtUtc", SqliteValue.ToUtcText(result.StartedAt));
        command.Parameters.AddWithValue("@completedAtUtc", SqliteValue.ToDbValue(result.CompletedAt));
        command.Parameters.AddWithValue("@errorCode", SqliteValue.ToDbValue(result.ErrorCode));
        command.Parameters.AddWithValue("@errorMessage", SqliteValue.ToDbValue(result.ErrorMessage));
        command.Parameters.AddWithValue("@output", SqliteValue.ToDbValue(output));
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (result.Status is AgentCommandStatus.Succeeded or AgentCommandStatus.Failed)
        {
            await using var prune = connection.CreateCommand();
            prune.Transaction = transaction;
            prune.CommandText = """
                                DELETE FROM agent_commands
                                WHERE type = 'CollectServiceLogs'
                                  AND target_service_id = (
                                    SELECT target_service_id FROM agent_commands WHERE id = @id)
                                  AND status IN ('Succeeded', 'Failed')
                                  AND id NOT IN (
                                    SELECT id FROM agent_commands
                                    WHERE type = 'CollectServiceLogs'
                                      AND target_service_id = (
                                        SELECT target_service_id FROM agent_commands WHERE id = @id)
                                      AND status IN ('Succeeded', 'Failed')
                                    ORDER BY created_at_utc DESC LIMIT 20);
                                """;
            prune.Parameters.AddWithValue("@id", result.CommandId.ToString("D"));
            await prune.ExecuteNonQueryAsync(cancellationToken);
        }
        return true;
    }

    private static async Task UpsertServiceRuntimeStateAsync(SqliteConnection connection, SqliteTransaction transaction,
        Guid agentId, ServiceRuntimeState state, CancellationToken cancellationToken)
    {
        if (state.ErrorCode == "backend_update_rolled_back" && state.BackendVersion is not null)
        {
            await using var rollback = connection.CreateCommand();
            rollback.Transaction = transaction;
            rollback.CommandText = """
                UPDATE service_instances SET backend_version=@version,updated_at_utc=@now
                WHERE id=@serviceId AND backend_version<>@version
                  AND node_id=(SELECT node_id FROM agents WHERE id=@agentId)
                RETURNING node_id;
                """;
            rollback.Parameters.AddWithValue("@version", state.BackendVersion);
            rollback.Parameters.AddWithValue("@now", SqliteValue.ToUtcText(state.ObservedAt));
            rollback.Parameters.AddWithValue("@serviceId", state.ServiceId.ToString("D"));
            rollback.Parameters.AddWithValue("@agentId", agentId.ToString("D"));
            var nodeId = await rollback.ExecuteScalarAsync(cancellationToken) as string;
            if (nodeId is not null)
            {
                await using var revision = connection.CreateCommand();
                revision.Transaction = transaction;
                revision.CommandText = "UPDATE nodes SET desired_revision=desired_revision+1 WHERE id=@nodeId;";
                revision.Parameters.AddWithValue("@nodeId", nodeId);
                await revision.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
                              INSERT INTO service_runtime_states (service_id, status, backend_version, applied_config_sha256, traffic_upload_bytes, traffic_download_bytes, traffic_observed_at_utc, observed_at_utc, error_code, error_message, exit_country_code, route_exit_countries_json)
                              SELECT @serviceId, @status, @backendVersion, @appliedConfigSha256, @trafficUploadBytes, @trafficDownloadBytes, @trafficObservedAtUtc, @observedAtUtc, @errorCode, @errorMessage, @exitCountryCode, @routeExitCountries
                              WHERE EXISTS (SELECT 1 FROM service_instances s INNER JOIN agents a ON a.node_id = s.node_id WHERE s.id = @serviceId AND a.id = @agentId)
                              ON CONFLICT(service_id) DO UPDATE SET status = excluded.status, backend_version = excluded.backend_version, applied_config_sha256 = excluded.applied_config_sha256, traffic_upload_bytes = excluded.traffic_upload_bytes, traffic_download_bytes = excluded.traffic_download_bytes, traffic_observed_at_utc = excluded.traffic_observed_at_utc, observed_at_utc = excluded.observed_at_utc, error_code = excluded.error_code, error_message = excluded.error_message, exit_country_code = excluded.exit_country_code, route_exit_countries_json = excluded.route_exit_countries_json;
                              """;
        command.Parameters.AddWithValue("@serviceId", state.ServiceId.ToString("D"));
        command.Parameters.AddWithValue("@agentId", agentId.ToString("D"));
        command.Parameters.AddWithValue("@status", (int)state.Status);
        command.Parameters.AddWithValue("@backendVersion", SqliteValue.ToDbValue(state.BackendVersion));
        command.Parameters.AddWithValue("@appliedConfigSha256", SqliteValue.ToDbValue(state.AppliedConfigSha256));
        command.Parameters.AddWithValue("@trafficUploadBytes",
            state.Traffic is null ? DBNull.Value : state.Traffic.UploadBytes);
        command.Parameters.AddWithValue("@trafficDownloadBytes",
            state.Traffic is null ? DBNull.Value : state.Traffic.DownloadBytes);
        command.Parameters.AddWithValue("@trafficObservedAtUtc",
            state.Traffic is null ? DBNull.Value : SqliteValue.ToUtcText(state.Traffic.ObservedAt));
        command.Parameters.AddWithValue("@observedAtUtc", SqliteValue.ToUtcText(state.ObservedAt));
        command.Parameters.AddWithValue("@errorCode", SqliteValue.ToDbValue(state.ErrorCode));
        command.Parameters.AddWithValue("@errorMessage", SqliteValue.ToDbValue(state.ErrorMessage));
        command.Parameters.AddWithValue("@exitCountryCode", SqliteValue.ToDbValue(state.ExitCountryCode));
        command.Parameters.AddWithValue("@routeExitCountries", state.RouteExitCountries is { Count: > 0 } routeCountries
            ? System.Text.Json.JsonSerializer.Serialize(routeCountries.ToArray(),
                HyPanelJsonSerializerContext.Default.RouteExitCountryArray)
            : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Usage batches observed longer ago than this are acknowledged without being counted. Their receipts may already
    /// be pruned (<see cref="UsageReceiptRetention"/>), so counting them could count a resend twice.
    /// </summary>
    internal static readonly TimeSpan StaleUsageAge = TimeSpan.FromDays(7);

    /// <summary>
    /// How long a batch receipt is kept to recognise resends. One day longer than <see cref="StaleUsageAge"/>, so a
    /// batch whose receipt is gone is always stale, even from an Agent whose clock runs a few minutes ahead.
    /// </summary>
    internal static readonly TimeSpan UsageReceiptRetention = TimeSpan.FromDays(8);

    private async Task<bool> RecordUsageBatchAsync(SqliteConnection connection, SqliteTransaction transaction,
        Guid agentId, UsageBatch batch, CancellationToken cancellationToken)
    {
        if (batch.ObservedAt < timeProvider.GetUtcNow() - StaleUsageAge) return true;
        // Deleted services/users may leave durable usage queued on an Agent. Acknowledge those records
        // without totals, while retaining ownership/binding validation for all remaining records.
        var currentRecords = new List<UserUsageDelta>();
        foreach (var record in batch.Records)
        {
            await using var valid = connection.CreateCommand();
            valid.Transaction = transaction;
            valid.CommandText = """
                                SELECT 1 FROM service_instances s
                                INNER JOIN agents a ON a.node_id = s.node_id
                                WHERE a.id = @agentId AND s.id = @serviceId
                                  AND (EXISTS (SELECT 1 FROM user_service_bindings b WHERE b.service_id=s.id AND b.user_id=@userId)
                                    OR EXISTS (SELECT 1 FROM user_service_credentials k WHERE k.service_id=s.id AND k.user_id=@userId));
                                """;
            valid.Parameters.AddWithValue("@agentId", agentId.ToString("D"));
            valid.Parameters.AddWithValue("@serviceId", record.ServiceId.ToString("D"));
            valid.Parameters.AddWithValue("@userId", record.UserId.ToString("D"));
            if (await valid.ExecuteScalarAsync(cancellationToken) is null)
            {
                valid.CommandText = "SELECT EXISTS(SELECT 1 FROM service_instances WHERE id=@serviceId) AND EXISTS(SELECT 1 FROM users WHERE id=@userId);";
                if (Convert.ToInt64(await valid.ExecuteScalarAsync(cancellationToken)) == 0) continue;
                return false;
            }
            currentRecords.Add(record);
        }

        await using var receipt = connection.CreateCommand();
        receipt.Transaction = transaction;
        receipt.CommandText =
            "INSERT INTO usage_batches (agent_id,batch_id,observed_at_utc,accepted_at_utc) VALUES (@agent,@batch,@observed,@accepted) ON CONFLICT(agent_id,batch_id) DO NOTHING;";
        receipt.Parameters.AddWithValue("@agent", agentId.ToString("D"));
        receipt.Parameters.AddWithValue("@batch", batch.BatchId.ToString("D"));
        receipt.Parameters.AddWithValue("@observed", SqliteValue.ToUtcText(batch.ObservedAt));
        receipt.Parameters.AddWithValue("@accepted", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
        if (await receipt.ExecuteNonQueryAsync(cancellationToken) == 0) return true;

        foreach (var record in currentRecords)
        {
            await using var total = connection.CreateCommand();
            total.Transaction = transaction;
            total.CommandText = """
                                INSERT INTO usage_totals (user_id,service_id,upload_bytes,download_bytes,updated_at_utc)
                                VALUES (@user,@service,@upload,@download,@now)
                                ON CONFLICT(user_id,service_id) DO UPDATE SET
                                    upload_bytes = usage_totals.upload_bytes + excluded.upload_bytes,
                                    download_bytes = usage_totals.download_bytes + excluded.download_bytes,
                                    updated_at_utc = excluded.updated_at_utc
                                WHERE usage_totals.upload_bytes <= @maximum - excluded.upload_bytes
                                  AND usage_totals.download_bytes <= @maximum - excluded.download_bytes;
                                """;
            total.Parameters.AddWithValue("@user", record.UserId.ToString("D"));
            total.Parameters.AddWithValue("@service", record.ServiceId.ToString("D"));
            total.Parameters.AddWithValue("@upload", record.UploadBytes);
            total.Parameters.AddWithValue("@download", record.DownloadBytes);
            total.Parameters.AddWithValue("@now", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            total.Parameters.AddWithValue("@maximum", long.MaxValue);
            if (await total.ExecuteNonQueryAsync(cancellationToken) != 1) return false;

            await using var node = connection.CreateCommand();
            node.Transaction = transaction;
            node.CommandText = """
                               UPDATE nodes SET
                                   traffic_upload_bytes = CASE WHEN traffic_upload_bytes > @maximum - @upload THEN @maximum
                                                               ELSE traffic_upload_bytes + @upload END,
                                   traffic_download_bytes = CASE WHEN traffic_download_bytes > @maximum - @download THEN @maximum
                                                                 ELSE traffic_download_bytes + @download END
                               WHERE id = (SELECT node_id FROM service_instances WHERE id = @service)
                                  -- A relay entry carries the same bytes, so its provider bills them too.
                                  OR lower(id) = (SELECT lower(json_extract(config_json,'$.relayNodeId'))
                                                  FROM service_instances WHERE id = @service);
                               """;
            node.Parameters.AddWithValue("@service", record.ServiceId.ToString("D"));
            node.Parameters.AddWithValue("@upload", record.UploadBytes);
            node.Parameters.AddWithValue("@download", record.DownloadBytes);
            node.Parameters.AddWithValue("@maximum", long.MaxValue);
            await node.ExecuteNonQueryAsync(cancellationToken);
        }

        return true;
    }

    private async Task<(ServiceInstanceRecord? Service, long Revision)> MutateServiceAsync(Guid nodeId,
        Func<SqliteConnection, SqliteTransaction, Task<bool>> operation, ServiceInstanceRecord service,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            if (!await operation(connection, transaction))
            {
                await transaction.RollbackAsync(cancellationToken);
                return (null, 0);
            }

            var revision = await IncrementRevisionAsync(connection, transaction, nodeId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return (service, revision);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// When a service moves to another engine of the same protocol, its users' credentials stay the same (clients keep
    /// working) but are encrypted under the backend type, so they are re-encrypted for the new one.
    /// </summary>
    private async Task ReencryptCredentialsAsync(SqliteConnection connection, SqliteTransaction transaction,
        ServiceInstanceRecord service, CancellationToken cancellationToken)
    {
        var rows = new List<(string UserId, string BackendType, ProtectedCredential Value)>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                                 SELECT user_id, backend_type, nonce, ciphertext, tag FROM user_service_credentials
                                 WHERE service_id = @id AND backend_type <> @backendType;
                                 """;
            select.Parameters.AddWithValue("@id", service.Id.ToString("D"));
            select.Parameters.AddWithValue("@backendType", service.BackendType);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((reader.GetString(0), reader.GetString(1),
                    new ProtectedCredential((byte[])reader[2], (byte[])reader[3], (byte[])reader[4])));
        }

        foreach (var (userId, backendType, value) in rows)
        {
            var user = SqliteValue.ToGuid(userId);
            var plain = credentialProtector.Unprotect(user, service.Id, backendType, value);
            var protectedValue = credentialProtector.Protect(user, service.Id, service.BackendType, plain);
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                                 UPDATE user_service_credentials
                                 SET backend_type = @backendType, nonce = @nonce, ciphertext = @ciphertext, tag = @tag
                                 WHERE user_id = @user AND service_id = @id;
                                 """;
            update.Parameters.AddWithValue("@backendType", service.BackendType);
            update.Parameters.AddWithValue("@nonce", protectedValue.Nonce);
            update.Parameters.AddWithValue("@ciphertext", protectedValue.Ciphertext);
            update.Parameters.AddWithValue("@tag", protectedValue.Tag);
            update.Parameters.AddWithValue("@user", userId);
            update.Parameters.AddWithValue("@id", service.Id.ToString("D"));
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static void AddServiceParameters(SqliteCommand command, ServiceInstanceRecord service)
    {
        command.Parameters.AddWithValue("@id", service.Id.ToString("D"));
        command.Parameters.AddWithValue("@nodeId", service.NodeId.ToString("D"));
        command.Parameters.AddWithValue("@name", service.Name);
        command.Parameters.AddWithValue("@backendType", service.BackendType);
        command.Parameters.AddWithValue("@backendVersion", service.BackendVersion);
        command.Parameters.AddWithValue("@enabled", service.Enabled ? 1 : 0);
        command.Parameters.AddWithValue("@configSchemaVersion", service.ConfigSchemaVersion);
        command.Parameters.AddWithValue("@configJson", service.ConfigJson);
        command.Parameters.AddWithValue("@createdAtUtc", SqliteValue.ToUtcText(service.CreatedAtUtc));
        command.Parameters.AddWithValue("@updatedAtUtc", SqliteValue.ToUtcText(service.UpdatedAtUtc));
    }

    private static async Task<long> IncrementRevisionAsync(SqliteConnection connection, SqliteTransaction transaction,
        Guid nodeId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "UPDATE nodes SET desired_revision = desired_revision + 1 WHERE id = @nodeId RETURNING desired_revision;";
        command.Parameters.AddWithValue("@nodeId", nodeId.ToString("D"));
        return (long)(await command.ExecuteScalarAsync(cancellationToken) ??
                      throw new InvalidOperationException("Node does not exist."));
    }

    private static async Task<Guid?> GetEligibleTokenNodeIdAsync(SqliteConnection connection,
        SqliteTransaction transaction, byte[] tokenHash, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
                              SELECT node_id
                              FROM enrollment_tokens
                              WHERE token_hash = @tokenHash
                                AND consumed_at_utc IS NULL
                                AND expires_at_utc > @nowUtc;
                              """;
        command.Parameters.Add("@tokenHash", SqliteType.Blob).Value = tokenHash;
        command.Parameters.AddWithValue("@nowUtc", SqliteValue.ToUtcText(nowUtc));
        return await command.ExecuteScalarAsync(cancellationToken) is string nodeId ? SqliteValue.ToGuid(nodeId) : null;
    }

    private static async Task<bool> TryConsumeTokenAsync(SqliteConnection connection, SqliteTransaction transaction,
        byte[] tokenHash, Guid agentId, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
                              UPDATE enrollment_tokens
                              SET consumed_at_utc = @consumedAtUtc,
                                  consumed_by_agent_id = @agentId
                              WHERE token_hash = @tokenHash
                                AND consumed_at_utc IS NULL
                                AND expires_at_utc > @nowUtc;
                              """;
        command.Parameters.AddWithValue("@consumedAtUtc", SqliteValue.ToUtcText(nowUtc));
        command.Parameters.AddWithValue("@agentId", agentId.ToString("D"));
        command.Parameters.Add("@tokenHash", SqliteType.Blob).Value = tokenHash;
        command.Parameters.AddWithValue("@nowUtc", SqliteValue.ToUtcText(nowUtc));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static NodeRecord ReadNode(SqliteDataReader reader) => new(
        SqliteValue.ToGuid(reader.GetString(0)), reader.GetString(1), reader.GetInt64(2),
        SqliteValue.ToDateTimeOffset(reader.GetString(3)));

    private static EnrollmentTokenRecord ReadEnrollmentToken(SqliteDataReader reader) => new(
        SqliteValue.ToGuid(reader.GetString(0)), SqliteValue.ToGuid(reader.GetString(1)),
        SqliteValue.ToDateTimeOffset(reader.GetString(2)), SqliteValue.ToDateTimeOffset(reader.GetString(3)),
        reader.IsDBNull(4) ? null : SqliteValue.ToDateTimeOffset(reader.GetString(4)),
        reader.IsDBNull(5) ? null : SqliteValue.ToGuid(reader.GetString(5)));

    private static AgentRecord ReadAgent(SqliteDataReader reader) => new(
        SqliteValue.ToGuid(reader.GetString(0)), SqliteValue.ToGuid(reader.GetString(1)),
        SqliteValue.ToDateTimeOffset(reader.GetString(2)),
        reader.IsDBNull(3) ? null : SqliteValue.ToDateTimeOffset(reader.GetString(3)),
        reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.GetInt64(6), reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8));

    private static AgentCommandRecord ReadAgentCommand(SqliteDataReader reader) => new(
        SqliteValue.ToGuid(reader.GetString(0)), SqliteValue.ToGuid(reader.GetString(1)), reader.GetString(2),
        reader.GetString(3),
        SqliteValue.ToDateTimeOffset(reader.GetString(4)),
        reader.IsDBNull(5) ? null : SqliteValue.ToDateTimeOffset(reader.GetString(5)),
        reader.IsDBNull(6) ? null : SqliteValue.ToDateTimeOffset(reader.GetString(6)),
        reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.IsDBNull(9) ? null : SqliteValue.ToDateTimeOffset(reader.GetString(9)),
        reader.IsDBNull(10) ? null : SqliteValue.ToGuid(reader.GetString(10)),
        reader.IsDBNull(11) ? null : reader.GetString(11));
}
