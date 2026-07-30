namespace HaPersonalAgent.Autonomous;

/// <summary>
/// Что: результат разрешения reply-якоря — какому прогону (и агенту) принадлежит сообщение, на которое ответил пользователь (HPA-057).
/// Зачем: reply в Telegram может прилететь на ЛЮБОЕ сообщение брифа/дайджеста (обзор, ранний чанк), а не только на
/// последнее; без полной карты «message → run» такой ответ утекал в интерактивный диалог и агент отвечал не на то.
/// Как: пара (runId, agentId) на конкретный message id; несколько совпадений на один id = общий обзор дайджеста (неоднозначно).
/// </summary>
public sealed record AutonomousReplyAnchorMatch(string RunId, string AgentId);
