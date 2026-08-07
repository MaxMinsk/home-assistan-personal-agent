using HaPersonalAgent.Agent;
using HaPersonalAgent.Confirmation;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace HaPersonalAgent.Storage;

/// <summary>
/// Что: repository для небольшого persistent state агента.
/// Зачем: Telegram offset, краткосрочный контекст диалога и pending confirmations должны переживать рестарт add-on контейнера.
/// Как: при первом обращении создает таблицы, затем хранит offset как key/value, историю как append-only turns, confirmation actions отдельно от memory.
/// </summary>
public sealed class AgentStateRepository
{
    private const string TelegramUpdateOffsetKey = "telegram.update_offset";

    /// <summary>Сколько версий summary хранить на разговор (HPA-060): хватает на откат, но база не растёт бесконечно.</summary>
    private const int MaxSummaryVersionsPerConversation = 10;

    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private bool _initialized;

    public AgentStateRepository(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _initializationLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                CREATE TABLE IF NOT EXISTS agent_state (
                    key TEXT PRIMARY KEY NOT NULL,
                    value TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS conversation_messages (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    conversation_key TEXT NOT NULL,
                    role TEXT NOT NULL,
                    content TEXT NOT NULL,
                    created_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_conversation_messages_key_id
                ON conversation_messages (conversation_key, id);

                CREATE TABLE IF NOT EXISTS conversation_summary (
                    conversation_key TEXT PRIMARY KEY NOT NULL,
                    summary TEXT NOT NULL,
                    updated_utc TEXT NOT NULL,
                    source_last_message_id INTEGER NOT NULL,
                    summary_version INTEGER NOT NULL
                );

                -- HPA-060: append-only история версий summary. Без неё одна плохая свёртка необратимо
                -- стирала долгую память: в conversation_summary лежит только текущий текст.
                CREATE TABLE IF NOT EXISTS conversation_summary_versions (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    conversation_key TEXT NOT NULL,
                    summary TEXT NOT NULL,
                    summary_version INTEGER NOT NULL,
                    source_last_message_id INTEGER NOT NULL,
                    refresh_reason TEXT NULL,
                    created_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_conversation_summary_versions_key_id
                ON conversation_summary_versions (conversation_key, id);

                CREATE TABLE IF NOT EXISTS raw_events (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    conversation_key TEXT NOT NULL,
                    transport TEXT NOT NULL,
                    conversation_id TEXT NOT NULL,
                    participant_id TEXT NOT NULL,
                    event_kind TEXT NOT NULL,
                    payload TEXT NOT NULL,
                    source_id TEXT NULL,
                    correlation_id TEXT NULL,
                    created_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_raw_events_conversation_id
                ON raw_events (conversation_key, id);

                CREATE INDEX IF NOT EXISTS idx_raw_events_kind_created_utc
                ON raw_events (event_kind, created_utc);

                CREATE TABLE IF NOT EXISTS pending_confirmations (
                    id TEXT PRIMARY KEY NOT NULL,
                    action_kind TEXT NOT NULL,
                    conversation_key TEXT NOT NULL,
                    participant_id TEXT NOT NULL,
                    operation_name TEXT NOT NULL,
                    payload_json TEXT NOT NULL,
                    summary TEXT NOT NULL,
                    risk TEXT NOT NULL,
                    status TEXT NOT NULL,
                    created_utc TEXT NOT NULL,
                    expires_utc TEXT NOT NULL,
                    completed_utc TEXT NULL,
                    correlation_id TEXT NOT NULL,
                    result_json TEXT NULL,
                    error TEXT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_pending_confirmations_scope
                ON pending_confirmations (conversation_key, participant_id, status, expires_utc);

                CREATE TABLE IF NOT EXISTS confirmation_audit (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    confirmation_id TEXT NOT NULL,
                    action_kind TEXT NOT NULL,
                    conversation_key TEXT NOT NULL,
                    participant_id TEXT NOT NULL,
                    operation_name TEXT NOT NULL,
                    event TEXT NOT NULL,
                    summary TEXT NOT NULL,
                    details TEXT NULL,
                    created_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_confirmation_audit_confirmation
                ON confirmation_audit (confirmation_id, id);
                """;

            await command.ExecuteNonQueryAsync(cancellationToken);

            // HPA-061: колонка добавлена позже — для уже существующих /data баз доводим схему миграцией
            // (CREATE TABLE IF NOT EXISTS новую колонку в старую таблицу не добавит). Пока она NULL,
            // все накопленные сообщения считаются активными — ровно как было до архивации.
            await EnsureColumnAsync(
                connection,
                table: "conversation_messages",
                column: "archived_utc",
                columnDefinition: "TEXT NULL",
                cancellationToken);

            _initialized = true;
        }
        finally
        {
            _initializationLock.Release();
        }
    }

    /// <summary>
    /// Что: идемпотентно добавляет колонку в существующую таблицу.
    /// Зачем: базы в /data переживают обновления аддона, а CREATE TABLE IF NOT EXISTS новую колонку в уже
    /// созданную таблицу не добавит — без миграции старая база падала бы на первом же запросе.
    /// Как: смотрит PRAGMA table_info и делает ALTER TABLE только когда колонки действительно нет.
    /// </summary>
    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string table,
        string column,
        string columnDefinition,
        CancellationToken cancellationToken)
    {
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = $"PRAGMA table_info({table});";

        await using (var reader = await pragma.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                // В table_info имя колонки — во втором столбце (индекс 1).
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        await using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {columnDefinition};";
        await alter.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long?> GetTelegramUpdateOffsetAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT value
            FROM agent_state
            WHERE key = $key;
            """;
        command.Parameters.AddWithValue("$key", TelegramUpdateOffsetKey);

        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is null || value is DBNull)
        {
            return null;
        }

        return long.Parse((string)value, CultureInfo.InvariantCulture);
    }

    public async Task SaveTelegramUpdateOffsetAsync(long offset, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO agent_state (key, value, updated_utc)
            VALUES ($key, $value, $updatedUtc)
            ON CONFLICT(key) DO UPDATE SET
                value = excluded.value,
                updated_utc = excluded.updated_utc;
            """;
        command.Parameters.AddWithValue("$key", TelegramUpdateOffsetKey);
        command.Parameters.AddWithValue("$value", offset.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$updatedUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<string?> GetAgentStateValueAsync(string key, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT value
            FROM agent_state
            WHERE key = $key;
            """;
        command.Parameters.AddWithValue("$key", key);

        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is null || value is DBNull)
        {
            return null;
        }

        return (string)value;
    }

    public async Task SetAgentStateValueAsync(string key, string value, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO agent_state (key, value, updated_utc)
            VALUES ($key, $value, $updatedUtc)
            ON CONFLICT(key) DO UPDATE SET
                value = excluded.value,
                updated_utc = excluded.updated_utc;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.Parameters.AddWithValue("$updatedUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AgentConversationMessage>> GetConversationMessagesAsync(
        string conversationKey,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);

        if (limit <= 0)
        {
            return Array.Empty<AgentConversationMessage>();
        }

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT role, content, created_utc
            FROM (
                SELECT id, role, content, created_utc
                FROM conversation_messages
                WHERE conversation_key = $conversationKey
                  AND archived_utc IS NULL
                ORDER BY id DESC
                LIMIT $limit
            )
            ORDER BY id ASC;
            """;
        command.Parameters.AddWithValue("$conversationKey", conversationKey);
        command.Parameters.AddWithValue("$limit", limit);

        var messages = new List<AgentConversationMessage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(new AgentConversationMessage(
                Enum.Parse<AgentConversationRole>(reader.GetString(0), ignoreCase: true),
                reader.GetString(1),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture)));
        }

        return messages;
    }

    public async Task<int> GetConversationMessageCountAsync(
        string conversationKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT COUNT(*)
            FROM conversation_messages
            WHERE conversation_key = $conversationKey
              AND archived_utc IS NULL;
            """;
        command.Parameters.AddWithValue("$conversationKey", conversationKey);

        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is null || value is DBNull)
        {
            return 0;
        }

        return Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Что: сколько сообщений этого разговора уехало в архив.
    /// Зачем: HPA-061 — окно перестало уничтожать сообщения, и владельцу нужно видеть, что «за окном» история
    /// не пропала, а лежит рядом. Раньше счётчик в Context-вкладке молча падал до размера окна.
    /// </summary>
    public async Task<int> GetArchivedConversationMessageCountAsync(
        string conversationKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT COUNT(*)
            FROM conversation_messages
            WHERE conversation_key = $conversationKey
              AND archived_utc IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$conversationKey", conversationKey);

        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Что: удаляет события журнала старше указанной даты и возвращает их число.
    /// Зачем: HPA-061 — raw_events append-only и до сих пор не чистился вообще, а база живёт в /data на
    /// SD-карте. Политика при этом ОСОЗНАННО выключена по умолчанию: журнал — полный транскрипт и источник
    /// истины для будущей пересборки памяти, поэтому резать его молча нельзя.
    /// </summary>
    public async Task<int> DeleteRawEventsOlderThanAsync(
        DateTimeOffset cutoffUtc,
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            DELETE FROM raw_events WHERE created_utc < $cutoffUtc;
            """;
        command.Parameters.AddWithValue("$cutoffUtc", cutoffUtc.ToString("O", CultureInfo.InvariantCulture));

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AppendRawEventsAsync(
        IEnumerable<RawEventEntry> events,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);

        var eventList = events
            .Where(rawEvent =>
                !string.IsNullOrWhiteSpace(rawEvent.ConversationKey)
                && !string.IsNullOrWhiteSpace(rawEvent.Transport)
                && !string.IsNullOrWhiteSpace(rawEvent.ConversationId)
                && !string.IsNullOrWhiteSpace(rawEvent.ParticipantId)
                && !string.IsNullOrWhiteSpace(rawEvent.EventKind)
                && !string.IsNullOrWhiteSpace(rawEvent.Payload))
            .ToArray();
        if (eventList.Length == 0)
        {
            return;
        }

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO raw_events (
                conversation_key,
                transport,
                conversation_id,
                participant_id,
                event_kind,
                payload,
                source_id,
                correlation_id,
                created_utc)
            VALUES (
                $conversationKey,
                $transport,
                $conversationId,
                $participantId,
                $eventKind,
                $payload,
                $sourceId,
                $correlationId,
                $createdUtc);
            """;

        foreach (var rawEvent in eventList)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$conversationKey", rawEvent.ConversationKey);
            command.Parameters.AddWithValue("$transport", rawEvent.Transport);
            command.Parameters.AddWithValue("$conversationId", rawEvent.ConversationId);
            command.Parameters.AddWithValue("$participantId", rawEvent.ParticipantId);
            command.Parameters.AddWithValue("$eventKind", rawEvent.EventKind);
            command.Parameters.AddWithValue("$payload", rawEvent.Payload);
            command.Parameters.AddWithValue("$sourceId", ToDbValue(rawEvent.SourceId));
            command.Parameters.AddWithValue("$correlationId", ToDbValue(rawEvent.CorrelationId));
            command.Parameters.AddWithValue("$createdUtc", rawEvent.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<long?> GetLatestRawEventIdAsync(
        string conversationKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT MAX(id)
            FROM raw_events
            WHERE conversation_key = $conversationKey;
            """;
        command.Parameters.AddWithValue("$conversationKey", conversationKey);

        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is null || value is DBNull)
        {
            return null;
        }

        return Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    public async Task<int> GetRawEventCountSinceIdAsync(
        string conversationKey,
        long afterIdExclusive,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT COUNT(*)
            FROM raw_events
            WHERE conversation_key = $conversationKey
              AND id > $afterIdExclusive;
            """;
        command.Parameters.AddWithValue("$conversationKey", conversationKey);
        command.Parameters.AddWithValue("$afterIdExclusive", Math.Max(afterIdExclusive, 0));

        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is null || value is DBNull)
        {
            return 0;
        }

        return Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<RawEventRecord>> GetRawEventsSinceIdAsync(
        string conversationKey,
        long afterIdExclusive,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);
        if (limit <= 0)
        {
            return Array.Empty<RawEventRecord>();
        }

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                id,
                conversation_key,
                transport,
                conversation_id,
                participant_id,
                event_kind,
                payload,
                source_id,
                correlation_id,
                created_utc
            FROM raw_events
            WHERE conversation_key = $conversationKey
              AND id > $afterIdExclusive
            ORDER BY id ASC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$conversationKey", conversationKey);
        command.Parameters.AddWithValue("$afterIdExclusive", Math.Max(afterIdExclusive, 0));
        command.Parameters.AddWithValue("$limit", limit);

        var events = new List<RawEventRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(new RawEventRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture)));
        }

        return events;
    }

    public async Task<int> GetRawEventCountAsync(
        string conversationKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT COUNT(*)
            FROM raw_events
            WHERE conversation_key = $conversationKey;
            """;
        command.Parameters.AddWithValue("$conversationKey", conversationKey);

        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is null || value is DBNull)
        {
            return 0;
        }

        return Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<RawEventRecord>> GetRawEventsAsync(
        string conversationKey,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);

        if (limit <= 0)
        {
            return Array.Empty<RawEventRecord>();
        }

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                id,
                conversation_key,
                transport,
                conversation_id,
                participant_id,
                event_kind,
                payload,
                source_id,
                correlation_id,
                created_utc
            FROM (
                SELECT
                    id,
                    conversation_key,
                    transport,
                    conversation_id,
                    participant_id,
                    event_kind,
                    payload,
                    source_id,
                    correlation_id,
                    created_utc
                FROM raw_events
                WHERE conversation_key = $conversationKey
                ORDER BY id DESC
                LIMIT $limit
            )
            ORDER BY id ASC;
            """;
        command.Parameters.AddWithValue("$conversationKey", conversationKey);
        command.Parameters.AddWithValue("$limit", limit);

        var events = new List<RawEventRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(new RawEventRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture)));
        }

        return events;
    }

