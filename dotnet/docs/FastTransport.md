# How fast requests reach a provider

The [private chat speed control](TerminalFast.md) can request faster processing at a higher price. Availability depends on the selected account. Hermes checks the model and endpoint locally, without probing the service. An accepted selection gives no guarantee of capacity, latency or the tier actually served.

## Eligible routes

These are the rules from the pinned Hermes main snapshot `3adeaf68`, applied to the native HTTP adapters. They describe the port's compatibility table. Check provider terms before authorizing a paid tier.

| Direct HTTPS host | Protocol | Fast, Auto and Cold | Ultrafast |
| --- | --- | --- | --- |
| `api.openai.com`, `us.api.openai.com` | Chat Completions or Responses | IDs starting with `gpt-`, `o1`, `o3` or `o4`, excluding Codex models | `gpt-6-astra`, `gpt-6.1-sol`, `gpt-6.2-astra`, `gpt-6.2-sol` |
| `eu.api.openai.com` | Chat Completions or Responses | `gpt-6-luna`, `gpt-6.1-terra`, `gpt-6.1-sol`, `gpt-6.2-astra`, `gpt-6.2-sol` | `gpt-6.1-sol` |
| `api.x.ai` | Chat Completions or Responses | `grok-4.6` and its hyphenated variants | Unavailable |
| `api.anthropic.com` | Messages | `claude-opus-4-8`, `claude-opus-5`, `claude-opus-5-5`, `claude-fable-5-2`, `claude-mythos-5-2` | Unavailable |

Use the bare origin, `/v1`, or the exact generation path for the selected protocol. The paths are `/v1/chat/completions`, `/v1/responses` and `/v1/messages`. A final slash and explicit port 443 are accepted. Additional path segments, encoded or relative paths, other ports, HTTP, user information, queries, fragments and proxy hosts fail the speed check. This transport has no Bedrock or Codex account adapter.

Eligibility recognizes vendor prefixes, OpenAI's `-900k` spelling, dotted and dated Anthropic names, and underscore variants of Grok. The request keeps the exact model ID shown in the review. Choose an ID accepted by the selected API. An unsupported choice fails before dispatch.

## One window per turn

The host creates a `FastModeWindow` for one approved turn and its tool rounds. Fast and Ultrafast apply to every generation in that turn. Auto uses the first 60 seconds. Cold opens that same window only when the conversation has no prior user, assistant or tool history. Timing uses a monotonic clock. Waiting for an approval, preparing a request and running a tool all consume time. At exactly 60 seconds and later, requests omit speed fields. A request already in flight keeps its original tier.

OpenAI and xAI receive a top-level `service_tier` of `priority` or, where supported, `ultrafast`. Anthropic receives a top-level `speed` of `fast` and the `anthropic-beta` header `fast-mode-2026-02-01`. Discovery requests receive neither. Tier selection does not modify tool definitions, instructions, visible history or model IDs.

The host can recheck authorization with `BeforeDispatch`. The check runs once for each prepared generation, including ones whose timed window closed. If it refuses or cancellation wins before dispatch, no request or usage record is created.

## Errors and billing

Each generation with an explicit window makes one attempt. A rate limit, fast-capacity rejection or unsupported parameter reaches the operator without an automatic retry, downgrade or provider switch. This also applies after a timed window closes. In particular, a zero Anthropic fast-token limit does not cause a second request at normal speed. Review the failure before submitting another prompt. An ordinary turn without a window retains the [existing transport policy](../src/Hermes.Runtime/README.md).

The runtime reports one usage event per dispatched generation. The requested tier comes from the actual outbound fields. The reported tier comes only from provider metadata such as `service_tier` or Anthropic's `usage.speed`. Absent metadata stays absent. Conflicting or unrecognized values become `unknown`. Missing or incomplete counts and uncertain failures are marked as unknown usage, with any valid partial counts retained. A lost response can still incur a charge. See [tier usage and estimates](FastAccounting.md).
