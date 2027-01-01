# Background tasks and reviews in terminal chat

Open a [private chat](CLI.md) in the project you want to inspect.

```sh
hermes-dotnet chat --workspace ./project --access ask
```

Type a task at the chat prompt or while a reply is arriving in the interactive editor.

```text
/bg Find the tests covering the cache refresh button.
/bg --list
/review Check whether the last answer accounted for stale cache entries.
```

Read the permission prompt before answering `y`. Every task has its own approval, even with `--yes`. An accepted task gets an ID. Continue the conversation while you wait. A finding appears separately in the terminal and stays out of the main prompt. The editor redraws unfinished text and waits until any open approval or clarification has closed before showing a result.

| Command | Effect |
| --- | --- |
| `/bg TEXT` or `/background TEXT` | Start an independent task using the text you typed. |
| `/bg -- TEXT` | Pass text beginning with `--` literally. For example, `/bg -- --list` asks about `--list`. |
| `/review [FOCUS]` | Ask the reviewer to check the recent saved conversation, optionally focusing on one issue. |
| `/bg --list` | Show task IDs and status for this chat. |
| `/bg --show ID` | Show one receipt and its available finding. Copy the full ID from the list. |
| `/bg --stop ID` | Request cancellation of that task only, subject to the owner limits below. |

## Private chats

**Check the destination, model, directory and tool access before approving.** The workspace follows normal chat selection and may be the directory where you started the terminal. With file access enabled, a task can read and search the live project. File contents can reach the provider. Native jobs cannot edit files, run programs or call network tools. Use `--chat-only` for a tool-free conversation.

A task can start in a fresh chat. A review needs saved conversation text. The private approval shows the task or the bounded review evidence. A review uses at most ten recent visible user and assistant messages. Older passages and an answer still being generated can be absent. Provider charges may apply. Each native job has up to six model requests and five minutes.

- The terminal leaves pending files, skills, [queued input](TerminalQueue.md) and drafts in place. Use [reviewed file references](TerminalReferences.md) in the main turn. Background prompts accept plain text up to 4,000 UTF-16 code units and 8,192 UTF-8 bytes. Remove credentials, hidden characters and file or folder directives.
- Up to two tasks can be active per chat and four per host, including approvals in progress. The profile keeps active receipts and up to 50 finished jobs per chat. Successful receipts can include a redacted finding. Treat findings as private and verify them before acting.
- `/stop` and Ctrl+C during the foreground reply target that turn. Use `/bg --stop ID` to stop one running background job in the current private chat, including a job started by a different local client. Work already performed can still incur charges. See [cancellation across clients](SideJobs.md).
- Switching chats detaches live notices. Resume the private chat and use `/bg --list` to inspect receipts. Exiting the host stops local work. An interrupted job never restarts automatically.

Plain terminals accept these commands between turns. Managed local GGUF chats have a single serving slot and do not support background work. Redirected interactive scripts cannot grant approval. A command-line query such as `-q "/bg list tests"` is ordinary main-turn text.

## Connected chats

Run `hermes-dotnet gateway chat --resume SESSION_ID` with a [configured connection](CLI.md#api-gateway-messaging-and-editors). Confirm the displayed endpoint, profile, session and workspace for each job. The gateway chooses the model.

**Native gateway.** The owner must opt in with `serve --workspace DIR --allow-background` or `gateway run --workspace DIR --allow-background`. This requires local project file access. The native owner can read and search the approved project and can share recent saved text with its reviewer. It allows one active task per chat and four per host. Only the requesting subscription receives the result. A stop request targets that subscription’s admitted task.

**Original Python gateway.** An approved task may use the owner’s tools, edit files, execute commands and save a separate conversation. Other viewers can receive its result. `/bg --stop ID` only stops waiting in this terminal. The operator cannot cancel the remote task through this command. `/review` requires an owner advertising native review support.

Connected lists and findings cover only jobs observed by this terminal in this connection. The terminal keeps at most 20 finished results in memory. Disconnecting can lose a reply while the owner continues. A missing acknowledgment or answer never triggers a retry or a fallback to a local model. Use [`/btw`](TerminalSideQuestions.md) for a separate short question about the current conversation.
