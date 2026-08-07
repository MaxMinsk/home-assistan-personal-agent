using HaPersonalAgent.Agent;
using HaPersonalAgent.Dialogue;
using HaPersonalAgent.Web;

namespace HaPersonalAgent.Tests;

/// <summary>
/// Что: тесты web-адаптера диалога (HPA-026, переработаны под HPA-059): идентичность разговора и маппинг профиля.
/// Зачем: с HPA-059 память скоупится по subject'у (человеку), а не по client-side conversationId, поэтому
/// контракт «кто адресует память» стал частью runtime-контракта веб-транспорта.
/// Как: проверяет чистые методы WebDialogueTransport и то, что ключ строится от subject'а, а канал (вкладка,
/// чат) на ключ больше не влияет.
/// </summary>
public class WebDialogueTests
{
    [Fact]
    public void Transport_name_is_web()
    {
        Assert.Equal("web", WebDialogueTransport.Name);
    }

    [Fact]
    public void Channel_id_is_kept_for_the_event_log_but_participant_is_the_subject()
    {
        var conversation = WebDialogueTransport.CreateConversation("tab-1", "ha:user-7");

        Assert.Equal("web", conversation.Transport);
        Assert.Equal("tab-1", conversation.ConversationId);
        // participantId = subject, иначе подтверждение, предложенное в одной вкладке, нельзя было бы одобрить в другой.
        Assert.Equal("ha:user-7", conversation.ParticipantId);
        Assert.Equal("ha:user-7", conversation.Subject);
    }

    [Fact]
    public void Missing_channel_id_still_produces_a_valid_conversation()
    {
        // conversationId больше не обязателен: он лишь метка канала, а личность приходит из заголовка Ingress.
        var conversation = WebDialogueTransport.CreateConversation(null, "ha:user-7");

        Assert.Equal("web", conversation.ConversationId);
        Assert.Equal("ha:user-7", conversation.Subject);
    }

    [Fact]
    public void Same_person_gets_one_memory_key_across_browser_tabs()
    {
        // Ровно тот сценарий, который выглядел как «агент всё забыл»: другой браузер/origin — другой uuid.
        var firstTab = DialogueConversationKey.Create(
            WebDialogueTransport.CreateConversation("tab-from-laptop", "ha:user-7"));
        var secondTab = DialogueConversationKey.Create(
            WebDialogueTransport.CreateConversation("tab-from-phone", "ha:user-7"));

        Assert.Equal(firstTab, secondTab);
    }

    [Fact]
    public void Linked_telegram_and_web_share_one_conversation_key()
    {
        var webKey = DialogueConversationKey.Create(
            WebDialogueTransport.CreateConversation("tab-1", "ha:user-7"));
        var telegramKey = DialogueConversationKey.Create(
            DialogueConversation.Create("telegram", "42", "ha:user-7", "ha:user-7"));

        Assert.Equal(telegramKey, webKey);
    }

    [Fact]
    public void Different_people_never_share_a_conversation_key()
    {
        var owner = DialogueConversationKey.Create(
            WebDialogueTransport.CreateConversation("tab-1", "ha:user-7"));
        var guest = DialogueConversationKey.Create(
            WebDialogueTransport.CreateConversation("tab-1", "ha:user-8"));

        Assert.NotEqual(owner, guest);
    }

    [Theory]
    [InlineData(null, LlmExecutionProfile.ToolEnabled)]
    [InlineData("", LlmExecutionProfile.ToolEnabled)]
    [InlineData("tool", LlmExecutionProfile.ToolEnabled)]
    [InlineData("default", LlmExecutionProfile.ToolEnabled)]
    [InlineData("deep", LlmExecutionProfile.DeepReasoning)]
    [InlineData("THINK", LlmExecutionProfile.DeepReasoning)]
    [InlineData("reasoning", LlmExecutionProfile.DeepReasoning)]
    [InlineData("chat", LlmExecutionProfile.PureChat)]
    public void Profile_resolver_maps_known_values(string? profile, LlmExecutionProfile expected)
    {
        Assert.Equal(expected, WebDialogueTransport.ResolveExecutionProfile(profile));
    }
}
