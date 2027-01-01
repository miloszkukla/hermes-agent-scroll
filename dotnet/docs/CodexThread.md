# How an isolated Codex chat works

Open a new chat through [Codex setup](Codex.md). The app-server owns one temporary thread for that chat. Each new turn contains just the text you typed. The server keeps context while the thread is open. Reopening the local transcript does not reconnect that thread or send its contents anywhere.

## What startup checks

Before sending any prompt, Hermes requests the chosen model through OpenAI and requires the server to acknowledge `isolatedDynamicTools: true`. This mode excludes built-in tools, MCP and inherited instructions. Hermes registers zero dynamic tools, supplies fixed text-assistant instructions, disables provider and model fallback, and requires an empty environment list and empty instruction sources.

The returned model, provider, work directory and policy must agree with the request. The sandbox must be read-only with network access disabled and approvals set to `never`. That sandbox restriction concerns actions inside the sandbox. Codex still needs its provider connection to answer. A missing isolation acknowledgment, an existing conversation, an attached environment or an unexpected policy stops the chat before a question leaves Hermes.

The environment list is explicitly empty on every turn. One plain-text input of up to 128 KiB in UTF-8 is accepted at a time. This mode has no attachments, workspace expansion, command execution or tool approvals.

## Why an answer may take time to appear

Hermes waits for a successful turn completion. It checks the thread, turn and message identifiers and compares any echoed user message with the submitted text. Notifications that arrive before the start response are held until the server confirms the turn identifier.

Provisional text can repeat or change. Hermes uses the completed assistant item and checks any final summary against it. It displays the verified answer once, up to 512 KiB in UTF-8. Reasoning, commentary, intermediate fragments, server warnings and internal errors stay out of the answer. When token usage is available, Hermes takes the last per-turn counters once. Running thread totals are excluded.

## If a turn stops

Cancellation after a confirmed start requests an interrupt for that exact turn. Hermes allows up to 750 milliseconds for the acknowledgment. A lost acknowledgment cannot establish whether the provider processed the question. Closing or cancelling a chat does not guarantee that charges were avoided.

Unexpected tool activity, identity changes, conflicting answers, stale events, a missing completion or loss of the server connection retire the thread. Hermes does not automatically retry, resume the thread, replay history or switch providers. Check the local conversation before deciding whether to submit the question again in a new chat.
