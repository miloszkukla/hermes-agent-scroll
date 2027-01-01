# Ask a side question in the terminal

Use `/btw` in a private [terminal chat](CLI.md) or an interactive gateway conversation. It asks a separate question about the current conversation. The answer appears under **Side answer**. The parent keeps working with its original instructions.

```sh
hermes-dotnet chat --workspace ./project
```

After your first message, type a question at the prompt or while a turn is running.

```text
/btw Which tests have we already run?
```

You can keep typing while you wait. The interactive editor redraws your unfinished prompt when the answer arrives. Replies wait until an open approval or clarification has finished. The command stays out of the editor’s up-arrow history. Plain terminals such as `TERM=dumb` accept side questions between turns and wait for the answer.

## What the model receives

The native host sends one plain-text question and a bounded snapshot of committed conversation text to the selected model. Older messages, long passages and work still in progress can be missing. The side request has no tools. Staged skills, attachments and unsent drafts remain available for your next message.

**A side question can incur provider charges.** Reported usage counts toward the parent. The question and answer stay out of the native transcript, the main queue and steering. The terminal can still retain scrollback. Keep sensitive data out of the question.

Use up to 4,000 UTF-16 code units and 8,192 UTF-8 bytes. Remove hidden characters, credentials and `@file:` or `@folder:` references. Send files through a [reviewed main turn](TerminalReferences.md) instead. A paused profile, an archived conversation or a provider change awaiting review can block a native side question. Managed local GGUF chats do not support this command.

## Cancellation and chat changes

- Keep one side question pending at a time. Type `/btw --cancel` to stop waiting without interrupting the parent. A provider or gateway may finish work it already accepted.
- Ctrl+C during a running main turn interrupts that turn. A pending side answer can still arrive. The side waiter has a separate three-minute limit.
- Changing chats or changing the selected model discards the old waiter. Leaving the terminal does the same. Missing answers are never resubmitted automatically.
- Use `/steer TEXT` to change an active private turn or [`/agents steer ID TEXT`](TerminalWorkers.md) to guide a worker. The side answer does neither.

## Gateway privacy

Use `hermes-dotnet gateway chat --resume SESSION_ID` on a [configured connection](CLI.md#api-gateway-messaging-and-editors). The CLI submits `prompt.btw` on that connection and matches the reply to its task. An unsupported gateway produces a diagnostic. The command never falls back to a normal prompt or a local model.

The native gateway delivers a reply only to the requesting subscription. **Other gateways may share both the question and the answer with other clients of the conversation.** The CLI shows a warning when the owner does not advertise private replies. The owner chooses how much history to share with its provider.

These slash commands are for an operator at the terminal. Redirected interactive scripts cannot start a side call. Explicit queries such as `-q`, prompt files, ordinary piped input and text in the rewind editor follow the main prompt path, including any literal `/btw` text.
