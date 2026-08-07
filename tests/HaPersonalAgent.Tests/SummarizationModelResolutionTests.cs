using HaPersonalAgent.Configuration;

namespace HaPersonalAgent.Tests;

/// <summary>
/// Что: тесты выбора модели для свёртки долгой памяти (HPA-062).
/// Зачем: раньше суммаризация исполнялась на модели ТЕКУЩЕГО хода — профиль Summarization влиял только на
/// логи. Глубокий ход тянул за собой дорогую свёртку, дешёвый портил качество долгой памяти, а per-bucket
/// routing (HPA-053) до памяти вообще не доходил.
/// Как: проверяет цепочку выбора модели (явная настройка → небольшая роутерная → основная).
/// </summary>
public class SummarizationModelResolutionTests
{
    [Fact]
    public void Explicit_summarization_model_wins()
    {
        var options = new LlmOptions
        {
            Model = "kimi-k2.6",
            RouterSmallModel = "small",
            SummarizationModel = "  memory-model  ",
        };

        Assert.Equal("memory-model", options.ResolveSummarizationModel());
    }

    [Fact]
    public void Falls_back_to_the_small_router_model()
    {
        var options = new LlmOptions
        {
            Model = "expensive-flagship",
            RouterSmallModel = "cheap-small",
            SummarizationModel = string.Empty,
        };

        // Свёртка по умолчанию дешёвая, но не самая слабая: это небольшая роутерная модель, а не флагман.
        Assert.Equal("cheap-small", options.ResolveSummarizationModel());
    }

    [Fact]
    public void Falls_back_to_the_main_model_when_nothing_else_is_configured()
    {
        var options = new LlmOptions
        {
            Model = "only-model",
            RouterSmallModel = string.Empty,
            SummarizationModel = string.Empty,
        };

        Assert.Equal("only-model", options.ResolveSummarizationModel());
    }

    [Fact]
    public void Add_on_option_is_mapped_into_the_llm_section()
    {
        var mapped = HomeAssistantAddOnOptionsMapper.MapJson(
            """
            { "llm_summarization_model": "memory-model" }
            """);

        Assert.Equal("memory-model", mapped[$"{LlmOptions.SectionName}:SummarizationModel"]);
    }
}
