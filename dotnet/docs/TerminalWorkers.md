# Watch and guide delegated workers

A worker handles one task within a parent chat. The parent waits for its workers and receives their findings. Each worker can make additional model calls. Check the model, workspace, task descriptions and context in the approval before allowing a batch.

## Try it in a private chat

Open a [configured terminal](CLI.md) with a model that supports tools and with delegation and file access enabled.

```sh
hermes-dotnet chat --workspace ./project --access ask
```

1. Type `/agents watch`. Ask the parent to use `delegate_task` to have one worker inspect the build instructions and another check the test instructions.
2. Review the proposed tasks. If you approve, wait for the worker rows. Press Ctrl+T while the turn runs to show or hide changes. Type `/agents` to refresh the list.
3. Copy an exact worker ID. Type `/agents tail ID` for recent activity or `/agents steer ID Check the Linux instructions too` to queue a note. Type `/agents stop ID` to interrupt only that worker.
4. After the parent answers, use `/agents` and `/agents tail ID` to review the outcomes.

`/tasks` is an alias for `/agents`. `list` and `status` both request a snapshot. `interrupt` is an alias for `stop`. Numbers such as `#2` indicate position within a batch. Use the full case-sensitive worker ID for actions. A batch label alone has no worker control.

The live monitor shows changes during ordinary interactive turns. Updates wait while you type or review an approval. A chat switch resets the monitor. A plain terminal can request snapshots between turns. Use the interactive editor for controls while a private turn runs.

An accepted note is **queued**. A local delivery message means the worker consumed it at a model boundary. The worker may finish before consuming the note. A stop acknowledgement means cancellation was requested. Check the outcome to see how the worker finished. Notes are limited to 4,000 UTF-16 code units and 8,192 UTF-8 bytes. Keep secrets out of notes and command arguments.

## Inspect saved private outcomes

```sh
hermes-dotnet sessions list
hermes-dotnet sessions agents SESSION_ID --json
hermes-dotnet sessions agents SESSION_ID tail WORKER_ID
```

The owning process can display the latest batch’s goals and recent activity. A separate process sees stored status and, where available, a summary of completed work. The native worker history omits child conversations, private reasoning and raw tool outputs. Saved outcomes grant no control over running workers. For chats shared through the API, use the gateway commands.

## Connect to a gateway

For a native server, configure the `api` profile and set `API_SERVER_KEY` in both terminals. Start the server with an explicit project directory and enable delegation only for clients you trust to approve additional read-only model work.

```sh
hermes-dotnet serve --port 8642 --workspace ./project --allow-delegation
```

In a second terminal, start `hermes-dotnet gateway chat --port 8642`. The same `/agents` commands and Ctrl+T work on supported gateways. Use `/agents transcript ID` for a preview of the child’s visible conversation. The native server supplies at most one saved summary and keeps live goals out of the roster.

To inspect or control a running chat from another terminal, use its session ID.

```sh
hermes-dotnet gateway list --port 8642
hermes-dotnet gateway agents SESSION_ID --port 8642 --json
hermes-dotnet gateway agents SESSION_ID watch --port 8642
hermes-dotnet gateway agents SESSION_ID tail WORKER_ID --port 8642
hermes-dotnet gateway agents SESSION_ID steer WORKER_ID "Check Linux too" --port 8642
hermes-dotnet gateway agents SESSION_ID stop WORKER_ID --port 8642
hermes-dotnet gateway agents SESSION_ID transcript WORKER_ID --port 8642
```

`gateway tasks` is an alias for `gateway agents`. The [gateway connection options](CLI.md#api-gateway-messaging-and-editors) also support a selected executable, an HTTP gateway or SSH. The CLI mounts the requested parent and checks the live roster again before each control. If a command goes unconfirmed, check the worker’s status before deciding whether to retry. The CLI never automatically repeats a control. An unsupported operation stays on the selected connection and produces a diagnostic.

## Limits and command scope

- Snapshots show up to 32 rows. The live monitor emits up to 128 changes per turn. The standalone `watch` command checks once per second for up to 60 snapshots, prints changes and ends when no workers are active. Use `--json` without `watch` for a single structured report.
- A gateway tail requests up to 16 KiB from the current worker. A transcript preview requests the first 20 rows and shows up to 1,000 characters per visible user or assistant message. Other gateways can expose more detail than the native server. Treat all output as private, untrusted text.
- The interactive chat interprets these slash commands locally. A query supplied with `-q`, a prompt file or ordinary redirected input stays literal. For scripts, use the explicit `sessions agents` or `gateway agents` commands.
- `/agents pause` and `/agents resume` are unavailable. A [profile pause](TerminalPause.md) affects new work across that profile. To stop only one worker, use `/agents stop ID`.