    public async Task<ConversationSummaryMemory?> GetConversationSummaryAsync(
        string conversationKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT summary, updated_utc, source_last_message_id, summary_version
            FROM conversation_summary
            WHERE conversation_key = $conversationKey;
            """;
        command.Parameters.AddWithValue("$conversationKey", conversationKey);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ConversationSummaryMemory(
            conversationKey,
            reader.GetString(0),
            DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
            reader.GetInt64(2),
            reader.GetInt32(3));
    }

    public async Task<IReadOnlyList<ConversationSummaryMemory>> GetAllConversationSummariesAsync(
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT conversation_key, summary, updated_utc, source_last_message_id, summary_version
            FROM conversation_summary
            ORDER BY conversation_key ASC;
            """;

        var summaries = new List<ConversationSummaryMemory>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            summaries.Add(new ConversationSummaryMemory(
                reader.GetString(0),
                reader.GetString(1),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                reader.GetInt64(3),
                reader.GetInt32(4)));
        }

        return summaries;
    }

    /// <summary>
    /// Что: все conversation_key, под которыми в базе есть диалоговые данные, с признаком последней активности.
    /// Зачем: HPA-059 — после перехода на subject-ключи нужно найти историю, накопленную под старой схемой
    /// ("{transport}:{conversationId}:{participantId}"), чтобы перенести её, а не бросить недостижимой.
    /// Как: объединяет ключи из сообщений и summary; LastMessageId (0, если сообщений нет) позволяет выбрать
    /// самый живой из нескольких legacy-разговоров.
    /// </summary>
    public async Task<IReadOnlyList<ConversationKeyActivity>> GetConversationKeyActivityAsync(
        CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT conversation_key,
                   MAX(last_message_id) AS last_message_id,
                   MAX(message_count) AS message_count
            FROM (
                SELECT conversation_key,
                       MAX(id) AS last_message_id,
                       COUNT(*) AS message_count
                FROM conversation_messages
                GROUP BY conversation_key
                UNION ALL
                SELECT conversation_key, 0 AS last_message_id, 0 AS message_count
                FROM conversation_summary
            )
            GROUP BY conversation_key
            ORDER BY last_message_id DESC, conversation_key ASC;
            """;

        var activity = new List<ConversationKeyActivity>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            activity.Add(new ConversationKeyActivity(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetInt32(2)));
        }

        return activity;
    }

    /// <summary>
    /// Что: перенос всех диалоговых данных с одного conversation_key на другой.
    /// Зачем: HPA-059 — одноразовое «усыновление» истории, накопленной до перехода на subject-ключи.
    /// Как: в одной транзакции переписывает ключ в сообщениях, summary, журнале событий и подтверждениях.
    /// Summary переносится только если у цели её ещё нет: цель — не потерять существующую память, а не
    /// перезаписать её. Возвращает число перенесённых сообщений.
    /// </summary>
    public async Task<int> RenameConversationKeyAsync(
        string fromConversationKey,
        string toConversationKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fromConversationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(toConversationKey);

        if (string.Equals(fromConversationKey, toConversationKey, StringComparison.Ordinal))
        {
            return 0;
        }

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            UPDATE conversation_messages
            SET conversation_key = $to
            WHERE conversation_key = $from;
            """;
        command.Parameters.AddWithValue("$from", fromConversationKey);
        command.Parameters.AddWithValue("$to", toConversationKey);
        var movedMessages = await command.ExecuteNonQueryAsync(cancellationToken);

        // Summary у цели уже может существовать (например, человек успел поговорить под новым ключом) —
        // тогда старую не тянем, иначе PRIMARY KEY conversation_key даст конфликт, а свежая память пропадёт.
        command.CommandText =
            """
            UPDATE conversation_summary
            SET conversation_key = $to
            WHERE conversation_key = $from
              AND NOT EXISTS (SELECT 1 FROM conversation_summary WHERE conversation_key = $to);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        command.CommandText =
            """
            DELETE FROM conversation_summary WHERE conversation_key = $from;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        command.CommandText =
            """
            UPDATE raw_events SET conversation_key = $to WHERE conversation_key = $from;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        command.CommandText =
            """
            UPDATE pending_confirmations SET conversation_key = $to WHERE conversation_key = $from;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        command.CommandText =
            """
            UPDATE confirmation_audit SET conversation_key = $to WHERE conversation_key = $from;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return movedMessages;
    }

    public async Task UpsertConversationSummaryAsync(
        ConversationSummaryMemory summaryMemory,
        CancellationToken cancellationToken,
        string? refreshReason = null)
    {
        ArgumentNullException.ThrowIfNull(summaryMemory);
        ArgumentException.ThrowIfNullOrWhiteSpace(summaryMemory.ConversationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(summaryMemory.Summary);
        if (summaryMemory.SourceLastMessageId <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(summaryMemory),
                "SourceLastMessageId must be greater than zero.");
        }

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO conversation_summary (
                conversation_key,
                summary,
                updated_utc,
                source_last_message_id,
                summary_version)
            VALUES (
                $conversationKey,
                $summary,
                $updatedUtc,
                $sourceLastMessageId,
                $summaryVersion)
            ON CONFLICT(conversation_key) DO UPDATE SET
                summary = excluded.summary,
                updated_utc = excluded.updated_utc,
                source_last_message_id = excluded.source_last_message_id,
                summary_version = excluded.summary_version;
            """;
        command.Parameters.AddWithValue("$conversationKey", summaryMemory.ConversationKey);
        command.Parameters.AddWithValue("$summary", summaryMemory.Summary);
        command.Parameters.AddWithValue("$updatedUtc", summaryMemory.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$sourceLastMessageId", summaryMemory.SourceLastMessageId);
        command.Parameters.AddWithValue("$summaryVersion", summaryMemory.SummaryVersion);

        await command.ExecuteNonQueryAsync(cancellationToken);

        await AppendSummaryVersionAsync(connection, summaryMemory, refreshReason, cancellationToken);
    }

    /// <summary>
    /// Что: дописывает версию в историю и подрезает её до последних <see cref="MaxSummaryVersionsPerConversation"/>.
    /// Зачем: HPA-060 — история нужна, чтобы можно было посмотреть, что изменилось, и откатиться после
    /// неудачной свёртки; но расти без конца она не должна, база живёт на SD-карте.
    /// Как: пишет строку с тем же текстом/версией, что попали в conversation_summary, и удаляет всё, что
    /// старше последних K по этому разговору. Дубли по тексту сюда не доходят: DialogueService зовёт upsert
    /// с новым текстом, а при неизменившемся только двигает source_last_message_id.
    /// </summary>
    private static async Task AppendSummaryVersionAsync(
        SqliteConnection connection,
        ConversationSummaryMemory summaryMemory,
        string? refreshReason,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO conversation_summary_versions (
                conversation_key,
                summary,
                summary_version,
                source_last_message_id,
                refresh_reason,
                created_utc)
            VALUES (
                $conversationKey,
                $summary,
                $summaryVersion,
                $sourceLastMessageId,
                $refreshReason,
                $createdUtc);

            DELETE FROM conversation_summary_versions
            WHERE conversation_key = $conversationKey
              AND id NOT IN (
                  SELECT id
                  FROM conversation_summary_versions
                  WHERE conversation_key = $conversationKey
                  ORDER BY id DESC
                  LIMIT $maxVersions
              );
            """;
        command.Parameters.AddWithValue("$conversationKey", summaryMemory.ConversationKey);
        command.Parameters.AddWithValue("$summary", summaryMemory.Summary);
        command.Parameters.AddWithValue("$summaryVersion", summaryMemory.SummaryVersion);
        command.Parameters.AddWithValue("$sourceLastMessageId", summaryMemory.SourceLastMessageId);
        command.Parameters.AddWithValue("$refreshReason", (object?)refreshReason ?? DBNull.Value);
        command.Parameters.AddWithValue("$createdUtc", summaryMemory.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$maxVersions", MaxSummaryVersionsPerConversation);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>История версий summary, свежие первыми (HPA-060).</summary>
    public async Task<IReadOnlyList<ConversationSummaryVersion>> GetConversationSummaryVersionsAsync(
        string conversationKey,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);

        await InitializeAsync(cancellationToken);

        var normalizedLimit = Math.Clamp(limit, 1, MaxSummaryVersionsPerConversation);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, conversation_key, summary, summary_version, source_last_message_id, refresh_reason, created_utc
            FROM conversation_summary_versions
            WHERE conversation_key = $conversationKey
            ORDER BY id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$conversationKey", conversationKey);
        command.Parameters.AddWithValue("$limit", normalizedLimit);

        var versions = new List<ConversationSummaryVersion>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            versions.Add(new ConversationSummaryVersion(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetInt64(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture)));
        }

        return versions;
    }

    /// <summary>Удаляет историю версий вместе с самой summary (используется при полном сбросе контекста).</summary>
    public async Task ClearConversationSummaryVersionsAsync(
        string conversationKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            DELETE FROM conversation_summary_versions WHERE conversation_key = $conversationKey;
            """;
        command.Parameters.AddWithValue("$conversationKey", conversationKey);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long?> GetLatestConversationMessageIdAsync(
        string conversationKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT MAX(id)
            FROM conversation_messages
            WHERE conversation_key = $conversationKey;
            """;
        command.Parameters.AddWithValue("$conversationKey", conversationKey);

        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is null || value is DBNull)
        {
            return null;
        }

        return Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    public async Task AppendConversationMessagesAsync(
        string conversationKey,
        IEnumerable<AgentConversationMessage> messages,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);
        ArgumentNullException.ThrowIfNull(messages);

        var messageList = messages
            .Where(message => !string.IsNullOrWhiteSpace(message.Text))
            .ToArray();
        if (messageList.Length == 0)
        {
            return;
        }

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO conversation_messages (conversation_key, role, content, created_utc)
            VALUES ($conversationKey, $role, $content, $createdUtc);
            """;

        foreach (var message in messageList)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$conversationKey", conversationKey);
            command.Parameters.AddWithValue("$role", message.Role.ToString());
            command.Parameters.AddWithValue("$content", message.Text);
            command.Parameters.AddWithValue("$createdUtc", message.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Что: сводит окно диалога к последним N сообщениям, АРХИВИРУЯ лишние, а не удаляя их.
    /// Зачем: HPA-061 — раньше это был DELETE, и всё, что выходило за окно, существовало дальше только в
    /// пересказе внутри summary. Если свёртка теряла факт или врала, восстановить его было неоткуда, а сама
    /// свёртка рекурсивная — ошибка переносилась во все следующие версии.
    /// Как: проставляет archived_utc всем, кроме последних N активных. Чтение окна берёт только активные,
    /// поэтому поведение контекста не меняется, а история остаётся в базе и доступна для будущей пересборки.
    /// Идемпотентно: уже архивные строки повторно не трогаются.
    /// </summary>
    public async Task TrimConversationMessagesAsync(
        string conversationKey,
        int maxMessages,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$conversationKey", conversationKey);
        command.Parameters.AddWithValue("$archivedUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));

        if (maxMessages <= 0)
        {
            command.CommandText =
                """
                UPDATE conversation_messages
                SET archived_utc = $archivedUtc
                WHERE conversation_key = $conversationKey
                  AND archived_utc IS NULL;
                """;

            await command.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        command.CommandText =
            """
            UPDATE conversation_messages
            SET archived_utc = $archivedUtc
            WHERE conversation_key = $conversationKey
              AND archived_utc IS NULL
              AND id NOT IN (
                  SELECT id
                  FROM conversation_messages
                  WHERE conversation_key = $conversationKey
                    AND archived_utc IS NULL
                  ORDER BY id DESC
                  LIMIT $maxMessages
              );
            """;
        command.Parameters.AddWithValue("$maxMessages", maxMessages);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SavePendingConfirmationAsync(
        PendingConfirmation confirmation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(confirmation);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO pending_confirmations (
                id,
                action_kind,
                conversation_key,
                participant_id,
                operation_name,
                payload_json,
                summary,
                risk,
                status,
                created_utc,
                expires_utc,
                completed_utc,
                correlation_id,
                result_json,
                error)
            VALUES (
                $id,
                $actionKind,
                $conversationKey,
                $participantId,
                $operationName,
                $payloadJson,
                $summary,
                $risk,
                $status,
                $createdUtc,
                $expiresUtc,
                $completedUtc,
                $correlationId,
                $resultJson,
                $error);
            """;

        AddPendingConfirmationParameters(command, confirmation);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<PendingConfirmation?> GetPendingConfirmationAsync(
        string conversationKey,
        string participantId,
        string confirmationId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(participantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(confirmationId);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                id,
                action_kind,
                conversation_key,
                participant_id,
                operation_name,
                payload_json,
                summary,
                risk,
                status,
                created_utc,
                expires_utc,
                completed_utc,
                correlation_id,
                result_json,
                error
            FROM pending_confirmations
            WHERE id = $id
              AND conversation_key = $conversationKey
              AND participant_id = $participantId;
            """;
        command.Parameters.AddWithValue("$id", confirmationId);
        command.Parameters.AddWithValue("$conversationKey", conversationKey);
        command.Parameters.AddWithValue("$participantId", participantId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadPendingConfirmation(reader)
            : null;
    }

    public async Task<PendingConfirmation?> GetPendingConfirmationByIdAsync(
        string confirmationId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(confirmationId);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                id,
                action_kind,
                conversation_key,
                participant_id,
                operation_name,
                payload_json,
                summary,
                risk,
                status,
                created_utc,
                expires_utc,
                completed_utc,
                correlation_id,
                result_json,
                error
            FROM pending_confirmations
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", confirmationId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadPendingConfirmation(reader)
            : null;
    }

    public async Task<PendingConfirmation?> GetLatestPendingConfirmationAsync(
        string conversationKey,
        string participantId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(participantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                id,
                action_kind,
                conversation_key,
                participant_id,
                operation_name,
                payload_json,
                summary,
                risk,
                status,
                created_utc,
                expires_utc,
                completed_utc,
                correlation_id,
                result_json,
                error
            FROM pending_confirmations
            WHERE conversation_key = $conversationKey
              AND participant_id = $participantId
              AND correlation_id = $correlationId
              AND status = $status
            ORDER BY created_utc DESC, id DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$conversationKey", conversationKey);
        command.Parameters.AddWithValue("$participantId", participantId);
        command.Parameters.AddWithValue("$correlationId", correlationId);
        command.Parameters.AddWithValue("$status", ConfirmationActionStatus.Pending.ToString());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadPendingConfirmation(reader)
            : null;
    }

    /// <summary>
    /// HPA-035: все ещё ожидающие подтверждения одного участника (для автономного агента participant == agentId),
    /// опционально суженные до одного прогона (correlationId). Нужно, чтобы показать предложения в брифе и во вкладке «Действия».
    /// </summary>
    public async Task<IReadOnlyList<PendingConfirmation>> ListPendingConfirmationsByParticipantAsync(
        string participantId,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(participantId);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var hasCorrelation = !string.IsNullOrWhiteSpace(correlationId);
        command.CommandText =
            $"""
            SELECT
                id,
                action_kind,
                conversation_key,
                participant_id,
                operation_name,
                payload_json,
                summary,
                risk,
                status,
                created_utc,
                expires_utc,
                completed_utc,
                correlation_id,
                result_json,
                error
            FROM pending_confirmations
            WHERE participant_id = $participantId
              AND status = $status
              {(hasCorrelation ? "AND correlation_id = $correlationId" : string.Empty)}
            ORDER BY created_utc DESC, id DESC;
            """;
        command.Parameters.AddWithValue("$participantId", participantId);
        command.Parameters.AddWithValue("$status", ConfirmationActionStatus.Pending.ToString());
        if (hasCorrelation)
        {
            command.Parameters.AddWithValue("$correlationId", correlationId!.Trim());
        }

        var results = new List<PendingConfirmation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(ReadPendingConfirmation(reader));
        }

        return results;
    }

    public async Task<bool> TryUpdateConfirmationStatusAsync(
        string confirmationId,
        ConfirmationActionStatus expectedStatus,
        ConfirmationActionStatus newStatus,
        DateTimeOffset? completedAtUtc,
        string? resultJson,
        string? error,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(confirmationId);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE pending_confirmations
            SET status = $newStatus,
                completed_utc = $completedUtc,
                result_json = $resultJson,
                error = $error
            WHERE id = $id
              AND status = $expectedStatus;
            """;
        command.Parameters.AddWithValue("$id", confirmationId);
        command.Parameters.AddWithValue("$expectedStatus", expectedStatus.ToString());
        command.Parameters.AddWithValue("$newStatus", newStatus.ToString());
        command.Parameters.AddWithValue("$completedUtc", ToDbValue(completedAtUtc));
        command.Parameters.AddWithValue("$resultJson", ToDbValue(resultJson));
        command.Parameters.AddWithValue("$error", ToDbValue(error));

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task AppendConfirmationAuditAsync(
        ConfirmationAuditRecord auditRecord,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(auditRecord);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO confirmation_audit (
                confirmation_id,
                action_kind,
                conversation_key,
                participant_id,
                operation_name,
                event,
                summary,
                details,
                created_utc)
            VALUES (
                $confirmationId,
                $actionKind,
                $conversationKey,
                $participantId,
                $operationName,
                $event,
                $summary,
                $details,
                $createdUtc);
            """;
        command.Parameters.AddWithValue("$confirmationId", auditRecord.ConfirmationId);
        command.Parameters.AddWithValue("$actionKind", auditRecord.ActionKind);
        command.Parameters.AddWithValue("$conversationKey", auditRecord.ConversationKey);
        command.Parameters.AddWithValue("$participantId", auditRecord.ParticipantId);
        command.Parameters.AddWithValue("$operationName", auditRecord.OperationName);
        command.Parameters.AddWithValue("$event", auditRecord.Event);
        command.Parameters.AddWithValue("$summary", auditRecord.Summary);
        command.Parameters.AddWithValue("$details", ToDbValue(auditRecord.Details));
        command.Parameters.AddWithValue("$createdUtc", auditRecord.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ClearConversationMessagesAsync(
        string conversationKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            DELETE FROM conversation_messages
            WHERE conversation_key = $conversationKey;
            """;
        command.Parameters.AddWithValue("$conversationKey", conversationKey);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ClearConversationSummaryAsync(
        string conversationKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);

        await InitializeAsync(cancellationToken);

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            DELETE FROM conversation_summary
            WHERE conversation_key = $conversationKey;
            """;
        command.Parameters.AddWithValue("$conversationKey", conversationKey);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddPendingConfirmationParameters(
        SqliteCommand command,
        PendingConfirmation confirmation)
    {
        command.Parameters.AddWithValue("$id", confirmation.Id);
        command.Parameters.AddWithValue("$actionKind", confirmation.ActionKind);
        command.Parameters.AddWithValue("$conversationKey", confirmation.ConversationKey);
        command.Parameters.AddWithValue("$participantId", confirmation.ParticipantId);
        command.Parameters.AddWithValue("$operationName", confirmation.OperationName);
        command.Parameters.AddWithValue("$payloadJson", confirmation.PayloadJson);
        command.Parameters.AddWithValue("$summary", confirmation.Summary);
        command.Parameters.AddWithValue("$risk", confirmation.Risk);
        command.Parameters.AddWithValue("$status", confirmation.Status.ToString());
        command.Parameters.AddWithValue("$createdUtc", confirmation.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$expiresUtc", confirmation.ExpiresAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$completedUtc", ToDbValue(confirmation.CompletedAtUtc));
        command.Parameters.AddWithValue("$correlationId", confirmation.CorrelationId);
        command.Parameters.AddWithValue("$resultJson", ToDbValue(confirmation.ResultJson));
        command.Parameters.AddWithValue("$error", ToDbValue(confirmation.Error));
    }

    private static PendingConfirmation ReadPendingConfirmation(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            Enum.Parse<ConfirmationActionStatus>(reader.GetString(8), ignoreCase: true),
            DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(reader.GetString(10), CultureInfo.InvariantCulture),
            reader.IsDBNull(11) ? null : DateTimeOffset.Parse(reader.GetString(11), CultureInfo.InvariantCulture),
            reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reader.IsDBNull(14) ? null : reader.GetString(14));

    private static object ToDbValue(DateTimeOffset? value) =>
        value.HasValue ? value.Value.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value;

    private static object ToDbValue(string? value) =>
        string.IsNullOrWhiteSpace(value) ? DBNull.Value : value;
}
