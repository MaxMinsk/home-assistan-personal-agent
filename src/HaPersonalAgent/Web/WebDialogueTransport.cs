using HaPersonalAgent.Agent;
using HaPersonalAgent.Dialogue;
using HaPersonalAgent.Identity;
using Microsoft.AspNetCore.Http;

namespace HaPersonalAgent.Web;

/// <summary>
/// Что: web-специфичная стратегия идентичности диалога и выбора профиля исполнения.
/// Зачем: веб-адаптер должен переиспользовать transport-agnostic DialogueService, задав свой транспорт ("web").
/// Как: HPA-059 — личность берётся из заголовка HA Ingress X-Remote-User-Id, а не из client-side
/// conversationId. conversationId остаётся меткой КАНАЛА (что за вкладка прислала реплику) и пишется в
/// raw_events, но ключом памяти больше не является: раньше он жил в localStorage, поэтому смена браузера,
/// origin'а или режим инкогнито выглядели как потеря памяти.
/// </summary>
public static class WebDialogueTransport
{
    /// <summary>Имя транспорта; попадает в raw_events и позволяет отличить веб-реплику от Telegram.</summary>
    public const string Name = "web";

    /// <summary>Метка канала, когда клиент не прислал свой conversationId.</summary>
    private const string DefaultChannelId = "web";

    public static DialogueConversation CreateConversation(string? conversationId, string subject)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);

        var channelId = string.IsNullOrWhiteSpace(conversationId)
            ? DefaultChannelId
            : conversationId.Trim();

        // participantId = subject: подтверждения (/approve) скоупятся по участнику, и человек должен
        // подтверждать своё действие из любого канала, а не только из той вкладки, где его предложили.
        return DialogueConversation.Create(Name, channelId, subject, subject);
    }

    /// <summary>Subject текущего HTTP-запроса: пользователь Home Assistant за Ingress либо локальный fallback.</summary>
    public static string ResolveSubject(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var homeAssistantUserId = httpContext.Request.Headers[DialogueSubjectResolver.HomeAssistantUserIdHeader]
            .FirstOrDefault();

        return DialogueSubjectResolver.ResolveWebSubject(homeAssistantUserId);
    }

    public static LlmExecutionProfile ResolveExecutionProfile(string? profile)
    {
        if (string.IsNullOrWhiteSpace(profile))
        {
            return LlmExecutionProfile.ToolEnabled;
        }

        return profile.Trim().ToLowerInvariant() switch
        {
            "deep" or "think" or "reasoning" => LlmExecutionProfile.DeepReasoning,
            "chat" or "pure" => LlmExecutionProfile.PureChat,
            _ => LlmExecutionProfile.ToolEnabled,
        };
    }
}
