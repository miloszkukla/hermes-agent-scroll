# Attend an isolated Codex session in the terminal

Use a trusted static Codex CLI executable and an interactive Linux terminal. Enter its absolute path for **each** operation. The launcher also requires a trusted installation of `/usr/bin/bwrap`. Choose the same Hermes profile for the account and for chat.

```sh
hermes-dotnet --profile research codex status --executable /absolute/path/to/codex
hermes-dotnet --profile research codex login --executable /absolute/path/to/codex
hermes-dotnet --profile research codex chat --executable /absolute/path/to/codex --model MODEL_ID
hermes-dotnet --profile research codex logout --executable /absolute/path/to/codex
```

Replace the example executable and model ID. Use a model available to the signed-in account. Only `chat` takes a model. Its ID starts with a letter or digit and contains at most 128 ASCII letters, digits, periods, underscores or hyphens. The command rejects sensitive identifiers. Use `--home` when you need an explicit native profile root.

## Review and sign in

1. Read the operation, profile, model if applicable, executable path, SHA-256 digest and private state directory. Review the network and account permissions. Run only a binary you trust. Even a status check launches the selected executable and requires a separate approval.
2. Type the fresh confirmation displayed on the temporary screen. Enter alone declines. The decision expires after two minutes. Enlarge the terminal and retry if the whole review does not fit. Keep the terminal in the foreground without resizing it during review.
3. For login, open the displayed OpenAI device verification page yourself in a trusted browser. Enter the one-time code **in the browser**. Never share it or paste it into chat. Press Ctrl+C to cancel. Hermes clears the temporary view when login finishes or stops.
4. Check `codex status` in the same profile. It reports only whether the isolated account is signed in. Logout affects this profile's Codex state. Both status and logout remain available while new work is paused.

Use a private terminal with alternate-screen support. Screen recordings, terminal logging and screen sharing can capture one-time information. The commands require foreground terminal input, output and diagnostics. Redirection, startup messages, `--yes`, provider overrides, queued prompts and model defaults from another route cannot authorize an operation. The launcher uses a dedicated Codex home. It does not import credentials from another CLI installation. Hermes leaves the profile's default provider unchanged.

## Chat

A successful launch opens a **fresh** thread. Type at the `codex` prompt. Send direct text up to 128 KiB in UTF-8. Each accepted turn sends the new message to the selected Codex account. Account limits and charges may apply.

| Control | Effect |
| --- | --- |
| `/help` | Show the available controls locally |
| `/stop` | Interrupt an active reply and end this thread |
| `/quit` | End the thread, interrupting a reply if needed |
| Ctrl+C | Cancel the current operation |

Hermes rejects other leading-slash input, including a doubled slash. The chat has no file expansion, attachments, skill invocation, external tools, side questions, history recall, model switching or queued turns. Bracketed paste is ignored. Wait for the next prompt before entering a new message.

Hermes keeps a local transcript of direct messages and confirmed assistant replies. Device sign-in data, launch challenges and terminal input history are separate from that transcript. A message accepted by the host just before an interruption can remain without a confirmed answer. Check the conversation before deciding to send anything again. An error, a lost account or a stopped process ends the thread. There is no automatic resend, model fallback or app-server thread resume. A later `codex chat` starts fresh.

## Verification coverage

The [terminal tests](../tests/Hermes.Cli.Tests/CodexCommandsTests.cs) use synthetic account, keyboard and chat fixtures. They exercise argument rejection, approval boundaries, temporary screen cleanup, cancellation, active turn controls and end-of-session behavior. No live sign-in or provider is needed for these tests.
