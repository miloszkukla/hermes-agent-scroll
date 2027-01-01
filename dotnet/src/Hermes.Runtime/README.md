# Native provider runtime

`AgentHost` uses this library for a streamed model turn. It supplies the saved history, available tools, context selection callback, approval-aware tool executor and SQLite commit callback. See the [terminal guide](../../docs/CLI.md) for setup and [context guide](../../docs/Context.md) for compaction and recovery.

## Wire formats

| Protocol | Generation method | Tool replay | Attachments |
| --- | --- | --- | --- |
| Chat Completions | `POST /chat/completions` | Assistant function calls followed by individual tool messages | Inline images in user content. Tool images follow the complete tool-result batch as user content. |
| Responses | `POST /responses` | Function calls and outputs paired by `call_id` | Text and image inputs can appear in messages or function outputs. |
| Anthropic Messages | `POST /messages` | Assistant tool-use blocks and grouped user tool-result blocks | Text and base64 image blocks, including nested tool results. |

Set the base URL to the API prefix. For example, an Ollama-compatible route can use `http://localhost:11434/v1`. A bare origin gets the `/v1` prefix. Supplying the full generation method also works. Discovery requests `GET /models` on the same prefix and handles up to 20 Anthropic catalog pages. For servers without a model catalog, enter a known model ID. The native profiles accept HTTPS and loopback HTTP URLs without embedded credentials or query strings.

All three adapters accept JSON replies and server-sent events. They preserve streamed visible text, function arguments split across deltas, finish status and reported token counts. The runtime keeps model reasoning separate from visible text where supplied by the provider. UTF-8 text files become labeled text. Image input requires a compatible model and vision enabled in the host.

Requests use the local transcript. Responses sends `store: false` and does not depend on remote response IDs. The client uses a bearer credential for OpenAI-compatible routes and `x-api-key` for Anthropic. Provider presets select a protocol and URL. Model-specific support for tools, images, thinking controls, context windows and token counts still depends on the selected server. Proprietary OAuth flows and provider-hosted tools are outside this adapter.

## Streamed tool calls

The client checks the entire batch before executing any call. A truncated JSON fragment, non-object argument payload or incomplete call stops every sibling in the batch. An empty argument list becomes `{}` only after a successful finish. The agent keeps the visible prefix and any reported token counts on an interrupted reply.

| Protocol | Evidence of completion |
| --- | --- |
| Chat Completions | A successful `finish_reason` confirms missing, blank or null arguments. A lone `[DONE]` permits only complete argument objects. |
| Responses | `response.completed` with no error or incomplete status. Per-item done events are optional. A failed or unfinished item still blocks the batch. |
| Anthropic Messages | Both a successful stop reason and `message_stop`. A content block ending alone cannot authorize a tool. |

Responses matches events by tool call ID, then item ID, then output index. Indexed items use output order when every item has a position. Mixed streams keep announcement order. A bare delta can acquire its address on a later event. Ambiguous fragments fail before dispatch.

Chat Completions accepts integer call IDs and stores them as strings. Servers such as Ollama may reuse a position for multiple tools. A new named call at that position can begin after the previous argument object closes. An ID that changes during an unfinished unsigned call can continue its argument stream. A conflicting position, late fragment from a retired call or ambiguous signature stops the batch.

On the standard HTTPS endpoints at `api.mistral.ai` and `codestral.mistral.ai`, call and receipt IDs use nine ASCII letters or digits. Valid IDs keep their values. The client maps longer or incompatible IDs together with their receipts and resolves collisions deterministically. Stored IDs remain unchanged. Model aliases on other hosts do not enable this conversion.

## Reasoning during a tool turn

The agent loop keeps opaque provider data in memory for the current tool turn. It verifies the provider instance, conversation prefix, assistant call batch and tool definitions before reusing that data. Only the expected batch of tool receipts may follow. A fallback, edited call, context change, new user message or completed turn clears the buffer. A repeated call ID cannot recover a previous turn's private data.

The replay buffer has a limit of 524,288 UTF-16 units per turn including block overhead. Overflow stops the affected batch before tool execution. Signatures and encrypted blocks never become transcript fields, display text or exported history. A resumed conversation, independent provider call or compressed history starts without this state. A server requiring it for historical calls may reject that request.

