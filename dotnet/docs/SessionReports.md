# Inspect one chat

In a private desktop or terminal chat, use one of these commands. On desktop, **Current chat usage** is also available in the command center.

| Command | What it shows |
| --- | --- |
| `/status` | The selected model, access mode, creation time, message count, recorded usage and estimated context budget. The terminal also shows the local pause state. |
| `/usage` | Recorded requests and tokens for this chat, local price estimates when configured, and the active context. Model groups and service tiers break down counts already included in the totals. |
| `/context` or `/ctx` | The estimated active context, categories, output reserve, headroom and compression threshold. |
| `/context all` or `/ctx all` | Additional detail by message type, tool group and skill index. Desktop expands the sections automatically. |

These reports work before the first turn and leave unsent drafts alone. They never submit a message, run a compression, refresh an account balance or purchase a reset. `/usage reset` and `/usage reset --force` are unsupported. Provider account limits, reset times and actual charges are unavailable here.

**For the entire profile**, open **Token usage** on desktop or run `hermes-dotnet usage` in the shell. That report has its own date filters and can include other conversations. See [Token usage](Usage.md) for rate cards and [Context](Context.md) for the estimation method.

![Status for a chat with a partially priced set of requests](images/session-status.png)

![Recorded usage and available price estimates in a narrow window](images/session-usage-compact.png)

## How to read the numbers

- Recorded usage covers this conversation’s lifetime. Total tokens add input and output. Cached reads can be part of input, so the total never adds them a second time.
- A request count is a count of recorded calls. Providers may omit usage, and old imports may have no request count, date or attributable model. Missing data can appear as zero. A zero counter alone does not establish that a request was free.
- An unknown or incomplete request can have partial counters. Hermes includes the known tokens and flags incomplete accounting when recorded. Auxiliary requests and service tiers are counted only once.
- A cost estimate uses the profile’s current local USD prices and exact model IDs. **Partial** means only some eligible usage could be priced or request data is missing. **Unpriced** means there is no usable estimate. Unpriced models, ineligible service tiers and imported totals without model attribution never inherit the selected model’s ordinary price.
- The active context estimates a future prompt. It excludes unsent drafts. Tool schemas, system instructions, memory and previous turns can take space even in a chat with little recorded usage. The terminal’s context grid measures shares of the whole window. The desktop distribution shows shares of the estimated occupied space.
- **Input space left** accounts for reserved output. Active messages include replay instructions and summaries. Messages covered by summaries remain in the visible transcript. Active summaries can be folded together, so their count cannot reconstruct how many compressions have ever run.

![Expanded context with the estimated cost of tool definitions](images/session-context-expanded.png)

## Scope

Private reports use the selected local chat. Counts and context come from the same committed conversation snapshot. The application omits transcript text, drafts, credentials, connection URLs, file paths and mixture destinations from the report. An unsaved chat has no lifetime usage yet. A branch starts with its own counters.

A running local GGUF chat uses its own window and output limit. A saved local model chat without that process can still show recorded usage, but its original budget is unavailable. The report never applies a cloud token price to a local GGUF chat.

Connected clients keep their existing owner-provided commands. Their context information depends on the gateway. A connected conversation cannot use a local agent’s private report, and a group has no single local context window.
