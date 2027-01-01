# Mixture of Agents

Use `/moa` for one question that would benefit from independent answers. Two or three advisors each receive the same prompt. A separate model, the aggregator, reads their answers and writes a single response. The aggregator may use one of the advisor models again. Each call may be billable.

## Set up one private profile

In the desktop app, open **Mixture of Agents** or type `/moa` in a private local chat. Choose the advisor count, then specify the protocol, provider base URL, model ID and optional environment variable name for each advisor and the aggregator. Review and save the preset. The [terminal commands](TerminalMixture.md) use the same preset.

```sh
hermes-dotnet -p research moa setup
hermes-dotnet -p research moa status --json
```

Setup makes no provider request. The profile's `moa.json` contains route settings and key variable names. Leave a key variable empty only for a provider that accepts unauthenticated requests. The ordinary chat key, Portal sign-in, fallback providers and GGUF server are never selected automatically. Use different credentials for different provider URLs. A missing configured key or a credential reused across URLs blocks the request.

Configure two or three distinct advisor model IDs. A route can use Chat Completions, Responses or Anthropic Messages over HTTPS or loopback HTTP. Each provider sees the data you explicitly approve. Its own retention and billing terms apply.

## Review both sends

For example, type this at an idle private prompt.

```
/moa Compare a weekly backup with a daily incremental backup for a small offline notes app.
```

1. **Review the advisor calls.** Check the exact prompt, destinations, model IDs, key variable names, normalized POST URLs and estimated costs. Only the literal prompt goes to the advisors. No earlier messages, other drafts, profile instructions, memory, selected project files, attachments or tools are sent. Declining here creates no conversation, receipt or usage.
2. **Review the aggregator call.** The next review shows its system instruction and exact JSON message. The JSON contains your request and the numbered advisor replies in the original order. Check the content for inaccuracies and private information before approving it. Declining here stops the aggregator. The advisor requests may already have incurred charges.

Each decision authorizes only the displayed stage. Changing the saved preset, profile, credentials, conversation or displayed pricing during review can invalidate it. If an advisor fails or returns unusable text, no aggregator request follows. Hermes never silently substitutes a model or retries a failed call.

Pausing dispatch prevents additional calls, including a pending aggregator request. An aggregator that already received its request can finish and save its answer. Use **Cancel** to stop waiting and prevent an outstanding answer from being saved.

## What stays in the profile

On success, the chat receives exactly two messages together, your original question and the combined answer. These messages can become part of the context sent to your ordinary chat provider on future turns. That provider and the selected chat model remain unchanged.

Hermes does not save separate advisor answers, private reasoning or the aggregator request in the transcript or usage receipts. A combined answer can quote or repeat advisor content. The host excludes separate reasoning fields, filters recognized inline thinking blocks and masks known credentials. It rejects ambiguous analysis channel markers. Review the text yourself because ordinary prose can still contain sensitive information.

After admission, failure, cancellation or a declined second review leaves any existing chat history and draft intact. A new chat can remain empty with a receipt. A receipt records the outcome and the provider origin, model and reported token counts of each admitted request. An interrupted or unconfirmed request can still incur a charge. An unknown token count does not mean zero usage. Later usage can settle a receipt without publishing an answer. Starting a fresh run always requires new reviews.

Use `/moa status` in the chat to inspect [recent receipts](MixtureReceipts.md). The [usage report](Usage.md) includes these requests. Route details are a breakdown of the same totals. Avoid adding them a second time. Cost previews use estimated input and the maximum output with the profile's optional local pricing. **Unpriced** means no usable rate is available. Actual costs may exceed the preview.

## Boundaries

- One active run per agent host. No API-managed chat, local GGUF session, pending queue, unfinished turn or automatic dispatch.
- Up to 4,000 UTF-16 code units and 8,192 UTF-8 bytes for the question. Remove file and folder references, expanded context, hidden controls and credentials.
- At most 2,048 output tokens per call, or the profile's lower limit. Replies must fit 12 KiB each. The combined input must fit 48 KiB and the profile's estimated context window. Hermes will stop if the complete request does not fit.
- The advisors run in parallel. Each provider stage has a 90-second deadline, with a ten-minute limit including both reviews. If a provider ignores cancellation, the chat and the host's mixture slot remain reserved until outstanding work settles. Nothing resumes automatically after a crash.

This is a one-turn implementation of the advisor and aggregator workflow in upstream `agent/moa_loop.py`. The native clients require every advisor to succeed and an explicit review of the proposed synthesis. They do not automatically share an existing thread, reuse cached answers, enable tool rounds or continue with a reduced advisor set.