- Responses preserves encrypted reasoning items and their position relative to text and tool calls. The client asks for `reasoning.encrypted_content` only from the standard HTTPS endpoint at `api.openai.com` during tool use. Compatible servers may supply it without a request. Explicitly marked analysis and commentary stay out of the visible reply.
- Anthropic Messages keeps signed and redacted thinking on the standard HTTPS endpoints at `api.anthropic.com`, `api.minimax.io` and `api.minimaxi.com`. Kimi endpoints at `api.kimi.com`, `api.moonshot.cn` and `api.moonshot.ai` also accept unsigned thinking. DeepSeek at `api.deepseek.com` with an `anthropic` path segment receives unsigned thinking only.

Chat Completions uses the following rules on standard HTTPS endpoints. Replay fields come from the current provider's response. A model name or an imported conversation cannot grant another endpoint access to this data.

| Origin | Private fields allowed during one tool turn |
| --- | --- |
| `generativelanguage.googleapis.com`, `aiplatform.googleapis.com` | Gemini message and tool signatures in `extra_content`. Content marked as a Google thought stays hidden. |
| `openrouter.ai`, `inference-api.nousresearch.com`, `api.kilo.ai`, `ai-gateway.vercel.sh` | Structured reasoning and ordered `reasoning_details`. Gemini and Gemma models can also replay Google signatures. |
| `api.novita.ai`, `api.minimax.io`, `api.minimaxi.com` | Structured reasoning and ordered `reasoning_details`. |
| `api.deepseek.com`, `api.kimi.com`, `api.moonshot.cn`, `api.moonshot.ai`, `api.xiaomimimo.com` | Plain `reasoning_content`. A missing value on a tool call gets a single space on routes requiring this field. |
| `api.mistral.ai`, `codestral.mistral.ai` | Unsigned thinking as a leading typed block on the native route or a `reasoning_content` field on `/openai/v1`. Malformed or signed thinking blocks disable this replay. |

Consecutive OpenRouter text and summary fragments combine within each block. Encrypted entries retain their original boundaries. Unrecognized private metadata is omitted. Strict servers such as Groq receive ordinary calls and results. The fallback wrapper also removes prior reasoning from the message objects passed to a custom provider.

Chat Completions filters inline reasoning from newly generated assistant text on all models. It recognizes `think`, `thinking`, `reasoning`, `thought`, `reasoning_scratchpad`, `mm:think`, `思考`, `反思`, `推理` and `推敲` tag pairs across stream boundaries. Hidden bodies are discarded. Structured reasoning fields remain separate. Prompts, saved messages, tool arguments and results bypass this filter.

Fenced and inline Markdown code, quoted examples and escaped tags remain visible. A short unpaired mid-sentence mention such as “Use the `<think>` element” can remain visible within 512 characters. An unfinished block beginning on a new line stays hidden. Nesting deeper than 32 blocks suppresses the rest of the response.

## Token accounting

The client sends one usage report to the host when it has valid counts. Chat Completions prefers the top-level `usage` object and falls back to the selected choice's report. Responses prefers `response.usage` over the terminal event's outer report. A valid later snapshot replaces earlier counts, including the cache count. An empty object leaves the last real snapshot intact. Explicit zeros are valid. Anthropic sends input and cache counters at the start and updates output separately.

The input total includes cached reads. Chat supports the nested OpenAI counters and the `cache_read_input_tokens`, `prompt_cache_hit_tokens` and `cached_tokens` aliases. The client adds separate cache buckets only when the reported total proves they were excluded from the prompt and the difference cannot also be explained by reasoning tokens.

Missing usage has no estimated token substitute. A disconnected stream can lose the final report. Cache writes and hidden reasoning have no separate counters in the local ledger, so a provider's tiered charges can differ from [local cost estimates](../../docs/Usage.md).

For a single reviewed request, `HttpChatProvider.CompleteAccountedAsync` requires `AllowRequestRetries = false` and sends no tool definitions. Its observer receives the latest valid counts once, including on failure or cancellation. A missing report produces no callback. A rejected HTTP request can still supply explicit usage in a JSON or event-stream body within 16 KiB and 250 ms. The observer never receives the error text. If it throws, the call fails without another accounting attempt. An existing transport error or cancellation takes precedence.

## Execution and recovery

1. Select the active context and normalize interrupted tool batches for provider replay. The full stored transcript remains available.
2. Deliver visible deltas while gathering the model's response. Invalid or interrupted streams preserve any visible partial answer as an error row. Partial function calls never execute.
3. Normalize missing or repeated call IDs and combine duplicate calls in the same round. Save the assistant row before invoking a tool. Each call receives a matching result, including denied, invalid and cancelled calls.
4. Repeat with the new results. Repeated failures and unchanged reads get warnings, then a refusal after five attempts. A successful edit resets progress checks. Context removal allows another read. Short repeated cycles produce temporary hints. Polling tools can keep reporting unchanged progress. The hard limit is 50 web searches and 50 delegation calls per turn.
5. After the configured tool budget or three successive rounds of invalid calls, request a final response with tools disabled. A response that still requests tools is rejected.

