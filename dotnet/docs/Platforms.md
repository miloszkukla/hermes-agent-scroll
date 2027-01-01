# Check messaging connections

Use `/platforms` in a private local chat to check the messaging host for the selected profile. You can also run the command from a second local terminal while [messaging](Messaging.md) is running. Use the same profile and home directory as the host.

```console
hermes-dotnet -p bridge platforms list
hermes-dotnet -p bridge platforms --json
hermes-dotnet -p bridge platforms pause telegram
hermes-dotnet -p bridge platforms resume telegram
```

In a private chat, type `/platforms` or `/platforms list`, followed by `/platforms pause telegram` or `/platforms resume telegram` as needed. The retired names `/platform` and `/gateway` point to the current command. The separate `hermes-dotnet gateway` CLI remains available.

Names are case insensitive. The supported names are `telegram`, `discord`, `slack`, `matrix`, `mattermost`, `signal`, `whatsapp` and `email`.

| State | Meaning | Available action |
| --- | --- | --- |
| Configured | No live host was detected. The viewing process has local settings for this adapter. | Start messaging after checking its configuration. |
| Connecting | Authentication or the first listener exchange is in progress. | Wait for the next update. |
| Connected | The listener has completed a handshake or received a valid poll response. | None. A future outage may take a poll or timeout to detect. |
| Retrying | A transport attempt failed. The host is waiting to reconnect, or a retry has just been requested. | Pause the next attempt. |
| Paused | An operator stopped new reconnect attempts for this adapter. | Resume to clear the retry count and request an immediate attempt. |
| Failed | The listener rejected its credentials, permissions or configuration. | Correct the settings and restart the host. |

A retry request does not guarantee a connection. Check `/platforms` again for the current result. The native host uses its existing retry delay, starting at two seconds and backing off to one minute. After a configuration failure, that adapter drains admitted work while other adapters continue. If every listener fails permanently, the host exits after its workers finish.

![A local test host with Telegram retrying and Slack still connected](images/messaging-platforms.png)

## What a pause changes

A reconnect pause lasts for the current messaging run. It affects one adapter only. It leaves existing connections, admitted model turns, deliveries and other adapters alone. The receipt journal continues to suppress duplicate incoming events and uncertain deliveries. Resuming never resends an earlier reply. New events from a service may arrive after the next successful reconnect.

Use the separate profile-wide `/pause` control to prevent new model work. Resuming a platform does not reopen a paused profile or change sender permissions.

## Review and privacy

- Each change requires fresh confirmation from a local operator. The terminal checks the selected profile, the current host and the specific retry cycle again at confirmation. If the state changed, list it again before making a new decision.
- The CLI supports JSON for reads. Redirected input, `--yes` alone, queued prompts and connected gateway chats cannot approve changes. Sending these commands to a messaging bot cannot read local connection state or change it.
- A live local host reports a fixed set of platform names, states and attempt counts. Status output omits private endpoints, bot and account identifiers, credentials and raw transport errors. If the local owner cannot be verified, the command reports status unavailable. A missing reply can leave the outcome uncertain. Refresh before deciding whether to repeat the action.
- The control link lives on the same machine and operating-system account. Protect the profile directory as private. It contains a temporary owner marker and a lock for the current messaging run. A local pipe uses fresh challenges and signed replies bound to that profile and run. The temporary marker alone cannot sign a replacement reply. A restart retires earlier reviews and begins with new retry state.

## Main-branch behavior

The reference implementation in `gateway/slash_commands.py` and `gateway/run_shutdown.py` lists adapters and pauses or resumes entries in the reconnect queue. The native port preserves the queue-only scope and manual retry reset. Main accepts changes through its messaging gateway. This port reserves that authority for a local operator and exposes a private cross-process view to the CLI and desktop. It supports the eight native adapters above.
