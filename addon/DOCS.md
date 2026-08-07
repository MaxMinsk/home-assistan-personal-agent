# Home Assistant Personal Agent

## Configuration

Use the Home Assistant app/add-on UI to set:

- Telegram bot token
- Allowed Telegram user IDs, as a comma-separated string such as `93372553` or `93372553,12345`
- Telegram-to-Home-Assistant user links (`telegram_user_links`) — see "One memory per person" below
- Telegram reasoning preview toggle and delay threshold (seconds)
- Moonshot/Kimi API key
- LLM base URL and model
- LLM thinking mode: `auto`, `disabled`, or `enabled`
- Home Assistant MCP endpoint
- Workspace and state paths
- Memory retrieval mode: `before_invoke` or `on_demand_tool`
- Conversation window size in turns (`conversation_context_max_turns`, default 12 = 24 messages)
- Raw event retention in days (`raw_event_retention_days`, default `0` = keep forever)
- Summarization model (`llm_summarization_model`) — the model that compacts long-term memory. Empty falls
  back to the small router model, then to the main model. Memory compaction no longer runs on whatever
  model the router picked for the current turn.

The default LLM backend is Moonshot/Kimi:

```text
https://api.moonshot.ai/v1
```

The app uses `/data` for persistent state and workspace files.

## The conversation window does not destroy history

Messages that fall out of the conversation window are **archived, not deleted**. The window still feeds the
model the last N turns, but older messages stay in the database, so a bad summarization no longer makes them
unrecoverable. The **Контекст** tab shows both counters: how many messages are in the window and how many are
archived. `/reset` (an explicit "forget this") still removes everything, archive included.

The raw event journal (`raw_events`) keeps the full transcript and is **never trimmed by default**. Set
`raw_event_retention_days` above `0` only if the database size becomes a concern — the journal is the source
of truth a future memory rebuild would read from.

## One memory per person

Conversation memory is scoped to the **person**, not to a browser tab or a chat.

- In the Web UI the person is the Home Assistant user behind Ingress (`X-Remote-User-Id`). Opening the panel
  from another browser, device or address keeps the same conversation. Opening it through a directly exposed
  port (bypassing Ingress) falls back to one shared local profile.
- Telegram is joined to that same person with `telegram_user_links`, a comma-separated list of
  `<telegram_user_id>:<home_assistant_user_id>` pairs, e.g. `93372553:a1b2c3d4...`. Find your Home Assistant
  user id in the panel's **Контекст** tab — it is shown there ready to copy.
- Once linked, Telegram and the Web UI share one conversation window and one rolling summary. A Telegram user
  without a link gets their own separate memory and never reads yours.
- History recorded before this scheme is adopted automatically on first use: the most recent previous
  conversation is moved onto the new key. If several existed, the rest stay in the database and are logged.

Telegram commands related to memory:

- `/showSummary`, `/refreshSummary`
- `/summaryVersions` — history of the rolling summary (last 10 versions, newest first)
- `/rollbackSummary <version>` — restore that version's text; `0` or no argument means "the previous one".
  The rollback moves forward: the restored text becomes a new version, so a rollback can itself be rolled back.
- `/showRawEvents [N]`

Confirmation UX:

- For risky actions the bot sends inline buttons `Подтвердить` / `Отклонить`.
- Text fallback commands remain available: `/approve <id>` and `/reject <id>`.

`auto` is the recommended thinking mode. It disables provider thinking only when a tool-enabled run would otherwise require unsupported provider metadata round-trip, and leaves no-tools reasoning runs on provider defaults. `enabled` means "do not force-disable"; explicit provider enable is used only when a capability profile supports it.
