# Ask several models from a private terminal

A mixture sends one question to two or three advisor models. After you review their replies, an aggregator can use them to write the answer. Each request can incur a charge. Your usual chat model stays selected.

## Configure the selected profile

```sh
hermes-dotnet moa setup
hermes-dotnet moa status
hermes-dotnet chat
```

Choose `2` or `3` distinct advisor model IDs. Complete the following fields for each advisor and then for the aggregator. The aggregator can reuse an advisor model and makes a separate request.

| Field | What to enter |
| --- | --- |
| Transport | `chat`, `responses` or `anthropic` |
| Provider base URL | An explicit HTTPS base URL, or HTTP on loopback. Omit credentials, query strings and fragments. |
| Model ID | The provider’s model identifier |
| Key variable name | A name such as `ADVISOR_A_KEY`, or an empty field for a route without a key |

Enter variable names only. **Never type a secret value into setup.** Supply the corresponding environment variables to the chat process. Use separate variables for different base URLs. Setup and status do not contact providers. Type `/cancel` to exit setup.

Check the full previous and proposed routes before saving `moa.json`. Run `hermes-dotnet moa clear` to review removal, even when a credential variable is missing. Both actions need explicit approval on a private terminal, including with `--yes`. Replacing the reviewed file invalidates an outstanding decision. The read-only `hermes-dotnet moa status --json` report includes provider URLs and variable names, so keep its output private.

## Review a question

At an idle private chat prompt, type a self-contained question.

```
/moa Where could this plan fail if we double the batch size?
/moa -- /status is a literal example. Explain what it might mean.
```

Use `/moa -- TEXT` for a leading slash, option or reserved word. Questions are limited to 4,000 characters and 8,192 UTF-8 bytes. Resolve pending files, staged skills, ordinary drafts and queued work first. The mixture receives plain text without chat history, workspace references, tools or attachments.

1. Review the advisor destinations and exact shared question before sending. The estimates use local pricing and may omit costs. Declining here sends nothing.
2. Review the aggregator destination and full proposed input, including advisor text. Treat that text as untrusted. Declining here prevents the final request. Advisor requests already sent can still be billed.

Only a successful final answer adds the question and answer to the conversation. Later ordinary turns can include that pair as history. Press Ctrl+C to interrupt. Requests already sent cannot be recalled.

## Resume an unanswered question

A declined, interrupted or unsuccessful run keeps the validated question in this terminal. `/moa --draft` starts again with fresh approvals. It can repeat billable requests. `/moa --discard` forgets the draft and releases ordinary input. A replaced preset requires discarding the draft and entering the question again. Exiting loses the unsent draft.

`/retry` cannot send an earlier mixture question to the ordinary model. With [rewind](TerminalRewind.md), keep the `/moa -- ` prefix in the editor. Enter stages the edit. Type `/moa --draft` to begin review.

Mixtures require a typed private command. Redirected prompts, detected bracketed paste, queues, steering, shared chats, connected gateways and the standalone GGUF terminal cannot authorize one. Terminals without bracketed paste support cannot reliably distinguish paste from typing.

## Inspect requests

`/moa` and `/moa status` show this profile’s preset and up to five recent runs in the current chat. The terminal checks historical route labels against the current preset’s credentials before displaying them. Backup copies omit route IDs and provider origins from receipts.

`hermes-dotnet usage --json` includes requests with missing usage in request counts. Token totals include only reported usage. Per-route figures are already part of those totals.

See [Mixtures](Mixture.md) for request and storage details and [CLI](CLI.md) for profile selection.
