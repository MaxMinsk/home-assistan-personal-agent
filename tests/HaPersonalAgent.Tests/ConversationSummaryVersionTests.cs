using HaPersonalAgent.Agent;
using HaPersonalAgent.Configuration;
using HaPersonalAgent.Storage;
using Microsoft.Extensions.Options;

namespace HaPersonalAgent.Tests;

/// <summary>
/// Что: тесты истории версий persisted summary (HPA-060).
/// Зачем: summary была ОДНОЙ перезаписываемой строкой, а слияние рекурсивное (new = merge(old, tail)) —
/// одна неудачная свёртка необратимо стирала накопленную долгую память и переносила ошибку во все
/// следующие версии. История и откат — страховка от этого.
/// Как: пишет несколько версий через репозиторий и проверяет накопление, порядок, подрезку и то, что
/// сброс контекста уносит историю целиком.
/// </summary>
public class ConversationSummaryVersionTests
{
    private const string ConversationKey = "user:ha_user-7";

    [Fact]
    public async Task Every_summary_upsert_appends_a_version_with_its_reason()
    {
        var databasePath = CreateTemporaryDatabasePath();

        try
        {
            var repository = CreateRepository(databasePath);
            await SeedMessageAsync(repository);

            await UpsertSummaryAsync(repository, "первая свёртка", version: 1, reason: PersistedSummaryRefreshReasons.Missing);
            await UpsertSummaryAsync(repository, "вторая свёртка", version: 2, reason: PersistedSummaryRefreshReasons.Threshold);

            var versions = await repository.GetConversationSummaryVersionsAsync(ConversationKey, 10, CancellationToken.None);

            // Свежие сверху: именно так их показывают в UI и в /summaryVersions.
            Assert.Equal(new[] { 2, 1 }, versions.Select(version => version.SummaryVersion));
            Assert.Equal("вторая свёртка", versions[0].Summary);
            Assert.Equal(PersistedSummaryRefreshReasons.Threshold, versions[0].RefreshReason);
            Assert.Equal(PersistedSummaryRefreshReasons.Missing, versions[1].RefreshReason);
        }
        finally
        {
            DeleteTemporaryDatabaseDirectory(databasePath);
        }
    }

    [Fact]
    public async Task History_is_capped_so_the_database_does_not_grow_without_bound()
    {
        var databasePath = CreateTemporaryDatabasePath();

        try
        {
            var repository = CreateRepository(databasePath);
            await SeedMessageAsync(repository);

            for (var version = 1; version <= 15; version++)
            {
                await UpsertSummaryAsync(repository, $"свёртка {version}", version, PersistedSummaryRefreshReasons.Threshold);
            }

            var versions = await repository.GetConversationSummaryVersionsAsync(ConversationKey, 100, CancellationToken.None);

            Assert.Equal(10, versions.Count);
            Assert.Equal(15, versions[0].SummaryVersion);
            Assert.Equal(6, versions[^1].SummaryVersion);
        }
        finally
        {
            DeleteTemporaryDatabaseDirectory(databasePath);
        }
    }

    [Fact]
    public async Task History_is_scoped_to_its_own_conversation()
    {
        var databasePath = CreateTemporaryDatabasePath();

        try
        {
            var repository = CreateRepository(databasePath);
            await SeedMessageAsync(repository);
            await SeedMessageAsync(repository, "user:ha_other");

            await UpsertSummaryAsync(repository, "моя память", version: 1, reason: PersistedSummaryRefreshReasons.Missing);
            await UpsertSummaryAsync(repository, "чужая память", version: 1, reason: PersistedSummaryRefreshReasons.Missing, conversationKey: "user:ha_other");

            var mine = await repository.GetConversationSummaryVersionsAsync(ConversationKey, 10, CancellationToken.None);

            Assert.Single(mine);
            Assert.Equal("моя память", mine[0].Summary);
        }
        finally
        {
            DeleteTemporaryDatabaseDirectory(databasePath);
        }
    }

    [Fact]
    public async Task Clearing_the_summary_through_the_store_also_clears_its_history()
    {
        var databasePath = CreateTemporaryDatabasePath();

        try
        {
            var repository = CreateRepository(databasePath);
            var store = new SqliteConversationMemoryStore(repository);
            await SeedMessageAsync(repository);
            await UpsertSummaryAsync(repository, "будет сброшено", version: 1, reason: PersistedSummaryRefreshReasons.Missing);

            await store.ClearConversationSummaryAsync(ConversationKey, CancellationToken.None);

            var summary = await repository.GetConversationSummaryAsync(ConversationKey, CancellationToken.None);
            var versions = await repository.GetConversationSummaryVersionsAsync(ConversationKey, 10, CancellationToken.None);

            // Иначе «очистил контекст» оставлял бы откатываемый след прошлой памяти.
            Assert.Null(summary);
            Assert.Empty(versions);
        }
        finally
        {
            DeleteTemporaryDatabaseDirectory(databasePath);
        }
    }

    private static async Task SeedMessageAsync(AgentStateRepository repository, string? conversationKey = null)
    {
        await repository.AppendConversationMessagesAsync(
            conversationKey ?? ConversationKey,
            new[] { new AgentConversationMessage(AgentConversationRole.User, "seed", DateTimeOffset.UtcNow) },
            CancellationToken.None);
    }

    private static async Task UpsertSummaryAsync(
        AgentStateRepository repository,
        string summary,
        int version,
        string reason,
        string? conversationKey = null)
    {
        var key = conversationKey ?? ConversationKey;
        var latestMessageId = await repository.GetLatestConversationMessageIdAsync(key, CancellationToken.None);
        await repository.UpsertConversationSummaryAsync(
            new ConversationSummaryMemory(key, summary, DateTimeOffset.UtcNow, latestMessageId!.Value, version),
            CancellationToken.None,
            reason);
    }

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
