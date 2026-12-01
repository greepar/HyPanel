using Microsoft.Data.Sqlite;

namespace HyPanel.Server.Persistence;

internal sealed class SqliteMigrationRunner(SqliteConnectionFactory connectionFactory, TimeProvider timeProvider)
{
    public const long CurrentSchemaVersion = 40;
    private const long InitialSchemaVersion = 1;
    private const long CommandExpirySchemaVersion = 2;
    private const long ServiceInstancesSchemaVersion = 3;
    private const long UsersAndUsageSchemaVersion = 4;
    private const long ServicePublicEndpointsSchemaVersion = 5;
    private const long ServiceTemplatesSchemaVersion = 6;
    private const long ServiceDiagnosticsSchemaVersion = 7;
    private const long AgentUpdateSchemaVersion = 8;
    private const long UserServiceCredentialsSchemaVersion = 9;
    private const long BackendUpdateSchemaVersion = 10;
    private const long GlobalSettingsSchemaVersion = 11;
    private const long CertificatesSchemaVersion = 12;
    private const long AgentPublicIpv4SchemaVersion = 13;
    private const long RevokedAgentsSchemaVersion = 14;
    private const long RecoverableSubscriptionTokenSchemaVersion = 15;
    private const long CertificateSourcesSchemaVersion = 16;
    private const long UserGroupsSchemaVersion = 17;
    private const long SubscriptionTemplateSchemaVersion = 18;
    private const long CertificateSourceStatusSchemaVersion = 19;
    private const long StableControlPortSchemaVersion = 20;
    private const long PasskeysSchemaVersion = 21;
    private const long CountryAndTrafficResetSchemaVersion = 22;
    private const long PanelUrlSchemaVersion = 23;
    public const string DefaultGroupId = "00000000-0000-0000-0000-000000000001";

    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        await ExecuteAsync(connection, transaction, """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                version INTEGER NOT NULL PRIMARY KEY,
                applied_at_utc TEXT NOT NULL
            );
            """, cancellationToken);

