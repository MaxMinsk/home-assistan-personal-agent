using HaPersonalAgent.Agent;
using HaPersonalAgent.Configuration;
using HaPersonalAgent.Dialogue;
using HaPersonalAgent.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HaPersonalAgent.Tests;

/// <summary>
/// Что: тесты неразрушающего окна диалога и политики хранения журнала (HPA-061).
/// Зачем: раньше trim делал DELETE, и всё, что выходило за окно, существовало дальше только в пересказе
/// внутри summary. Если свёртка теряла факт или врала, восстановить его было неоткуда — а слияние
/// рекурсивное, поэтому ошибка переносилась во все следующие версии.
/// Как: проверяет, что trim архивирует, а не удаляет; что окно отдаёт только активные; что явный сброс
/// контекста по-прежнему уносит всё; и что чистка журнала по умолчанию выключена.
/// </summary>
public class ConversationArchiveTests
{
    private const string ConversationKey = "user:ha_user-7";

    [Fact]
    public async Task Trim_archives_overflow_instead_of_deleting_it()
    {
        var databasePath = CreateTemporaryDatabasePath();

        try
        {
            var repository = CreateRepository(databasePath);
            await AppendMessagesAsync(repository, 10);

            await repository.TrimConversationMessagesAsync(ConversationKey, maxMessages: 4, CancellationToken.None);

            var window = await repository.GetConversationMessagesAsync(ConversationKey, 100, CancellationToken.None);
            var active = await repository.GetConversationMessageCountAsync(ConversationKey, CancellationToken.None);
            var archived = await repository.GetArchivedConversationMessageCountAsync(ConversationKey, CancellationToken.None);

            Assert.Equal(4, active);
            Assert.Equal(6, archived);
            // Окно — последние 4 сообщения, в хронологическом порядке.
            Assert.Equal(new[] { "m7", "m8", "m9", "m10" }, window.Select(message => message.Text));
        }
        finally
        {
            DeleteTemporaryDatabaseDirectory(databasePath);
        }
    }

    [Fact]
    public async Task Trim_is_idempotent()
    {
        var databasePath = CreateTemporaryDatabasePath();

        try
        {
            var repository = CreateRepository(databasePath);
            await AppendMessagesAsync(repository, 10);

            await repository.TrimConversationMessagesAsync(ConversationKey, maxMessages: 4, CancellationToken.None);
            await repository.TrimConversationMessagesAsync(ConversationKey, maxMessages: 4, CancellationToken.None);

            Assert.Equal(4, await repository.GetConversationMessageCountAsync(ConversationKey, CancellationToken.None));
            Assert.Equal(6, await repository.GetArchivedConversationMessageCountAsync(ConversationKey, CancellationToken.None));
        }
        finally
        {
            DeleteTemporaryDatabaseDirectory(databasePath);
        }
    }

    [Fact]
    public async Task Zero_window_archives_everything_but_still_keeps_it()
    {
        var databasePath = CreateTemporaryDatabasePath();

        try
        {
            var repository = CreateRepository(databasePath);
            await AppendMessagesAsync(repository, 3);

            await repository.TrimConversationMessagesAsync(ConversationKey, maxMessages: 0, CancellationToken.None);

            Assert.Equal(0, await repository.GetConversationMessageCountAsync(ConversationKey, CancellationToken.None));
            Assert.Equal(3, await repository.GetArchivedConversationMessageCountAsync(ConversationKey, CancellationToken.None));
        }
        finally
        {
            DeleteTemporaryDatabaseDirectory(databasePath);
        }
    }

    [Fact]
    public async Task Explicit_context_reset_still_removes_archived_messages_too()
    {
        var databasePath = CreateTemporaryDatabasePath();

        try
        {
            var repository = CreateRepository(databasePath);
            await AppendMessagesAsync(repository, 6);
            await repository.TrimConversationMessagesAsync(ConversationKey, maxMessages: 2, CancellationToken.None);

            await repository.ClearConversationMessagesAsync(ConversationKey, CancellationToken.None);

            // «Очистить контекст» — явное намерение забыть, поэтому архив тоже уходит.
            Assert.Equal(0, await repository.GetConversationMessageCountAsync(ConversationKey, CancellationToken.None));
            Assert.Equal(0, await repository.GetArchivedConversationMessageCountAsync(ConversationKey, CancellationToken.None));
        }
        finally
        {
            DeleteTemporaryDatabaseDirectory(databasePath);
        }
    }

    [Fact]
    public async Task Retention_is_disabled_by_default_and_keeps_the_whole_journal()
    {
        var databasePath = CreateTemporaryDatabasePath();

        try
        {
            var repository = CreateRepository(databasePath);
            await AppendRawEventAsync(repository, DateTimeOffset.UtcNow.AddYears(-5));

            var service = new RawEventRetentionService(
                repository,
                Options.Create(new AgentOptions { StateDatabasePath = databasePath }),
                NullLogger<RawEventRetentionService>.Instance);
            await service.SweepOnceAsync(CancellationToken.None);

            // Журнал — полный транскрипт и источник истины для будущей пересборки памяти: молча не режем.
            Assert.Equal(1, await repository.GetRawEventCountAsync(ConversationKey, CancellationToken.None));
        }
        finally
        {
            DeleteTemporaryDatabaseDirectory(databasePath);
        }
    }

    [Fact]
    public async Task Retention_removes_only_events_past_the_configured_window()
    {
        var databasePath = CreateTemporaryDatabasePath();

        try
        {
            var repository = CreateRepository(databasePath);
            await AppendRawEventAsync(repository, DateTimeOffset.UtcNow.AddDays(-100));
            await AppendRawEventAsync(repository, DateTimeOffset.UtcNow.AddDays(-2));

            var service = new RawEventRetentionService(
                repository,
                Options.Create(new AgentOptions { StateDatabasePath = databasePath, RawEventRetentionDays = 30 }),
                NullLogger<RawEventRetentionService>.Instance);
            await service.SweepOnceAsync(CancellationToken.None);

            var remaining = await repository.GetRawEventsAsync(ConversationKey, 10, CancellationToken.None);

            Assert.Single(remaining);
        }
        finally
        {
            DeleteTemporaryDatabaseDirectory(databasePath);
        }
    }

    private static async Task AppendMessagesAsync(AgentStateRepository repository, int count)
    {
        var now = DateTimeOffset.UtcNow;
        await repository.AppendConversationMessagesAsync(
            ConversationKey,
            Enumerable.Range(1, count)
                .Select(index => new AgentConversationMessage(
                    index % 2 == 1 ? AgentConversationRole.User : AgentConversationRole.Assistant,
                    $"m{index}",
                    now.AddSeconds(index))),
            CancellationToken.None);
    }

    private static Task AppendRawEventAsync(AgentStateRepository repository, DateTimeOffset createdAtUtc) =>
        repository.AppendRawEventsAsync(
            new[]
            {
                RawEventEntry.Create(
                    ConversationKey,
                    "web",
                    "channel",
                    "participant",
                    DialogueRawEventKinds.UserMessage,
                    "событие",
                    createdAtUtc: createdAtUtc),
            },
            CancellationToken.None);

    private static AgentStateRepository CreateRepository(string databasePath) =>
        new(new SqliteConnectionFactory(Options.Create(new AgentOptions { StateDatabasePath = databasePath })));

    private static string CreateTemporaryDatabasePath() =>
        Path.Combine(
            Path.GetTempPath(),
            "ha-personal-agent-tests",
            Guid.NewGuid().ToString("N"),
            "state.sqlite");

    private static void DeleteTemporaryDatabaseDirectory(string databasePath)
    {
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
