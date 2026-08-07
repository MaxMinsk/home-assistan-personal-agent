namespace HaPersonalAgent.Configuration;

/// <summary>
/// Что: настройки самого agent-приложения, не привязанные к конкретной интеграции.
/// Зачем: state database и workspace должны одинаково задаваться из appsettings, env и Home Assistant add-on UI.
/// Как: класс биндингом заполняется из секции Agent, а значения по умолчанию соответствуют persisted директории /data в add-on и небольшому Telegram context window.
/// </summary>
public sealed class AgentOptions
{
    public const string SectionName = "Agent";
    public const string MemoryRetrievalModeBeforeInvoke = "before_invoke";
    public const string MemoryRetrievalModeOnDemandTool = "on_demand_tool";

    public string StateDatabasePath { get; set; } = "/data/state.sqlite";

    public string WorkspacePath { get; set; } = "/data/workspace";

    public int WorkspaceMaxMb { get; set; } = 512;

    /// <summary>
    /// Размер окна диалога в ходах (одно окно = ходы × 2 сообщения). HPA-061 вывел его в опции аддона:
    /// раньше 12 было зашито в appsettings.json ВНУТРИ образа, и владелец не мог его поменять из UI.
    /// </summary>
    public int ConversationContextMaxTurns { get; set; } = 12;

    /// <summary>
    /// Сколько дней хранить сырой журнал диалога (raw_events). 0 = хранить бессрочно (значение по умолчанию:
    /// журнал — полный транскрипт и источник истины для будущей пересборки памяти, поэтому молча резать его
    /// нельзя). Положительное значение включает фоновую чистку: база живёт на SD-карте, а таблица append-only
    /// и до HPA-061 не чистилась вообще.
    /// </summary>
    public int RawEventRetentionDays { get; set; }

    /// <summary>
    /// Сколько часов живёт запрос на подтверждение рискованного действия, прежде чем протухнет.
    /// HPA-063: было жёстко 10 минут — за это время предложение просто не успевало дождаться человека,
    /// особенно когда его выставил ночной автономный запуск. Значение по умолчанию (30 часов) переживает
    /// сутки и рабочий день, поэтому «увидел утром — одобрил» продолжает работать.
    /// </summary>
    public int ConfirmationLifetimeHours { get; set; } = 30;

    /// <summary>Срок жизни подтверждения как TimeSpan, с защитой от нулевых/отрицательных настроек.</summary>
    public TimeSpan ResolveConfirmationLifetime() =>
        TimeSpan.FromHours(Math.Clamp(ConfirmationLifetimeHours, 1, 720));

    public string MemoryRetrievalMode { get; set; } = MemoryRetrievalModeBeforeInvoke;

    public static string NormalizeMemoryRetrievalMode(string? mode)
    {
        if (string.Equals(mode?.Trim(), MemoryRetrievalModeOnDemandTool, StringComparison.OrdinalIgnoreCase))
        {
            return MemoryRetrievalModeOnDemandTool;
        }

        return MemoryRetrievalModeBeforeInvoke;
    }

    public static bool IsBeforeInvokeRetrieval(string? mode) =>
        string.Equals(
            NormalizeMemoryRetrievalMode(mode),
            MemoryRetrievalModeBeforeInvoke,
            StringComparison.Ordinal);
}