        if (!await IsAppliedAsync(connection, transaction, InitialSchemaVersion, cancellationToken))
        {
            await ExecuteAsync(connection, transaction, """
                CREATE TABLE nodes (
                    id TEXT NOT NULL PRIMARY KEY,
                    display_name TEXT NOT NULL,
                    desired_revision INTEGER NOT NULL CHECK (desired_revision >= 0),
                    created_at_utc TEXT NOT NULL
                );

                CREATE TABLE agents (
                    id TEXT NOT NULL PRIMARY KEY,
                    node_id TEXT NOT NULL UNIQUE,
                    secret_hash BLOB NOT NULL,
                    enrolled_at_utc TEXT NOT NULL,
                    last_seen_at_utc TEXT NULL,
                    reported_version TEXT NULL,
                    reported_platform TEXT NULL,
                    applied_revision INTEGER NOT NULL CHECK (applied_revision >= 0),
                    latest_metric_snapshot_json TEXT NULL,
                    FOREIGN KEY (node_id) REFERENCES nodes (id) ON DELETE RESTRICT
                );

                CREATE TABLE enrollment_tokens (
                    id TEXT NOT NULL PRIMARY KEY,
                    token_hash BLOB NOT NULL UNIQUE,
                    node_id TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    expires_at_utc TEXT NOT NULL,
                    consumed_at_utc TEXT NULL,
                    consumed_by_agent_id TEXT NULL,
                    FOREIGN KEY (node_id) REFERENCES nodes (id) ON DELETE RESTRICT,
                    FOREIGN KEY (consumed_by_agent_id) REFERENCES agents (id) ON DELETE RESTRICT
                );

                CREATE TABLE agent_commands (
                    id TEXT NOT NULL PRIMARY KEY,
                    agent_id TEXT NOT NULL,
                    type TEXT NOT NULL,
                    status TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    started_at_utc TEXT NULL,
                    completed_at_utc TEXT NULL,
                    error_code TEXT NULL,
                    error_message TEXT NULL,
                    FOREIGN KEY (agent_id) REFERENCES agents (id) ON DELETE RESTRICT
                );

                CREATE INDEX ix_agent_commands_agent_status_created
                    ON agent_commands (agent_id, status, created_at_utc);
                CREATE INDEX ix_enrollment_tokens_node_id ON enrollment_tokens (node_id);
                """, cancellationToken);

            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES (@version, @appliedAtUtc);";
            insertMigration.Parameters.AddWithValue("@version", InitialSchemaVersion);
            insertMigration.Parameters.AddWithValue("@appliedAtUtc", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, CommandExpirySchemaVersion, cancellationToken))
        {
            await ExecuteAsync(connection, transaction, "ALTER TABLE agent_commands ADD COLUMN expires_at_utc TEXT NULL;", cancellationToken);
            await ExecuteAsync(connection, transaction, "CREATE INDEX ix_agent_commands_agent_type_status_expiry ON agent_commands (agent_id, type, status, expires_at_utc);", cancellationToken);

            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES (@version, @appliedAtUtc);";
            insertMigration.Parameters.AddWithValue("@version", CommandExpirySchemaVersion);
            insertMigration.Parameters.AddWithValue("@appliedAtUtc", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, ServiceInstancesSchemaVersion, cancellationToken))
        {
            await ExecuteAsync(connection, transaction, """
                CREATE TABLE service_instances (
                    id TEXT NOT NULL PRIMARY KEY,
                    node_id TEXT NOT NULL,
                    name TEXT NOT NULL,
                    backend_type TEXT NOT NULL,
                    backend_version TEXT NOT NULL,
                    enabled INTEGER NOT NULL CHECK (enabled IN (0, 1)),
                    config_schema_version INTEGER NOT NULL CHECK (config_schema_version >= 0),
                    config_json TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL,
                    UNIQUE (node_id, name),
                    FOREIGN KEY (node_id) REFERENCES nodes (id) ON DELETE RESTRICT
                );

                CREATE TABLE service_runtime_states (
                    service_id TEXT NOT NULL PRIMARY KEY,
                    status INTEGER NOT NULL,
                    backend_version TEXT NULL,
                    applied_config_sha256 TEXT NULL,
                    traffic_upload_bytes INTEGER NULL,
                    traffic_download_bytes INTEGER NULL,
                    traffic_observed_at_utc TEXT NULL,
                    observed_at_utc TEXT NOT NULL,
                    error_code TEXT NULL,
                    error_message TEXT NULL,
                    FOREIGN KEY (service_id) REFERENCES service_instances (id) ON DELETE RESTRICT
                );

                CREATE INDEX ix_service_instances_node_id ON service_instances (node_id);
                """, cancellationToken);

            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES (@version, @appliedAtUtc);";
            insertMigration.Parameters.AddWithValue("@version", ServiceInstancesSchemaVersion);
            insertMigration.Parameters.AddWithValue("@appliedAtUtc", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, UsersAndUsageSchemaVersion, cancellationToken))
        {
            await ExecuteAsync(connection, transaction, """
                CREATE TABLE users (
                    id TEXT NOT NULL PRIMARY KEY, username TEXT NOT NULL,
                    normalized_username TEXT NOT NULL UNIQUE COLLATE BINARY,
                    password_hash TEXT NOT NULL, role TEXT NOT NULL CHECK (role IN ('Admin', 'User')),
                    enabled INTEGER NOT NULL CHECK (enabled IN (0, 1)),
                    traffic_limit_bytes INTEGER NULL CHECK (traffic_limit_bytes >= 0),
                    expires_at_utc TEXT NULL, subscription_token_hash BLOB NOT NULL UNIQUE,
                    created_at_utc TEXT NOT NULL, updated_at_utc TEXT NOT NULL
                );
                CREATE TABLE user_sessions (
                    id TEXT NOT NULL PRIMARY KEY, user_id TEXT NOT NULL, token_hash BLOB NOT NULL UNIQUE,
                    created_at_utc TEXT NOT NULL, expires_at_utc TEXT NOT NULL, revoked_at_utc TEXT NULL,
                    FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE RESTRICT
                );
                CREATE INDEX ix_user_sessions_user_expiry ON user_sessions (user_id, expires_at_utc);
                CREATE TABLE user_service_bindings (
                    user_id TEXT NOT NULL, service_id TEXT NOT NULL, created_at_utc TEXT NOT NULL,
                    PRIMARY KEY (user_id, service_id),
                    FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE RESTRICT,
                    FOREIGN KEY (service_id) REFERENCES service_instances (id) ON DELETE RESTRICT
                );
                CREATE INDEX ix_user_service_bindings_service ON user_service_bindings (service_id);
                CREATE TABLE usage_batches (
                    agent_id TEXT NOT NULL, batch_id TEXT NOT NULL, observed_at_utc TEXT NOT NULL, accepted_at_utc TEXT NOT NULL,
                    PRIMARY KEY (agent_id, batch_id),
                    FOREIGN KEY (agent_id) REFERENCES agents (id) ON DELETE RESTRICT
                );
                CREATE TABLE usage_totals (
                    user_id TEXT NOT NULL, service_id TEXT NOT NULL,
                    upload_bytes INTEGER NOT NULL CHECK (upload_bytes >= 0), download_bytes INTEGER NOT NULL CHECK (download_bytes >= 0), updated_at_utc TEXT NOT NULL,
                    PRIMARY KEY (user_id, service_id),
                    FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE RESTRICT,
                    FOREIGN KEY (service_id) REFERENCES service_instances (id) ON DELETE RESTRICT
                );
                """, cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES (@version, @appliedAtUtc);";
            insertMigration.Parameters.AddWithValue("@version", UsersAndUsageSchemaVersion);
            insertMigration.Parameters.AddWithValue("@appliedAtUtc", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, ServicePublicEndpointsSchemaVersion, cancellationToken))
        {
            await ExecuteAsync(connection, transaction, """
                CREATE TABLE service_public_endpoints (
                    service_id TEXT NOT NULL PRIMARY KEY,
                    host TEXT NOT NULL,
                    port INTEGER NOT NULL CHECK (port BETWEEN 1 AND 65535),
                    tls_server_name TEXT NULL,
                    updated_at_utc TEXT NOT NULL,
                    FOREIGN KEY (service_id) REFERENCES service_instances (id) ON DELETE RESTRICT
                );
                """, cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES (@version, @appliedAtUtc);";
            insertMigration.Parameters.AddWithValue("@version", ServicePublicEndpointsSchemaVersion);
            insertMigration.Parameters.AddWithValue("@appliedAtUtc", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, ServiceTemplatesSchemaVersion, cancellationToken))
        {
            await ExecuteAsync(connection, transaction, """
                CREATE TABLE service_templates (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    normalized_name TEXT NOT NULL UNIQUE COLLATE BINARY,
                    backend_type TEXT NOT NULL CHECK (backend_type IN ('hysteria2', 'xray', 'mihomo', 'sing-box')),
                    backend_version TEXT NOT NULL,
                    config_schema_version INTEGER NOT NULL CHECK (config_schema_version > 0),
                    config_json TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );
                """, cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES (@version, @appliedAtUtc);";
            insertMigration.Parameters.AddWithValue("@version", ServiceTemplatesSchemaVersion);
            insertMigration.Parameters.AddWithValue("@appliedAtUtc", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, ServiceDiagnosticsSchemaVersion, cancellationToken))
        {
            await ExecuteAsync(connection, transaction, "ALTER TABLE agent_commands ADD COLUMN target_service_id TEXT NULL REFERENCES service_instances(id) ON DELETE RESTRICT;", cancellationToken);
            await ExecuteAsync(connection, transaction, "ALTER TABLE agent_commands ADD COLUMN output TEXT NULL;", cancellationToken);
            await ExecuteAsync(connection, transaction, "CREATE INDEX ix_agent_commands_service_type_created ON agent_commands (target_service_id, type, created_at_utc);", cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES (@version, @appliedAtUtc);";
            insertMigration.Parameters.AddWithValue("@version", ServiceDiagnosticsSchemaVersion);
            insertMigration.Parameters.AddWithValue("@appliedAtUtc", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, AgentUpdateSchemaVersion, cancellationToken))
        {
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE nodes ADD COLUMN agent_update_policy TEXT NOT NULL DEFAULT 'Manual' CHECK (agent_update_policy IN ('Manual', 'Auto'));
                ALTER TABLE nodes ADD COLUMN desired_agent_version TEXT NULL;
                ALTER TABLE nodes ADD COLUMN agent_update_id TEXT NULL;
                ALTER TABLE agents ADD COLUMN update_status TEXT NULL;
                ALTER TABLE agents ADD COLUMN update_target_version TEXT NULL;
                ALTER TABLE agents ADD COLUMN update_started_at_utc TEXT NULL;
                ALTER TABLE agents ADD COLUMN update_error TEXT NULL;
                """, cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES (@version, @appliedAtUtc);";
            insertMigration.Parameters.AddWithValue("@version", AgentUpdateSchemaVersion);
            insertMigration.Parameters.AddWithValue("@appliedAtUtc", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, UserServiceCredentialsSchemaVersion, cancellationToken))
        {
            await ExecuteAsync(connection, transaction, """
                CREATE TABLE user_service_credentials (
                    user_id TEXT NOT NULL,
                    service_id TEXT NOT NULL,
                    backend_type TEXT NOT NULL,
                    nonce BLOB NOT NULL CHECK (length(nonce) = 12),
                    ciphertext BLOB NOT NULL,
                    tag BLOB NOT NULL CHECK (length(tag) = 16),
                    status TEXT NOT NULL CHECK (status IN ('Active', 'Revoked')),
                    desired_eligible INTEGER NOT NULL CHECK (desired_eligible IN (0, 1)),
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL,
                    PRIMARY KEY (user_id, service_id),
                    FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE RESTRICT,
                    FOREIGN KEY (service_id) REFERENCES service_instances (id) ON DELETE RESTRICT
                );
                CREATE INDEX ix_user_service_credentials_service ON user_service_credentials (service_id, status);
                """, cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES (@version, @appliedAtUtc);";
            insertMigration.Parameters.AddWithValue("@version", UserServiceCredentialsSchemaVersion);
            insertMigration.Parameters.AddWithValue("@appliedAtUtc", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, BackendUpdateSchemaVersion, cancellationToken))
        {
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE service_instances ADD COLUMN backend_update_policy TEXT NOT NULL DEFAULT 'Manual'
                    CHECK (backend_update_policy IN ('Manual', 'Auto'));
                """, cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES (@version, @appliedAtUtc);";
            insertMigration.Parameters.AddWithValue("@version", BackendUpdateSchemaVersion);
            insertMigration.Parameters.AddWithValue("@appliedAtUtc", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, GlobalSettingsSchemaVersion, cancellationToken))
        {
            await ExecuteAsync(connection, transaction, """
                CREATE TABLE global_settings (
                    singleton INTEGER NOT NULL PRIMARY KEY CHECK (singleton = 1),
                    agent_update_default_policy TEXT NOT NULL CHECK (agent_update_default_policy IN ('Manual','Auto')),
                    backend_update_default_policy TEXT NOT NULL CHECK (backend_update_default_policy IN ('Manual','Auto')),
                    github_mirror_base_url TEXT NULL,
                    updated_at_utc TEXT NOT NULL
                );
                INSERT INTO global_settings (singleton,agent_update_default_policy,backend_update_default_policy,github_mirror_base_url,updated_at_utc)
                VALUES (1,'Manual','Manual',NULL,@now);
                """.Replace("@now", "'" + SqliteValue.ToUtcText(timeProvider.GetUtcNow()) + "'", StringComparison.Ordinal), cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText = "INSERT INTO schema_migrations (version, applied_at_utc) VALUES (@version, @appliedAtUtc);";
            insertMigration.Parameters.AddWithValue("@version", GlobalSettingsSchemaVersion);
            insertMigration.Parameters.AddWithValue("@appliedAtUtc", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, CertificatesSchemaVersion, cancellationToken))
        {
            await ExecuteAsync(connection, transaction, """
                CREATE TABLE certificates (
                    id TEXT NOT NULL PRIMARY KEY,
                    name TEXT NOT NULL,
                    normalized_name TEXT NOT NULL UNIQUE COLLATE BINARY,
                    certificate_pem TEXT NOT NULL,
                    key_nonce BLOB NOT NULL CHECK (length(key_nonce)=12),
                    key_ciphertext BLOB NOT NULL,
                    key_tag BLOB NOT NULL CHECK (length(key_tag)=16),
                    created_at_utc TEXT NOT NULL,
                    not_before_utc TEXT NOT NULL,
                    expires_at_utc TEXT NOT NULL,
                    fingerprint TEXT NOT NULL UNIQUE,
                    subject TEXT NOT NULL,
                    san TEXT NOT NULL
                );
                """, cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText = "INSERT INTO schema_migrations (version,applied_at_utc) VALUES (@version,@at);";
            insertMigration.Parameters.AddWithValue("@version", CertificatesSchemaVersion);
            insertMigration.Parameters.AddWithValue("@at", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, AgentPublicIpv4SchemaVersion, cancellationToken))
        {
            await ExecuteAsync(connection, transaction,
                "ALTER TABLE agents ADD COLUMN public_ipv4 TEXT NULL;", cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText =
                "INSERT INTO schema_migrations (version,applied_at_utc) VALUES (@version,@at);";
            insertMigration.Parameters.AddWithValue("@version", AgentPublicIpv4SchemaVersion);
            insertMigration.Parameters.AddWithValue("@at", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, RevokedAgentsSchemaVersion, cancellationToken))
        {
            // Deleted Nodes leave a tombstone so their Agent can be told to stand down (HTTP 410)
            // instead of retrying forever with credentials that no longer exist.
            await ExecuteAsync(connection, transaction, """
                CREATE TABLE revoked_agents (
                    agent_id TEXT NOT NULL PRIMARY KEY,
                    secret_hash BLOB NOT NULL,
                    revoked_at_utc TEXT NOT NULL
                );
                """, cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText =
                "INSERT INTO schema_migrations (version,applied_at_utc) VALUES (@version,@at);";
            insertMigration.Parameters.AddWithValue("@version", RevokedAgentsSchemaVersion);
            insertMigration.Parameters.AddWithValue("@at", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, RecoverableSubscriptionTokenSchemaVersion, cancellationToken))
        {
            // The subscription token is also kept encrypted with the master key so its link can be shown again
            // without rotating it. Tokens issued before this migration exist only as a hash until next rotation.
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE users ADD COLUMN subscription_token_nonce BLOB NULL;
                ALTER TABLE users ADD COLUMN subscription_token_ciphertext BLOB NULL;
                ALTER TABLE users ADD COLUMN subscription_token_tag BLOB NULL;
                """, cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText =
                "INSERT INTO schema_migrations (version,applied_at_utc) VALUES (@version,@at);";
            insertMigration.Parameters.AddWithValue("@version", RecoverableSubscriptionTokenSchemaVersion);
            insertMigration.Parameters.AddWithValue("@at", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, CertificateSourcesSchemaVersion, cancellationToken))
        {
            // Certificates can now be uploaded PEM, a path on the node, or ACME-issued by the backend.
            // SQLite cannot relax NOT NULL in place, so the table is rebuilt with the upload columns optional.
            await ExecuteAsync(connection, transaction, """
                CREATE TABLE certificates_v16 (
                    id TEXT NOT NULL PRIMARY KEY,
                    name TEXT NOT NULL,
                    normalized_name TEXT NOT NULL UNIQUE COLLATE BINARY,
                    kind TEXT NOT NULL DEFAULT 'Upload' CHECK (kind IN ('Upload','Path','Acme')),
                    certificate_pem TEXT NULL,
                    key_nonce BLOB NULL CHECK (key_nonce IS NULL OR length(key_nonce)=12),
                    key_ciphertext BLOB NULL,
                    key_tag BLOB NULL CHECK (key_tag IS NULL OR length(key_tag)=16),
                    created_at_utc TEXT NOT NULL,
                    not_before_utc TEXT NULL,
                    expires_at_utc TEXT NULL,
                    fingerprint TEXT NULL UNIQUE,
                    subject TEXT NULL,
                    san TEXT NOT NULL DEFAULT '',
                    certificate_path TEXT NULL,
                    private_key_path TEXT NULL,
                    acme_email TEXT NULL,
                    acme_challenge TEXT NULL CHECK (acme_challenge IS NULL OR acme_challenge IN ('http','tls','cloudflare')),
                    acme_token_nonce BLOB NULL,
                    acme_token_ciphertext BLOB NULL,
                    acme_token_tag BLOB NULL
                );
                INSERT INTO certificates_v16 (id,name,normalized_name,kind,certificate_pem,key_nonce,key_ciphertext,key_tag,
                    created_at_utc,not_before_utc,expires_at_utc,fingerprint,subject,san)
                SELECT id,name,normalized_name,'Upload',certificate_pem,key_nonce,key_ciphertext,key_tag,
                    created_at_utc,not_before_utc,expires_at_utc,fingerprint,subject,san FROM certificates;
                DROP TABLE certificates;
                ALTER TABLE certificates_v16 RENAME TO certificates;
                """, cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText =
                "INSERT INTO schema_migrations (version,applied_at_utc) VALUES (@version,@at);";
            insertMigration.Parameters.AddWithValue("@version", CertificateSourcesSchemaVersion);
            insertMigration.Parameters.AddWithValue("@at", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, UserGroupsSchemaVersion, cancellationToken))
        {
            // Access is granted per group: a user's service bindings mirror their group's service list.
            // The default group starts with every multi-user service and receives new services automatically.
            await ExecuteAsync(connection, transaction, $"""
                CREATE TABLE user_groups (
                    id TEXT NOT NULL PRIMARY KEY,
                    name TEXT NOT NULL,
                    normalized_name TEXT NOT NULL UNIQUE,
                    is_default INTEGER NOT NULL DEFAULT 0 CHECK (is_default IN (0,1)),
                    auto_include_new_services INTEGER NOT NULL DEFAULT 0 CHECK (auto_include_new_services IN (0,1)),
                    created_at_utc TEXT NOT NULL
                );
                CREATE TABLE user_group_services (
                    group_id TEXT NOT NULL,
                    service_id TEXT NOT NULL,
                    PRIMARY KEY (group_id, service_id),
                    FOREIGN KEY (group_id) REFERENCES user_groups (id) ON DELETE RESTRICT,
                    FOREIGN KEY (service_id) REFERENCES service_instances (id) ON DELETE RESTRICT
                );
                CREATE INDEX ix_user_group_services_service ON user_group_services (service_id);
                ALTER TABLE users ADD COLUMN group_id TEXT NULL;
                INSERT INTO user_groups (id,name,normalized_name,is_default,auto_include_new_services,created_at_utc)
                VALUES ('{DefaultGroupId}','默认组','默认组',1,1,'{SqliteValue.ToUtcText(timeProvider.GetUtcNow())}');
                INSERT INTO user_group_services (group_id,service_id)
                SELECT '{DefaultGroupId}',id FROM service_instances WHERE backend_type IN ('xray','hysteria2');
                UPDATE users SET group_id='{DefaultGroupId}';
                """, cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText =
                "INSERT INTO schema_migrations (version,applied_at_utc) VALUES (@version,@at);";
            insertMigration.Parameters.AddWithValue("@version", UserGroupsSchemaVersion);
            insertMigration.Parameters.AddWithValue("@at", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, SubscriptionTemplateSchemaVersion, cancellationToken))
        {
            // NULL means "use the built-in default Mihomo template".
            await ExecuteAsync(connection, transaction,
                "ALTER TABLE global_settings ADD COLUMN mihomo_template TEXT NULL;", cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText =
                "INSERT INTO schema_migrations (version,applied_at_utc) VALUES (@version,@at);";
            insertMigration.Parameters.AddWithValue("@version", SubscriptionTemplateSchemaVersion);
            insertMigration.Parameters.AddWithValue("@at", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, CertificateSourceStatusSchemaVersion, cancellationToken))
        {
            // Path certificates are files on the Panel host that the Server re-reads periodically.
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE certificates ADD COLUMN source_checked_at_utc TEXT NULL;
                ALTER TABLE certificates ADD COLUMN source_error TEXT NULL;
                """, cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText =
                "INSERT INTO schema_migrations (version,applied_at_utc) VALUES (@version,@at);";
            insertMigration.Parameters.AddWithValue("@version", CertificateSourceStatusSchemaVersion);
            insertMigration.Parameters.AddWithValue("@at", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, StableControlPortSchemaVersion, cancellationToken))
        {
            // Loopback stats ports are assigned once per service and then kept, so adding or removing a service
            // never shifts the ports of the others (which made them collide with still-running processes).
            await ExecuteAsync(connection, transaction,
                "ALTER TABLE service_instances ADD COLUMN control_port INTEGER NULL;", cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText =
                "INSERT INTO schema_migrations (version,applied_at_utc) VALUES (@version,@at);";
            insertMigration.Parameters.AddWithValue("@version", StableControlPortSchemaVersion);
            insertMigration.Parameters.AddWithValue("@at", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, PasskeysSchemaVersion, cancellationToken))
        {
            // WebAuthn passkeys: id is the base64url credential id, public_key the SubjectPublicKeyInfo DER.
            await ExecuteAsync(connection, transaction, """
                CREATE TABLE user_passkeys (
                    id TEXT NOT NULL PRIMARY KEY, user_id TEXT NOT NULL, name TEXT NOT NULL,
                    public_key BLOB NOT NULL, algorithm INTEGER NOT NULL, sign_count INTEGER NOT NULL,
                    created_at_utc TEXT NOT NULL, last_used_at_utc TEXT NULL,
                    FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE RESTRICT
                );
                CREATE INDEX ix_user_passkeys_user ON user_passkeys (user_id);
                """, cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText =
                "INSERT INTO schema_migrations (version,applied_at_utc) VALUES (@version,@at);";
            insertMigration.Parameters.AddWithValue("@version", PasskeysSchemaVersion);
            insertMigration.Parameters.AddWithValue("@at", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, CountryAndTrafficResetSchemaVersion, cancellationToken))
        {
            // Node country (reported by the Agent, shown as a flag) and per-user monthly traffic reset:
            // traffic_reset_day is the day of month (1-28) usage restarts; traffic_reset_at_utc the last reset.
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE agents ADD COLUMN country_code TEXT NULL;
                ALTER TABLE users ADD COLUMN traffic_reset_day INTEGER NULL CHECK (traffic_reset_day BETWEEN 1 AND 28);
                ALTER TABLE users ADD COLUMN traffic_reset_at_utc TEXT NULL;
                """, cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText =
                "INSERT INTO schema_migrations (version,applied_at_utc) VALUES (@version,@at);";
            insertMigration.Parameters.AddWithValue("@version", CountryAndTrafficResetSchemaVersion);
            insertMigration.Parameters.AddWithValue("@at", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, PanelUrlSchemaVersion, cancellationToken))
        {
            // Public panel address used for install commands and subscription links, and pushed to Agents.
            await ExecuteAsync(connection, transaction,
                "ALTER TABLE global_settings ADD COLUMN panel_url TEXT NULL;", cancellationToken);
            await using var insertMigration = connection.CreateCommand();
            insertMigration.Transaction = transaction;
            insertMigration.CommandText =
                "INSERT INTO schema_migrations (version,applied_at_utc) VALUES (@version,@at);";
            insertMigration.Parameters.AddWithValue("@version", PanelUrlSchemaVersion);
            insertMigration.Parameters.AddWithValue("@at", SqliteValue.ToUtcText(timeProvider.GetUtcNow()));
            await insertMigration.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 24, cancellationToken))
        {
            await ExecuteAsync(connection, transaction, """
                CREATE TABLE node_egress (
                    node_id TEXT PRIMARY KEY REFERENCES nodes(id) ON DELETE CASCADE,
                    enabled INTEGER NOT NULL DEFAULT 0,
                    ready INTEGER NOT NULL DEFAULT 0,
                    transport TEXT NOT NULL DEFAULT 'gre',
                    supported_transports_json TEXT NULL,
                    error TEXT NULL,
                    observed_at_utc TEXT NULL);
                CREATE TABLE service_egress (
                    slot INTEGER PRIMARY KEY CHECK (slot BETWEEN 1 AND 16000),
                    service_id TEXT NOT NULL UNIQUE REFERENCES service_instances(id) ON DELETE CASCADE,
                    exit_node_id TEXT NOT NULL REFERENCES nodes(id));
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (24, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 25, cancellationToken))
        {
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE node_egress ADD COLUMN udp_port INTEGER NOT NULL DEFAULT 0;
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (25, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 26, cancellationToken))
        {
            // Exit forwarding was removed: forget its tables and strip the exit reference from service configs (the
            // Agent rejects unknown members), bumping the revision of every node whose services changed.
            await ExecuteAsync(connection, transaction, """
                UPDATE nodes SET desired_revision = desired_revision + 1
                WHERE id IN (SELECT node_id FROM service_instances
                             WHERE json_valid(config_json) AND json_type(config_json, '$.exitNodeId') IS NOT NULL);
                UPDATE service_instances SET config_json = json_remove(config_json, '$.exitNodeId')
                WHERE json_valid(config_json) AND json_type(config_json, '$.exitNodeId') IS NOT NULL;
                DROP TABLE IF EXISTS service_egress;
                DROP TABLE IF EXISTS node_egress;
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (26, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 27, cancellationToken))
        {
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE agents ADD COLUMN public_ipv6 TEXT NULL;
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (27, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 28, cancellationToken))
        {
            // Country a service's traffic exits from through its upstream proxy; it flags the subscription entry.
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE service_runtime_states ADD COLUMN exit_country_code TEXT NULL;
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (28, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 29, cancellationToken))
        {
            // Node traffic gets its own counter, so it no longer drops when a user's usage is reset and can restart
            // on the node's own monthly reset day (the 1st unless changed; NULL never resets). The counter starts
            // from what users have used on the node so far.
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE nodes ADD COLUMN traffic_upload_bytes INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE nodes ADD COLUMN traffic_download_bytes INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE nodes ADD COLUMN traffic_reset_day INTEGER NULL DEFAULT 1 CHECK (traffic_reset_day BETWEEN 1 AND 28);
                ALTER TABLE nodes ADD COLUMN traffic_reset_at_utc TEXT NULL;
                UPDATE nodes SET
                    traffic_upload_bytes = COALESCE((SELECT SUM(t.upload_bytes) FROM usage_totals t
                        JOIN service_instances s ON s.id = t.service_id WHERE s.node_id = nodes.id), 0),
                    traffic_download_bytes = COALESCE((SELECT SUM(t.download_bytes) FROM usage_totals t
                        JOIN service_instances s ON s.id = t.service_id WHERE s.node_id = nodes.id), 0),
                    traffic_reset_at_utc = strftime('%Y-%m-%dT%H:%M:%fZ','now');
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (29, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 30, cancellationToken))
        {
            // Whether subscriptions offer the node's IPv6 as a second entry for the service. Panel-only: the Agent
            // never sees it, so toggling it neither changes the config nor restarts the service.
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE service_instances ADD COLUMN ipv6_entry INTEGER NOT NULL DEFAULT 1;
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (30, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 31, cancellationToken))
        {
            // Exit countries of a service's extra lines (routes) that leave through their own upstream proxy, as a
            // JSON array of { routeId, countryCode }; they flag those lines' subscription entries.
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE service_runtime_states ADD COLUMN route_exit_countries_json TEXT NULL;
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (31, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 32, cancellationToken))
        {
            // The usage a reset cleared, kept per service until the next reset so the last period stays visible.
            // Names are copied: the service or node may be deleted while the record should still read sensibly.
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE users ADD COLUMN previous_period_start_utc TEXT NULL;
                ALTER TABLE users ADD COLUMN previous_period_end_utc TEXT NULL;
                CREATE TABLE usage_previous_period (
                    user_id TEXT NOT NULL, service_id TEXT NOT NULL,
                    node_name TEXT NOT NULL, service_name TEXT NOT NULL, country_code TEXT NULL,
                    upload_bytes INTEGER NOT NULL CHECK (upload_bytes >= 0),
                    download_bytes INTEGER NOT NULL CHECK (download_bytes >= 0),
                    PRIMARY KEY (user_id, service_id)
                );
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (32, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 33, cancellationToken))
        {
            // ACME certificates are obtained by the Panel itself: where an issuance stands, why the last one failed,
            // and the ACME account (key encrypted like other secrets) each certificate renews under.
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE certificates ADD COLUMN acme_status TEXT NULL;
                ALTER TABLE certificates ADD COLUMN acme_error TEXT NULL;
                ALTER TABLE certificates ADD COLUMN acme_attempted_at_utc TEXT NULL;
                ALTER TABLE certificates ADD COLUMN acme_account_url TEXT NULL;
                ALTER TABLE certificates ADD COLUMN acme_account_nonce BLOB NULL;
                ALTER TABLE certificates ADD COLUMN acme_account_ciphertext BLOB NULL;
                ALTER TABLE certificates ADD COLUMN acme_account_tag BLOB NULL;
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (33, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 34, cancellationToken))
        {
            // A direct-only group's members get no line that leaves through an upstream proxy.
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE user_groups ADD COLUMN direct_only INTEGER NOT NULL DEFAULT 0;
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (34, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 35, cancellationToken))
        {
            // The node's city as the Agent's IP lookup names it, shown in subscription entry names.
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE agents ADD COLUMN city TEXT NULL;
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (35, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 36, cancellationToken))
        {
            // The rules page: categories turned off and the admin's own rules, for the built-in profile.
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE global_settings ADD COLUMN subscription_rules_json TEXT NULL;
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (36, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 37, cancellationToken))
        {
            // The region the Agent's IP lookup names (used when the city is a district), and the admin's own city.
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE agents ADD COLUMN region TEXT NULL;
                ALTER TABLE nodes ADD COLUMN city_override TEXT NULL;
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (37, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 38, cancellationToken))
        {
            // A monthly traffic cap for the node: once the billed traffic (proxy traffic, doubled when the provider
            // bills both directions) reaches it, every service on the node stops until the counter resets.
            // traffic_suspended remembers the last decision so a change bumps the desired revision only once.
            await ExecuteAsync(connection, transaction, """
                ALTER TABLE nodes ADD COLUMN traffic_limit_bytes INTEGER NULL CHECK (traffic_limit_bytes > 0);
                ALTER TABLE nodes ADD COLUMN traffic_billing TEXT NOT NULL DEFAULT 'Both' CHECK (traffic_billing IN ('Both','Outbound'));
                ALTER TABLE nodes ADD COLUMN traffic_suspended INTEGER NOT NULL DEFAULT 0;
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (38, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 39, cancellationToken))
        {
            // Webhooks that notification events are posted to: a URL and a body template with {{placeholders}}.
            // The URL and the admin's extra request headers are encrypted like other secrets: chat-bot URLs carry
            // their token and headers carry Authorization. Deliveries keep the latest attempts.
            await ExecuteAsync(connection, transaction, """
                CREATE TABLE webhooks (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    body_template TEXT NOT NULL,
                    events_json TEXT NULL,
                    enabled INTEGER NOT NULL,
                    url_nonce BLOB NOT NULL, url_ciphertext BLOB NOT NULL, url_tag BLOB NOT NULL,
                    headers_nonce BLOB NULL, headers_ciphertext BLOB NULL, headers_tag BLOB NULL,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );
                CREATE TABLE webhook_deliveries (
                    id TEXT PRIMARY KEY,
                    webhook_id TEXT NOT NULL,
                    event TEXT NOT NULL,
                    title TEXT NOT NULL,
                    attempt INTEGER NOT NULL,
                    success INTEGER NOT NULL,
                    status_code INTEGER NULL,
                    error TEXT NULL,
                    attempted_at_utc TEXT NOT NULL
                );
                CREATE INDEX ix_webhook_deliveries_attempted ON webhook_deliveries (attempted_at_utc);
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (39, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, 40, cancellationToken))
        {
            // Every sign-in attempt (password, passkey, setup token) with its result, for the settings page.
            // username is what was typed, so failed attempts on accounts that do not exist show up too.
            await ExecuteAsync(connection, transaction, """
                CREATE TABLE login_events (
                    id TEXT PRIMARY KEY,
                    occurred_at_utc TEXT NOT NULL,
                    username TEXT NULL,
                    method TEXT NOT NULL,
                    result TEXT NOT NULL,
                    ip_address TEXT NOT NULL,
                    user_agent TEXT NULL
                );
                CREATE INDEX ix_login_events_occurred ON login_events (occurred_at_utc);
                INSERT INTO schema_migrations (version, applied_at_utc) VALUES (40, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                """, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<bool> IsAppliedAsync(SqliteConnection connection, SqliteTransaction transaction, long version, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM schema_migrations WHERE version = @version;";
        command.Parameters.AddWithValue("@version", version);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