The standard client disables redirects and cookies. It limits JSON replies to 16 MiB and event streams to 64 MiB, with a five-minute stream idle timeout. A server rejecting `stream_options` can receive one compatibility retry without that option.

For deferred tools, duplicate and progress checks compare the effective MCP or board tool name and its normalized arguments across direct calls and valid single-call `tool_call` envelopes. The outer request still goes through schema and permission checks and keeps its original name and ID on the receipt. Repeating `kanban_list` or `kanban_show` with unchanged results counts toward the read limit. A successful board edit clears that limit.

## Rate limits and recovery

On HTTP 429 or 503 the client can retry the **first** HTTP attempt once after a cancellable wait of at most five seconds. A missing, zero or expired wait uses the normal one-second backoff. Longer waits return the original HTTP failure immediately. For example, `Retry-After: 6.5` gives the operator a seven-second estimate and sends no automatic retry. Estimates round up to a whole unit. Beyond 14 days the error says only that the provider requested an extended wait.

The client uses the first usable positive signal in this order.

1. `retry-after-ms` in milliseconds with a one-second minimum, then `Retry-After` in decimal seconds or HTTP-date format.
2. A JSON error object's `resets_at`, `reset_at` or `resets_in_seconds`, then the same fields at the top level, followed by `retry_after` in the error object or at the top level. Absolute reset times accept Unix seconds, Unix milliseconds, ISO 8601 or HTTP dates.
3. `x-ratelimit-reset` as an absolute reset time. The remaining bucket headers are `x-ratelimit-reset-requests`, `x-ratelimit-reset-tokens`, `anthropic-ratelimit-requests-reset` and `anthropic-ratelimit-tokens-reset`, in that order. They accept seconds, dates and durations such as `1h2m3s` or `250ms`. Bucket estimates can only lengthen the one-second default.

The client inspects at most 16 KiB of a JSON error body with a 250 ms deadline, even when a header supplies the delay. It checks for generation or usage data before replay. Error messages retain the HTTP status and a bounded time estimate. They omit provider text, headers and URLs. Free-text reset hints and account-level quota windows are ignored. Malformed or repeated wait fields disable automatic retry. A valid lower-priority signal can still provide guidance.

**Review uncertain outcomes before trying again.** Successful headers, event streams, evidence of model output or usage, and unreadable JSON error bodies on 429 or 503 all stop replay and fallback. A negative or ambiguous `x-should-retry` also stops both, including on 429, since a gateway may already have queued the work. A value of `true` grants no extra attempts. This policy is stricter than upstream credential rotation. `ProviderOptions.AllowRequestRetries = false` keeps paid or action-bearing requests single-attempt, including compatibility retries and fallback.

After an interruption, inspect the conversation's tool results and verify the external action or gateway queue before explicitly retrying. A missing tool result can mean the action completed before the receipt was saved.

## Provider fallback

Fallback is opt-in. The host can wrap the primary generator in a fresh `FallbackChatProvider` for one turn with up to three ordered alternatives. Each switch requires separate approval before creating a provider with its own connection settings and credential. Approving sends the active conversation, attachments, tool definitions and results to that provider and may incur charges.

Only HTTP 429, 502, 503 or 504 after the client's own retries, a DNS resolution failure or a refused connection can prompt a switch. Once a generation receives successful HTTP headers, text or token usage, it cannot switch. Timeouts, interrupted streams, authentication failures, malformed replies, cancellation and declined approvals stop that request.

The approved generator stays active for later tool rounds in the same turn. Switching on a later failed generation preserves earlier messages and completed tool calls. The approval callback receives a zero-based index into the alternatives. `ActiveIndex` is zero for the primary and one through three for alternatives. Use `ActiveModel` when recording usage. Model discovery, summarization, reviews and child calls retain their own routes.

## Verification

```sh
dotnet test tests/Hermes.Runtime.Tests -c Release
dotnet test tests/Hermes.Cli.Tests -c Release
```

Tests use deterministic protocol fixtures, fragmented streams, temporary profile databases and loopback servers. These tests cover request shape, cancellation, redirects, provider errors, reasoning separation, tool persistence, context recovery and editor permissions. They require no paid provider credentials.
