# Queue, steer and stop in terminal chat

Start `hermes-dotnet chat`. Type `/q` to see pending messages. Use `/quit` or `/exit` to leave. The `-q` command-line option still supplies an initial question.

While a reply is streaming in the full terminal editor, type `/` to open a command line. In a private chat, Ctrl+G opens the steering prompt directly. Press Enter to submit. A plain terminal can use the idle commands between replies. Text supplied as a command-line question or piped as one prompt stays literal. A script forcing interactive mode cannot use queue controls.

## Choose what should happen

| Input | Effect |
| --- | --- |
| `/q TEXT` or `/queue TEXT` | Send a regular prompt when idle with an empty queue. Otherwise request a later turn. |
| `/q`, `/q list`, `/q ls` or `/q show` | Display numbered previews of waiting messages, excluding the current turn. |
| `/q edit N TEXT` or `/q set N TEXT` | Replace the text in position N. A private edit keeps the attached files. |
| `/q move A B` | Move the item in position A to final position B. Numbering starts at 1. |
| `/q rm N` | Remove one waiting message. `remove`, `delete`, `del` and `pop` are aliases. |
| `/q clear` | Review the list and confirm removal of all waiting messages. |
| `/q hold` | Keep the private queue pending while the current reply finishes. |
| `/q drain` | Review the destination and pending messages and authorize this order once. |
| `/s TEXT` or `/steer TEXT` | Offer a correction to the running turn. A rejection never starts another turn. |
| `/stop` | Interrupt the current reply and keep waiting work on hold when supported. |

`/q add clear` sends the literal word `clear`. `/q add /stop` sends the text `/stop`. Neither example executes the embedded command. `/q list files` and `/q edit the config` are regular prompts. Bare `hold` and `drain` after `/q` have special meanings. `/q run`, `/q resume` and `/q review` are prompts.

## Private chat

For example, while a response is streaming, enter each of these lines separately.

```text
/q Summarize the failures
/q Draft a changelog entry
/q hold
/q
/q move 2 1
/q drain
```

Read the preview and approve only if the order and destination are correct. A review during a turn waits for that turn to succeed. Decline to leave the remaining messages in the chat.

- When the queue starts empty, follow-ups explicitly added during a running turn can run consecutively in this terminal. Additions behind held work stay held. Listing, editing and reopening a chat cannot start the queue.
- A hold, mutation, interruption, failure or pause stops automatic continuation. After a [profile pause](TerminalPause.md), resume the profile first. A pending `/draft` belongs to a separate unsent prompt. Retry it or replace it before adding another prompt.
- A queue holds up to 12 items, each with up to 128 KiB of UTF-8 text. Up to five files can be attached per message, subject to the 64 MiB total serialized attachment limit. Files staged for the current turn stay with that turn. Private [workspace references](TerminalReferences.md) are reviewed when added or edited. The saved selection stays frozen if the source file changes.
- A drain shows the model, endpoint, workspace, access mode, personality, quoted text and text file contents. Images are identified by filename, type, byte count and SHA-256. Sensitive text or a preview over two million characters can block approval. Edit or remove the affected messages. `--yes` cannot approve a drain or clear.
- Saving an item persists its text and attached data in this profile. Permission lasts only in the current terminal. A changed order, model, route, settings or workspace requires a new review. A queued send cannot switch to a fallback provider. The host removes each item when it commits its user message. A failure after that point can leave the attempted prompt in history. Inspect `/history` before retrying.
- A steering acknowledgement means the host accepted the note for delivery. A saved-message notice confirms it reached the transcript. Steering occurs between model requests and preserves tool call and result pairs. Steering text stays literal, including file references.

## Connected chats

The gateway owns scheduling and storage. Use `/q` before controlling a turn that began in another client. Commands are tied to the active turn and the displayed waiting order. If either changes, review the queue again. An uncertain reply never triggers a retry. Reopen the session to check another client’s response.

A native owner advertising ordered updates can append to a running or held queue and remove waiting messages. Editing and moving also depend on the session source. Use `/stop` to interrupt the current reply and request a hold. A separate `/q hold` is unavailable. While idle, `/q drain` can release a native held text queue after an explicit review. Review queued attachments in the owning client. The terminal follows the reviewed receipts without submitting duplicate messages.

A classic owner may offer only a mounted list, generation-bound steering and interruption, and replacement of a waiting text message. Replacement appends the changed message at the end and requires confirmation. The terminal refuses operations the owner cannot safely scope. Connected prompts never expand local workspace references.

## Local GGUF chat

The [local server](LocalTerminal.md) has one serving slot. Idle `/q TEXT` uses that same chat when no draft is pending. Active queue additions and steering are unavailable. `/stop` interrupts the reply while keeping the selected server available. `/quit` or `/exit` shuts down the server.
