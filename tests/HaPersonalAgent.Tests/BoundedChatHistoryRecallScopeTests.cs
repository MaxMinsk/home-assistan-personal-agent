using HaPersonalAgent.Dialogue;
using HaPersonalAgent.Memory;

namespace HaPersonalAgent.Tests;

/// <summary>
/// Что: тесты скоупа авто-recall перед вызовом модели (HPA-058).
/// Зачем: домен здесь был захардкожен на "home", а записи после HPA-054 уходят в настроенный
/// memory_mcp_domain — агент писал в один домен и автоматически читал из другого, из-за чего
/// сохранённый через /approve факт авто-recall не находил никогда.
/// Как: проверяет, что аргументы notes_search не сужают поиск доменом (кросс-доменно, как
/// инструмент memory_recall), не навешивают маркерный тег и очищают запрос билдером.
/// </summary>
public class BoundedChatHistoryRecallScopeTests
{
    [Fact]
    public void Recall_arguments_do_not_pin_a_single_domain()
    {
        var arguments = BoundedChatHistoryProvider.BuildRecallArguments("сколько у меня перцев?");

        // Именно этот ключ раньше был жёстко "home" и прятал всё, что агент сохранил сам.
        Assert.False(arguments.ContainsKey("domain"));
    }

    [Fact]
    public void Recall_arguments_do_not_filter_by_marker_tag()
    {
        var arguments = BoundedChatHistoryProvider.BuildRecallArguments("что я сажал весной");

        // notes_search требует ВСЕ переданные теги, а импортированные заметки владельца тег агента не несут.
        Assert.False(arguments.ContainsKey("tags"));
    }

    [Fact]
    public void Recall_arguments_carry_the_cleaned_query_and_a_bounded_limit()
    {
        var arguments = BoundedChatHistoryProvider.BuildRecallArguments("сколько у меня перцев?");

        Assert.Equal(MemoryRecallQueryBuilder.Build("сколько у меня перцев?"), arguments["query"]);
        Assert.Equal(4, arguments["limit"]);
    }
}
