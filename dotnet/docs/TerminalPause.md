# Pause new work from the terminal

Use `pause` when you need time to inspect a [local profile](CLI.md). Running turns can finish. A pause survives a restart and each client checks it before starting new work. To interrupt a running terminal turn, use Ctrl+C.

```sh
hermes-dotnet -p research pause --reason "Reviewing the workspace"
hermes-dotnet -p research pause status --json
hermes-dotnet -p research resume
```

These commands work even when profile settings or chat history cannot load. Use the same `--home ROOT` and `-p PROFILE` as the running client. The default profile is `default`. A separately launched API service normally uses `api`.

## Choose the scope

| Command | Effect |
| --- | --- |
| `pause [--reason TEXT]` | Hold new work for the selected profile. |
| `pause --all [--reason TEXT]` | Hold new work for every profile under the same home. |
| `resume` | Clear the selected profile’s pause. |
| `resume --all` | Clear only the home-wide pause. |
| `pause status` | Check both scopes for this profile without changing either. |

Both pauses must be clear before new work starts. A profile pause uses `profiles/NAME/ESTOP` inside the home. A home-wide pause uses `ESTOP` at the root. Even an empty or unreadable marker holds work. Use the commands to change these files.

Local `status` and `pause status` accept `--json`. Check `paused`, `profilePaused` and `globalPaused`. The optional `reason` and `engagedAt` describe the selected profile’s pause first, when available. Choose a brief reason without secrets or control characters, up to 300 Unicode characters. An operator can read it in local status and the marker file. Shell history may also retain the command.

## Keep a prompt while paused

Type `/pause`, `/pause Reviewing changes` or `/pause status` in a private local chat. You can also type `/pause` while a normal native turn runs in the interactive editor. For a plain terminal, a running local model or a pending tool confirmation, use another terminal to issue the operator command.

`/pause off` lifts only the profile pause. The exact words `resume`, `stop` and `disengage` after `/pause` do the same. **`/resume ID` still switches conversations.**

Hermes keeps one held prompt in the current terminal. Resuming never sends it. Type `/draft` to retry with staged files and skills. Typed [workspace references](TerminalReferences.md) need a fresh preview and approval. A held [rewind](TerminalRewind.md) reopens the editor before submission. Resolve held input before changing private chats, folders or models. Use `/draft discard` to drop it. A replacement message or leaving the terminal clears the held prompt.

A [local GGUF chat](LocalTerminal.md) also supports `/pause` and `/draft`. A pause prevents new launches and messages. An active server stays available until you quit.

## Scripts and connected clients

One-shot queries return a failed result while paused. Batch checks each prompt separately and reports held rows as errors. Retry those rows explicitly. Trajectory generation preserves completed shards for `--resume`. Dry runs remain available.

Redirected input, ACP editor prompts and gateway chats cannot change the local pause. Local operator reasons stay out of blocked batch and editor responses. Interactive gateway chat rejects `/pause` locally before sending any text to the gateway.
