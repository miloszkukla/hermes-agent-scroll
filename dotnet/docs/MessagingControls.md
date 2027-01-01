# Messaging controls

These controls apply to the [messaging host](Messaging.md). Each preference belongs to one platform, bot account, sender, chat and thread or topic. Changing conversations with `/new`, `/resume` or `/branch` keeps those preferences. Another participant in the room has separate settings.

Send a command as its own text message. Use `!` in place of `/` if the platform reserves slash commands. The configured allowlists and room addressing rules still apply. In Telegram groups, use `/mute@YourBot 30m` or `@YourBot /mute 30m`. Matrix rooms require a mention. A voice caption or transcription cannot run a command.

## Launch and identity

`/start` and `!start` are silent platform pings, including when a launch payload follows. The journal keeps a receipt and drops the payload. The host does not create, reset or interrupt a conversation. Use `/help` for the command list.

`/whoami` reports the platform, direct or shared scope, whether a thread is in use, and the sender's available chat commands. A direct reply includes the sender's own ID when it can be displayed safely. A room reply hides that ID. The command grants no operator privileges and never lists other users, credentials or profile paths.

## Mute your messages

| Command | Result |
| --- | --- |
| `/mute` | Toggle your mute. Repeating the same delivery does not toggle it twice. |
| `/mute on` | Mute indefinitely. |
| `/mute 15`, `/mute 30m`, `/mute 2 hours`, `/mute 1d` | Replace your current mute with a timed one. A positive integer alone means minutes. |
| `/mute status`, `/mute ?` | Check the current setting and approximate remaining time. |
| `/unmute`, `/mute off` | Resume accepting new messages. |

The host decides when it accepts the event, using its own clock. Previously accepted turns, waiting messages and prepared replies stay in order. A mute takes effect immediately even if its acknowledgement waits behind an active turn. Muted ordinary messages receive no answer. The journal records the receipt without the message body or voice reference. No file lookup, audio download, transcription, conversation creation or inference runs for them. Expiry, unmuting, redelivery and restart never replay them.

Recognized commands remain available. **Explicit `/retry` and `/compress` can still make billable requests.** Unrecognized slash or bang text that would otherwise become a model prompt stays muted. Use `/stop` to stop your current turn and clear queued work on this route. A mute has no effect on other senders or scheduled report delivery.

## Reply footer

The footer starts off. Use `/footer` to toggle it, `/footer on` or `/footer off` to set it, and `/footer status` or `/footer ?` to inspect it. The switches also accept `enable`, `true`, `1` and `disable`, `false`, `0`.

The setting at admission follows each ordinary message and explicit retry through the queue. A footer is added to the outgoing answer before the adapter splits it for delivery. It is absent from the model's conversation history. The line shows the [selected public alias](Messaging.md#model-choices) or `default`, plus elapsed reply time in seconds. It describes the selected route. It does not identify a deployment behind a provider. The timer excludes queueing, voice transcription and platform delivery.

```text
Selected model · fast · 1.4s
```

Everyone who can see the reply can see that alias. The footer omits provider IDs, account details, paths, credentials and context counts. Help, status, mute acknowledgements, stop messages and operator pause notices have no footer.

## Restarts and permissions

A preference change, its receipt and its queued acknowledgement commit together. The host checks sender and room permissions again before delivery. A failed or uncertain send is never automatically repeated. Inspect the preference if its acknowledgement was lost.

During an [operator pause](Messaging.md#operator-pause), `/whoami`, `/mute status` and `/footer status` remain readable. Write commands receive the normal pause notice and require a fresh request after service resumes. Muted ordinary messages remain silent. No messaging command can lift an operator pause.

## Main-branch compatibility

The pinned [idle](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/gateway/run_inbound.py#L982-L984) and [busy](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/gateway/run_busy.py#L1428-L1432) handlers both consume a recognized `/start` silently. Offline fixtures exercised bare and payload forms with Telegram, Discord, Slack, Matrix, Mattermost, Signal, WhatsApp and email sources. The platform must deliver the command to the bot first. Native email preserves a leading command in the authenticated plain-text body even on new mail. The original email adapter may put a subject before that body.

Main's [chat mute](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/gateway/chat_mute.py) uses a shared chat key and a bare toggle for early unmute. The native host scopes that decision to each sender and thread and adds explicit off and status commands. Main's [footer command](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/gateway/slash_commands.py#L1479-L1522) can change a global setting. This port stores a scoped preference and exposes only the two display fields above.
