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

Requests use the local transcript. Responses sends `store: false` and does not depend on remote response IDs. The client uses a bearer credential for OpenAI-compatible routes and `x-api-key` for Anthropic. Provider presets select a protocol and URL. Model-specific support for tools, images, thinking controls, context windows and token counts still depends on the selected server. Proprietary OAuth flows, signed or encrypted reasoning-state replay and provider-hosted tools are outside this adapter. A provider requiring opaque reasoning state across tool calls may reject a resumed request.

## Execution and recovery

1. Select the active context and normalize interrupted tool batches for provider replay. The full stored transcript remains available.
2. Deliver visible deltas while gathering the model's response. Invalid or interrupted streams preserve any visible partial answer as an error row. Partial function calls never execute.
3. Normalize missing or repeated call IDs and combine duplicate calls in the same round. Save the assistant row before invoking a tool. Each call receives a matching result, including denied, invalid and cancelled calls.
4. Repeat with the new results. Repeated failures and unchanged reads get warnings, then a refusal after five attempts. A successful edit resets progress checks. Context removal allows another read. Short repeated cycles produce temporary hints. Polling tools can keep reporting unchanged progress. The hard limit is 50 web searches and 50 delegation calls per turn.
5. After the configured tool budget or three successive rounds of invalid calls, request a final response with tools disabled. A response that still requests tools is rejected.

The standard client disables redirects and cookies. It limits JSON replies to 16 MiB and event streams to 64 MiB, with a five-minute stream idle timeout. A server rejecting `stream_options` receives a compatibility retry without that option. A short HTTP 429 or 503 retry is possible before successful response headers arrive. A successfully opened stream is never replayed automatically.

For deferred tools, duplicate and progress checks compare the effective MCP or board tool name and its normalized arguments across direct calls and valid single-call `tool_call` envelopes. The outer request still goes through schema and permission checks and keeps its original name and ID on the receipt. Repeating `kanban_list` or `kanban_show` with unchanged results counts toward the read limit. A successful board edit clears that limit.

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
