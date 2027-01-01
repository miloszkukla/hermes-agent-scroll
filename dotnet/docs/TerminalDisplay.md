# Message times and the terminal status bar

At the idle prompt in a private, connected or local GGUF chat, try the following commands.

```console
/ts on
/sb indicator unicode
/sb battery status
/statusbar status
```

| Command | Effect |
| --- | --- |
| `/timestamps` or `/ts` | Toggle local message times. Use `on`, `off` or `status` for a specific action. |
| `/statusbar` or `/sb` | Toggle the bar for this terminal. `on`, `off` and `status` also work. |
| `/sb indicator` | Show the current busy mark. Choose `ascii`, `emoji`, `kaomoji` or `unicode` to change it. |
| `/sb battery` | Toggle the local battery reading. `on` and `off` set it explicitly. `status` and `show` check the reading without changing the preference. |

The bar starts on. Terminal timestamps and battery readings start off. The default busy mark is `kaomoji`. In private and local GGUF chats, Hermes saves the timestamp choice, indicator style, battery flag and any [terminal skin](TerminalSkins.md) in the selected profile’s `display.json`. A missing timestamp choice leaves each client free to use its own default. A damaged or unreadable preferences file leaves chat usable with defaults. Hermes reports the error and leaves that file alone.

In a connected chat these choices last only for this terminal. Display commands do not change the connected owner’s profile or send requests to it.

## Which time is shown

With timestamps enabled, `user [14:08]` marks acceptance of the live prompt. The assistant label uses the time the first answer text appears. A streamed response gets one label at its start. With `--no-stream` the label appears with the completed response. All times use the terminal machine’s local clock and a 24-hour format.

When a transcript is reopened or shown with private `/history`, the label comes from each saved user or assistant message. A message without a usable stored time keeps its plain role label. History can differ from live display if streaming crossed a minute boundary, the owner’s clock differed or the local time zone changed. The labels stay out of request text, saved message content and machine-readable output.

## What fits beside the prompt

The full editor shows a single line above the idle input. It can include the model, context window, queued work, attachment count, local battery and last reported input tokens. Run `/context` in a supported chat for a breakdown. The bar can then show usage as `ctx ~630/8192`, with `~` marking an estimate. A new usage report replaces that snapshot. `last in` counts provider input tokens for the last report. Connected owners may omit model, context and token information. `check /q` prompts you to inspect the owner’s current queue.

The line fits the terminal width up to 140 cells. Narrow terminals show fewer fields. Hermes hides it below 13 columns or four rows, as well as during approval, editing of held messages and command selection. A busy mark appears once when a turn starts with the bar enabled. The bar follows the selected terminal skin. The native terminal has no animated spinner or configurable field order or position. `TERM=dumb` supports the text commands and timestamps without drawing the bar.

Battery information comes from the first available system battery in Linux power supply data or from Windows system power status. Hermes can reuse a reading for 30 seconds. `/sb battery status` refreshes it. Missing hardware, inaccessible readings and unsupported platforms such as macOS produce `Local battery unavailable`. The bar omits that field. No helper program runs.

Use the `/sb` subcommands for battery and indicator settings. The terminal does not provide separate `/battery` and `/indicator` commands. Unknown display options show usage. Type changes at the idle prompt. During a response they cannot change settings or steer the model. Pasted or queued literal text stays message text. Redirected and JSON output retain their ordinary formats. See [the command picker](TerminalPalette.md) and [the terminal guide](CLI.md).
