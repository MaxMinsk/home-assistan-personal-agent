using HaPersonalAgent.Configuration;

namespace HaPersonalAgent.Tests;

/// <summary>
/// Что: тесты настраиваемого срока жизни подтверждений (HPA-063).
/// Зачем: было жёстко 10 минут — предложение рискованного действия протухало быстрее, чем человек успевал
/// его увидеть, особенно когда его выставлял ночной автономный запуск.
/// Как: проверяет значение по умолчанию, применение настройки и защиту от бессмысленных значений.
/// </summary>
public class ConfirmationLifetimeTests
{
    [Fact]
    public void Default_lifetime_survives_a_night_and_a_working_day()
    {
        Assert.Equal(TimeSpan.FromHours(30), new AgentOptions().ResolveConfirmationLifetime());
    }

    [Fact]
    public void Configured_lifetime_is_used()
    {
        var options = new AgentOptions { ConfirmationLifetimeHours = 72 };

        Assert.Equal(TimeSpan.FromHours(72), options.ResolveConfirmationLifetime());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Non_positive_configuration_never_produces_an_instantly_expired_confirmation(int configured)
    {
        var options = new AgentOptions { ConfirmationLifetimeHours = configured };

        Assert.Equal(TimeSpan.FromHours(1), options.ResolveConfirmationLifetime());
    }

    [Fact]
    public void Absurdly_large_configuration_is_capped()
    {
        var options = new AgentOptions { ConfirmationLifetimeHours = 100_000 };

        Assert.Equal(TimeSpan.FromHours(720), options.ResolveConfirmationLifetime());
    }

    [Fact]
    public void Add_on_option_is_mapped_into_the_agent_section()
    {
        var mapped = HomeAssistantAddOnOptionsMapper.MapJson(
            """
            { "confirmation_lifetime_hours": 48 }
            """);

        Assert.Equal("48", mapped[$"{AgentOptions.SectionName}:ConfirmationLifetimeHours"]);
    }
}
