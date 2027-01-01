# Messaging

Run automatic replies from the desktop app or .NET CLI for Telegram, Discord, Slack, Matrix, Mattermost, Signal, WhatsApp or email. The host opens outbound connections. Signal and WhatsApp need a separate local service. The model provider configured for your chosen profile receives authorized prompts and conversation history. Plan for its usage charges.

## Start with one private chat

1. Configure a model for a dedicated profile named `bridge`. In the desktop app, choose that profile and verify the model with a normal chat. You can also use `hermes-dotnet -p bridge setup --provider NAME --model ID`. Make any required provider key available to the CLI process.
2. Set up a bot or connect an existing local bridge using one of the platform guides below. Supply any token through a secret manager or the process environment. Start with your own human account as the only allowed sender.
3. From the solution directory, run `dotnet run --project src/Hermes.Cli -- -p bridge messaging status`. It validates local settings and prints platform names. It does not authenticate or contact a bot service.
4. Open **Messaging bots** in the desktop app, review the selected profile and provider, then choose **Start bots**. To use the CLI, run `dotnet run --project src/Hermes.Cli -- -p bridge messaging run` or `hermes-dotnet -p bridge messaging run`. Wait for the connection message, then send `!status` and a short question. Stop with **Stop bots** or Ctrl+C. Run only one host for the profile.

For example, the following Bash session supplies a Telegram token without storing its value in shell history. Replace `123456789` with your Telegram user ID.

```bash
read -r -s -p 'Telegram bot token ' TELEGRAM_BOT_TOKEN
printf '\n'
export TELEGRAM_BOT_TOKEN
export TELEGRAM_ALLOWED_USERS='123456789'
dotnet run --project src/Hermes.Cli -- -p bridge messaging status
dotnet run --project src/Hermes.Cli -- -p bridge messaging run
unset TELEGRAM_BOT_TOKEN
```

Set the environment variables for the process that launches the desktop app or CLI. Restart it after editing allowlists or rotating credentials. A nonempty platform token enables the first five services below. Signal uses `SIGNAL_HTTP_URL`, WhatsApp uses `WHATSAPP_ENABLED=true` and email uses `EMAIL_ENABLED=true`. Unset the enabling variable for services you do not intend to run. Missing sender lists, wildcard IDs and malformed settings stop startup. Keep credentials out of command arguments, screenshots, source files and verbose protocol traces. Telegram includes its token in the request path.

## Access and platform settings

Separate exact IDs with commas. Sender permission is always required. Direct chats are available to listed senders. A shared channel also needs its own allowlist entry and a bot mention on each message. Matrix requires both checks in every room. Leave optional channel variables unset to disable group access. Everyone in a shared room may be able to read a reply.

| Platform | Required variables | Optional variables |
| --- | --- | --- |
| Telegram | `TELEGRAM_BOT_TOKEN`, `TELEGRAM_ALLOWED_USERS` | `TELEGRAM_ALLOWED_CHANNELS`, `TELEGRAM_TRANSCRIBE_VOICE` |
| Discord | `DISCORD_BOT_TOKEN`, `DISCORD_ALLOWED_USERS` | `DISCORD_ALLOWED_CHANNELS` |
| Slack | `SLACK_BOT_TOKEN`, `SLACK_APP_TOKEN`, `SLACK_ALLOWED_USERS` | `SLACK_ALLOWED_CHANNELS` |
| Matrix | `MATRIX_HOMESERVER`, `MATRIX_ACCESS_TOKEN`, `MATRIX_ALLOWED_USERS`, `MATRIX_ALLOWED_ROOMS` | `MATRIX_E2EE_MODE=off` |
| Mattermost | `MATTERMOST_URL`, `MATTERMOST_TOKEN`, `MATTERMOST_ALLOWED_USERS` | `MATTERMOST_ALLOWED_CHANNELS`, `MATTERMOST_REPLY_MODE` |
| Signal | `SIGNAL_HTTP_URL`, `SIGNAL_ACCOUNT`, `SIGNAL_ALLOWED_USERS` | `SIGNAL_ACCOUNT_UUID`, `SIGNAL_GROUP_ALLOWED_USERS` |
| WhatsApp | `WHATSAPP_ENABLED=true`, `WHATSAPP_BRIDGE_URL`, `WHATSAPP_SESSION_PATH`, `HERMES_WHATSAPP_BRIDGE_TOKEN`, `WHATSAPP_ALLOWED_USERS` | `WHATSAPP_MODE=bot`, `WHATSAPP_DM_POLICY`, `WHATSAPP_GROUP_POLICY`, `WHATSAPP_GROUP_ALLOWED_USERS` |
| Email | `EMAIL_ENABLED=true`, `EMAIL_ADDRESS`, `EMAIL_PASSWORD`, `EMAIL_IMAP_HOST`, `EMAIL_SMTP_HOST`, `EMAIL_AUTHSERV_ID`, `EMAIL_ALLOWED_USERS` | `EMAIL_IMAP_PORT`, `EMAIL_IMAP_SECURITY`, `EMAIL_SMTP_PORT`, `EMAIL_SMTP_SECURITY`, `EMAIL_POLL_INTERVAL` |

### Telegram

Create a bot with BotFather. Sender IDs are positive integers. Group and supergroup IDs are negative integers. Group prompts start with `@YourBot` or a command such as `/status@YourBot`. Forum topics have separate histories. The adapter uses [Bot API long polling](https://core.telegram.org/bots/api#getupdates), so remove any existing webhook for this bot and stop other pollers before connecting.

#### Incoming voice notes

Voice notes are off by default. To enable them, configure [voice-note transcription](Speech.md) in the bot profile's **Settings → Voice**, supply the selected speech credential if required and set `TELEGRAM_TRANSCRIBE_VOICE=true` in the launching environment. Restart the app or run `hermes-dotnet -p bridge messaging status` to validate the configuration. An absent profile route or missing named credential blocks startup when voice notes are enabled. To turn the feature off, unset the variable and restart.

**Enabling this option authorizes automatic transcription.** Each accepted recording goes to the profile's transcription service. The chat model receives the caption, transcript and chat history. Both services may charge for use. The bot replies with text in the original chat or topic. A spoken `/new` or `/status` is treated as part of the prompt. Type commands separately.

Only allowlisted senders can submit Telegram `voice` messages. In groups, the chat must also be listed and the caption must address the bot, for example `@YourBot`. A spoken mention alone cannot trigger a download. The host checks permissions and duplicate receipts before requesting a file. It accepts cloud Bot API voice paths for Ogg, Opus, MP3 and M4A up to 20 MiB. Ordinary audio attachments, video notes and documents are ignored.

The pending journal entry contains file identifiers and a fingerprint of the transcription settings. Hermes processes audio in memory. Transcripts become part of the conversation history. After a restart, the host skips queued notes if voice is disabled, access is revoked or the transcription settings have changed. If a download or transcription fails after admission, the bot asks the sender to use text and skips the model call.

### Discord

Install a bot with permission to view and send messages in the intended channels. Use numeric user and channel IDs. For a thread, allow its own channel ID and grant permission to send in threads. Use a bot mention in a server channel. The [Discord Gateway](https://docs.discord.com/developers/events/gateway) adapter requests guild and direct message events and uses the content available in mentions and direct messages. It does not request the privileged message content intent.

### Slack

Enable [Socket Mode](https://docs.slack.dev/apis/events-api/using-socket-mode/) and create an [app-level token with `connections:write`](https://docs.slack.dev/reference/methods/apps.connections.open/). Set `SLACK_APP_TOKEN` to that token and `SLACK_BOT_TOKEN` to the installed bot token. Grant `im:history` and subscribe to `message.im` for direct messages. For channels, grant `app_mentions:read`, subscribe to `app_mention` and invite the bot. Grant [`chat:write`](https://docs.slack.dev/reference/methods/chat.postMessage/) for replies. Reinstall the app after scope changes. Use member IDs beginning with `U` or `W` and channel IDs beginning with `C` or `G`. Channel replies stay in the originating thread. Events from other workspaces are ignored.

### Matrix

Use the HTTPS homeserver base URL and a dedicated account access token. Join the intended room through a Matrix client first. Use full IDs such as `@alice:example.test` and `!room:example.test`. Room aliases are unsupported. Include a client-generated mention or begin the message with the bot's full ID followed by a space. The first [sync](https://spec.matrix.org/latest/client-server-api/#get_matrixclientv3sync) establishes a baseline without responding to earlier history. Later syncs resume from a stored cursor. If the homeserver limits a timeline, some older messages may be missing.

Only unencrypted rooms are supported. The adapter refuses requests for encrypted operation and checks room encryption state before accepting text and before each [reply](https://spec.matrix.org/latest/client-server-api/#put_matrixclientv3roomsroomidsendeventtypetxnid). It skips rooms whose plaintext status cannot be established. It sends `m.notice` replies and ignores notices, edits and its own messages. List only human accounts because Matrix has no universal bot identity flag.

### Mattermost

Set `MATTERMOST_URL` to the HTTPS server base URL, including any deployment prefix. Use a bot account token. The adapter uses [Mattermost API v4](https://docs.mattermost.com/api/reference/mattermost-api) and requires WebSocket upgrades through any reverse proxy. Use 26-character lowercase alphanumeric account and channel IDs. Grant the bot access to read user profiles and post in the selected channels. Start group prompts with `@botname`. Existing thread roots are preserved. Set `MATTERMOST_REPLY_MODE=thread` to start a thread for each top-level channel request. The default is `off`.

### Email

Use a dedicated mailbox that supports authenticated IMAP and SMTP with a shared username and password or app password. The username is the full mailbox address. OAuth-only accounts are unsupported. **Starting the bot authorizes automatic replies to accepted mail.** Its model provider receives the accepted plain text and may also receive the subject and quoted history.

Ask your provider for the exact identifier its receiving server prepends to `Authentication-Results`. Set `EMAIL_AUTHSERV_ID` to that identifier. The receiving server must remove untrusted inbound results claiming the same identifier, as described in [RFC 8601](https://www.rfc-editor.org/rfc/rfc8601.html#section-5). Leave email disabled if you cannot establish that trust. Domain authentication alone cannot prove which person sent a message. Allow only addresses on domains that enforce sender identity.

Replace the example addresses and DNS names with your own. The final command validates local settings without connecting.

```bash
export EMAIL_ENABLED=true EMAIL_ADDRESS='hermes@bot.test'
export EMAIL_IMAP_HOST='imap.bot.test' EMAIL_SMTP_HOST='smtp.bot.test'
export EMAIL_AUTHSERV_ID='mx.trusted.test'
export EMAIL_ALLOWED_USERS='owner@example.com'
read -r -s -p 'Mailbox app password ' EMAIL_PASSWORD
printf '\n'
export EMAIL_PASSWORD
hermes-dotnet -p bridge messaging status
```

MailKit verifies server certificates and requires TLS 1.2 or newer. IMAP defaults to implicit TLS on port 993. SMTP defaults to mandatory STARTTLS on port 587 and uses implicit TLS when you select port 465. For other ports, set the corresponding security variable to `tls` for implicit TLS or `starttls` for a mandatory upgrade. These protect the [connections to your mail provider](https://www.rfc-editor.org/rfc/rfc8314.html). They do not provide end-to-end encryption.

The host polls the read-only INBOX every 15 seconds by default. Set `EMAIL_POLL_INTERVAL` to 5–3600 seconds. A new mailbox or a change to the server's UID validity starts at the next new message. Existing mail is skipped. Subsequent runs resume from the saved cursor. Only unread mail is eligible and Hermes leaves read flags untouched.

Use a single direct recipient, the configured account. The sender must be a full address from `EMAIL_ALLOWED_USERS`. Address matching folds ASCII case. A different `Sender` or `Reply-To`, additional recipients, list messages, automatic responses and mail from the bot are ignored. Only the first authentication result header counts. It must come from the pinned service. Hermes requires a DMARC pass for the exact sender domain. If the service omits DMARC, a DKIM pass for the exact domain or an SPF pass for the full sender address also qualifies.

Headers are checked before fetching a full message and checked again afterward. The limits are 64 KiB of headers, 1 MiB for the entire message, a 256-character subject and 50,000 characters for the prompt. Hermes uses the first inline plain-text part. It ignores attachments and HTML-only mail. Send a command such as `!status` alone in the body, without a signature or quoted reply.

Each new `Message-ID` starts a separate conversation unless `References` or `In-Reply-To` identifies an existing thread for that account and sender. Matching subjects never merge chats. Conflicting references and duplicate message IDs are ignored. Replies go only to the approved sender, carry [automatic reply markers](https://www.rfc-editor.org/rfc/rfc3834.html#section-5) and stay in the thread. Answers longer than 50,000 characters are shortened to one email. An unconfirmed SMTP submission is never retried automatically.

## Existing local bridges

The CLI connects to services you operate on the same machine. It never starts a bridge, pairs a device, scans for listeners or reads a pairing directory. Use a dedicated bot account. Keep each service bound to loopback on a trusted host. The only accepted addresses are HTTP URLs with an explicit port and host `127.0.0.1`, `[::1]` or `localhost`. The client maps `localhost` to `127.0.0.1`, bypasses proxies and refuses redirects. Do not include credentials, subpaths, query strings or fragments.

The local services decrypt messages before the CLI receives them. Authorized prompts leave the messaging service's encrypted conversation when the CLI passes them to the model. The CLI ignores upstream allow-all flags and cannot approve new users through pairing.

### Signal

Use an existing [signal-cli HTTP daemon](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/apps/docs/content/en/user-guide/messaging/signal.md) for a dedicated number. Its HTTP API does not authenticate the CLI. Replace both example numbers with the bot's own E.164 number and an allowed sender's number. A sender UUID in standard dashed form also works.

```bash
export SIGNAL_HTTP_URL='http://127.0.0.1:8080'
export SIGNAL_ACCOUNT='+15551234567'
export SIGNAL_ALLOWED_USERS='+15550000001'
hermes-dotnet -p bridge messaging status
```

For group access put raw group IDs in `SIGNAL_GROUP_ALLOWED_USERS`. Include the bot in the message's mentions or type `@+15551234567` with the bot number. Set `SIGNAL_ACCOUNT_UUID` to the bot's own UUID for mentions that omit its number. The adapter ignores outgoing sync events, Note to Self, stories, edits and view-once messages.

The CLI checks `/api/v1/check`, reads server-sent events from `/api/v1/events` for the configured account and sends text through `/api/v1/rpc`. It supplies `Last-Event-ID` when reconnecting in the same process after a complete event. The daemon determines whether it can replay missed events.

### WhatsApp

Connect one already paired [Hermes Baileys bridge](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/apps/docs/content/en/user-guide/messaging/whatsapp.md) running in bot mode. The native CLI uses `WHATSAPP_BRIDGE_URL` for that listener's address and `WHATSAPP_SESSION_PATH` for the absolute session directory the listener reports in `/health`. Use a distinct profile and session directory for each paired account. The bridge and CLI need the same session token. Provide it through a secret manager or enter it privately as below. The CLI verifies the bridge's [challenge response](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/scripts/whatsapp-bridge/bridge_auth.js) before sending the bearer token and rechecks session identity and health before polling or replying.

```bash
export WHATSAPP_ENABLED=true WHATSAPP_MODE=bot
export WHATSAPP_BRIDGE_URL='http://127.0.0.1:3000'
export WHATSAPP_SESSION_PATH='/absolute/path/to/paired/session'
export WHATSAPP_ALLOWED_USERS='15550000001'
read -r -s -p 'Existing bridge token ' HERMES_WHATSAPP_BRIDGE_TOKEN
printf '\n'
export HERMES_WHATSAPP_BRIDGE_TOKEN
hermes-dotnet -p bridge messaging status
```

Use phone numbers with country code or full user JIDs. An ID ending in `@lid` is distinct from a phone number with identical digits. Set `WHATSAPP_DM_POLICY=disabled` to suppress direct messages. Groups require `WHATSAPP_GROUP_POLICY=allowlist` and group JIDs such as `120363333333333@g.us` in `WHATSAPP_GROUP_ALLOWED_USERS`. The alias `WHATSAPP_GROUP_ALLOW_FROM` takes precedence in the CLI. Configure the bridge itself to forward the same senders and groups. A group participant must be in the sender list and mention the bot. Owner messages, broadcasts, media events and self-chat are ignored.

Run only one consumer of the bridge's `/messages` endpoint. Each poll drains its queue. A crash between receiving a batch and saving it to SQLite can lose messages. Long replies use multiple `/send` calls. Only the first chunk quotes the source message.

## Scheduled reports

[Routines](Routines.md) keep results local by default. You can authorize a routine to send its final text to **one named destination**. This works independently of incoming bots. No listener, incoming sender list, conversation history or Slack Socket Mode token is needed. A scheduled or manual run can disclose the model's answer, including information from any workspace you attach. Only approve recipients who should see that information.

The operator supplies a JSON array in `HERMES_REPORT_DESTINATIONS`. Each entry names a profile, an alias, a platform, a sender account and a chat. Use exact strings, including for numeric IDs. An alias starts with an ASCII letter or digit, can also contain `-` and `_`, and is at most 48 characters long. Select an alias with the same spelling and case. Within one profile aliases cannot differ only by case.

For example, replace the three Telegram IDs below with your bot ID, group ID and forum topic ID. Use the same profile name in the mapping and the CLI. This Bash example checks local configuration without sending anything.

```bash
export HERMES_REPORT_DESTINATIONS='[{"profile":"bridge","alias":"weekly","platform":"telegram","account":"500","chat":"-100123","thread":"9"}]'
export HERMES_REPORT_TELEGRAM_ALLOWED_CHATS='-100123'
read -r -s -p 'Telegram report bot token ' HERMES_REPORT_TELEGRAM_TOKEN
printf '\n'
export HERMES_REPORT_TELEGRAM_TOKEN
hermes-dotnet -p bridge routines destinations
```

Supply a dedicated report token and a comma-separated allowlist of exact chat IDs for each platform. For example, Discord uses `HERMES_REPORT_DISCORD_TOKEN` and `HERMES_REPORT_DISCORD_ALLOWED_CHATS`. Replace `DISCORD` with the uppercase platform name for the others. Never put tokens, URLs or environment variable names in the destination map. Wildcards are rejected.

| Platform | `account` | `chat` | Optional `thread` |
| --- | --- | --- | --- |
| `telegram` | Numeric bot ID before the token's first colon | Numeric private chat or negative group ID | Positive topic ID in a group |
| `discord` | Numeric bot user ID | Numeric channel or thread ID | Omit |
| `slack` | Workspace and bot user IDs such as `T123/U456` | Channel ID beginning with `C` or `G` | Parent timestamp such as `1728000000.000123` |
| `matrix` | Full user ID such as `@bot:example.test` | Joined unencrypted room ID such as `!room:example.test` | Omit |
| `mattermost` | 26-character account ID | 26-character channel ID | Root post ID |

Set `HERMES_REPORT_MATRIX_URL` or `HERMES_REPORT_MATTERMOST_URL` to the HTTPS origin of a self-hosted server such as `https://chat.example.test`. Server subpaths are unsupported for scheduled delivery. Matrix checks that the room is unencrypted before every message. The process uses one sending account per platform. Launch separate processes with distinct credentials and destination maps for separate operators. Profiles are matched by name within the active data root.

To select a recipient in the desktop app, edit the routine, choose **Deliver report** and review the address before confirming. With the CLI, replace `ROUTINE_ID` with an existing routine ID.

```bash
hermes-dotnet -p bridge routines update ROUTINE_ID --deliver weekly
```

Use `--local-only` on an update to stop sending. To keep delivery enabled, provide the same environment to the process running the scheduler. The routine stores the alias and a fingerprint that binds the profile, platform, account, chat, thread and server. Changing any of these requires selecting and approving the recipient again. You can rotate a token for the same account between runs. The sender checks the authenticated account and rechecks the destination and allowlist immediately before each part of the report.

Reports are limited to 100,000 characters, split to fit each platform. The scheduler suppresses `[SILENT]` and other [quiet-response markers](Routines.md#deliver-a-report). An empty answer fails the run. It never substitutes another destination. A timeout, missing confirmation or partial delivery leaves the outcome unconfirmed. **Check the recipient and routine history before running again.** The sender does not retry the report automatically. Future scheduled occurrences are separate runs.

## Model choices

The profile's default model handles replies unless an operator explicitly allows alternatives. To enable alternatives, set `HERMES_MESSAGING_MODELS` in the process running the bots. Use a JSON array with the exact native profile name, a public alias and a model ID already available through that profile's provider. Replace the example model IDs with your own.

```bash
export HERMES_MESSAGING_MODELS='[{"profile":"bridge","alias":"fast","model":"vendor/Small:v1"},{"profile":"bridge","alias":"careful","model":"vendor/Large:v1"}]'
hermes-dotnet -p bridge messaging status
```

The status command validates the configuration locally. It cannot verify model availability or pricing. Choose models compatible with the profile's context window, output limit and reasoning settings. **Every allowed sender on this profile can select any listed model.** Their conversation history goes to the selected model on the existing provider. Costs may vary by model.

Each entry accepts only `profile`, `alias` and `model`. Aliases have 1–48 lowercase ASCII letters, digits, hyphens or underscores and start with a letter or digit. The names `list`, `reset` and `default` are reserved. Each profile can have 16 distinct aliases. The full list accepts 256 entries and up to 65,536 characters. Model IDs may contain ASCII letters, digits, periods, hyphens, underscores, slashes and colons. They start with a letter or digit and have up to 256 characters. Do not include URLs, keys, wildcards or provider settings.

Send `!model` to see the aliases, then `!model fast` to choose one. The selection applies to subsequent replies, retries and compression for this sender, bot, chat and thread. It survives a restart. `!model reset` or `!new` restores the profile default. Model selection does not change the operator's settings or grant any tool access.

The journal stores only the alias and a fingerprint that binds it to the profile, model, protocol, provider URL and credential variable name. After removing an alias or changing its destination, restart the host. A stale selection blocks model requests until the sender chooses a current alias or resets it. Unset `HERMES_MESSAGING_MODELS` and restart to disable model selection. The sender can still reset an old selection. The menu displays public aliases only. Aliases can appear in a shared room.

## Operator pause

A pause on the bot's operator profile or on the shared data root applies to every sender served by that host. Already running model turns can finish. The host still delivers completed replies and checks the sender and channel permissions before delivery.

During a pause the host answers an authorized new prompt with a generic pause notice. It records the message receipt so a restart, a duplicate delivery or lifting the pause cannot turn that prompt into a model request. The sender must send a fresh message after service resumes. The same check applies when previously queued input reaches the front of its conversation. A voice note received during the pause skips file lookup, download and transcription. If a pause starts partway through voice processing, the host skips the remaining provider calls.

Senders can still use `!help`, `!status`, `!usage`, `!insights`, `!context` and `!compress --preview`. They can inspect the conversation title, model and style and list or search earlier conversations. `!stop` still cancels their own active turn. Retry, compression, undo, reset, branching, switching conversations and changing settings wait for a fresh request after the operator resumes service.

The pause reason stays with the operator. Messaging commands cannot change the pause. In a bot conversation, `!resume` lists conversations.

`!whoami`, `!mute status` and `!footer status` remain available during a pause. Already muted ordinary messages stay silent. A sender can change those preferences again after the operator lifts the pause.

## Telegram continuation notes

For a Telegram private chat, use [transfer controls](MessagingTransfers.md) to check the topic, request a destination and retrieve a [locally reviewed note](Transfers.md). A pull sends the full note. Acceptance starts a fresh, isolated conversation and requires a separate command. No operator credentials, old transcript or tool permissions move with it. These choices do not affect report delivery.

## Commands and persistence

Send one command per message. Each command accepts `/` in place of `!` when the messaging client passes slash commands through. **`!retry` and `!compress` can make billable model requests.** A compression preview runs locally. In shared rooms, include the required bot mention and use the same thread or forum topic as the original request.

| Commands | Effect |
| --- | --- |
| `!help`, `!commands`, `!?` | List the available chat commands. |
| `!start` | Acknowledge a platform launch silently. No conversation starts. |
| `!whoami` | Check your scope and chat commands. Sender IDs are hidden in rooms. |
| `!mute`, `!mute 30m`, `!mute status`, `!unmute` | Silence your ordinary messages here. [Commands still work](MessagingControls.md#mute-your-messages). |
| `!footer`, `!footer on`, `!footer off`, `!footer status` | Show or hide the [public model alias and reply time](MessagingControls.md#reply-footer) on your replies. |
| `!status` | Check whether this conversation has started or the host is paused. |
| `!usage` | Show recorded input and output tokens for the current conversation, including cached input and request counts when available. |
| `!insights`, `!insights 7` | Show this sender's activity across conversations in this chat and thread. The default is 30 UTC days. `!insights --days 7` is equivalent to `!insights 7`. |
| `!model`, `!model fast` | Inspect the [approved aliases](#model-choices) or choose a model. Use `!model reset` to restore the profile default. |
| `!context`, `!ctx` | Estimate the active prompt size, output reserve, available input space and automatic compression threshold. Add `all`, `full` or `details` for message counts and a token breakdown by role. |
| `!compress --preview`, `!compact --preview` | Estimate compression locally without saving changes or calling the model. |
| `!compress`, `!compress release decisions` | Summarize older context while preserving the original transcript. Optional text specifies a focus. |
| `!compress here 3`, `!compress --keep 3` | Keep the three newest user exchanges verbatim and summarize earlier turns. `here` alone keeps two exchanges. |
| `!personality` | List built-in styles and show the current selection. Use `!personality concise` to change it or `!personality none` to clear it. |
| `!undo`, `!undo 3` | Continue from before the last turn or the last three turns. A count larger than the available history returns to the beginning. |
| `!retry` | Replay the last saved user prompt on a new branch. After a successful reply, the next message follows that branch. |
| `!stop`, `!cancel` | Cancel this sender's active turn and clear earlier queued messages and unsent replies in this chat and thread. Keep the conversation for the next message. |
| `!new [name]`, `!reset [name]` | Start a new conversation here with the default model. Earlier history stays on disk. |
| `!title`, `!title Release notes` | Show or set a conversation name. A name can be set before the first prompt. |
| `!resume`, `!resume full` | List recent named chats or include untitled chats. The current conversation is marked separately. |
| `!resume 1`, `!resume Release notes`, `!resume ID` | Switch to a previous conversation in this same chat and thread. Use `!resume full 1` for the first numbered entry from the full list. |
| `!resume search Release` | Find conversations by name or ID. Select a match by ID. |
| `!branch [name]`, `!fork [name]` | Copy the current transcript and continue on the copy here. The original conversation is still available. |

### Returning to an earlier conversation

For example, send `!title Release notes` to name this chat, then `!branch Alternate wording` to explore a different draft. Send `!resume Release notes` to return to the original. These commands do not call the model. The next ordinary message uses the selected history and the current model and style. A copy starts its own usage count.

Lists show up to ten entries, most recently selected first. `!session`, `!sessions` and `!switch` are aliases for `!resume`. Use `!resume find WORD` or `!resume search WORD` for an earlier match. Search covers explicit names and IDs only. Quote names beginning with a listing word or consisting entirely of digits, for example `!resume "2027"`. If two conversations have the same name, select by ID. A number always refers to the current list, so check the list again after switching chats.

Names use one line of up to 100 characters. Mention syntax such as `@`, angle brackets and invisible formatting controls are rejected. **Conversation names and IDs in a reply are visible to everyone in the room.** The list omits prompt excerpts and automatic titles. It includes only conversations selected by this sender on this platform, bot, chat and thread. Another sender cannot switch using a copied ID. Cross-room and administrator listings are unavailable.

Branches stay in the same thread on all adapters. The optional leading `--here` flag is accepted. A new chat requested during generation cancels that turn and earlier waiting work on its route. A replayed reset cannot cancel the replacement. When messages arrive together before generation starts, the host processes them in arrival order. Stopping or resetting cannot retract delivered text or guarantee that a provider cancelled a billable request.

The private journal records selected IDs and explicit names with the queued reply. After an upgrade, each previously recorded current chat becomes available in `!resume full`. Earlier versions did not record a complete list of previous selections. Older unlinked transcripts stay on disk and are omitted from this list.

### Stops, usage and context

For example, send `/stop@YourBot` in the same Telegram group topic, or reply `@YourBot !stop` in the same Slack thread. Stop checks authorization and records the cancellation before acknowledging it. Replaying a duplicate stop cannot cancel a later turn. A provider might already have received the request and may still charge for it. Stop suppresses late replies and remaining chunks. It cannot retract text already sent or guarantee cancellation of a network request in flight.

Usage covers model requests recorded on the currently selected conversation. It excludes other chats, prior conversations, provider billing, quotas and account details. A usage reply in a shared room is visible to others in that room. Provider usage can be incomplete when a request is interrupted or a provider omits token counts.

Insights accepts 1–3,650 days ending today in UTC. It includes earlier conversations and branches within this same sender, platform, bot, chat and thread. It reports message counts, active days, longest streak, busiest UTC hour and [recorded token usage](Usage.md). The reply omits titles, prompts, tool and skill names, account details and model IDs. Copied messages count once per transcript. A branch starts with its own token counters. Private profile chats and other routes stay outside the report.

The context estimate uses the active history, including any summaries that replace older turns and the selected style. It excludes a future message you have yet to send. The detailed view reports category totals without printing prompts, instructions or answers. Provider token counts can differ.

Compression changes the history used by the next turn. It leaves the original messages and their [usage](Usage.md) on disk. For a local estimate, add `--preview`, `--dry-run` or `--dryrun`. The eventual model summary can differ from the estimate. A boundary accepts 1–100 exchanges. Try `!compress --preview here 3` first, then `!compress here 3` to apply. A focus or boundary must fit on one line within 256 characters. Unsupported options, including `--aggressive`, never trigger a model call. The reply contains counts and a result status. It omits the summary body. History stays unchanged when the selected range is too short to reduce safely.

The style is saved for this sender, bot, chat and thread, including after `!new` or a restart. Choose a preset name from `!personality`. Custom system instructions and permission changes are unsupported.

Undo and retry leave the previous transcript and its usage on disk. A branch starts its own usage count. If generation fails or you stop the retry before Hermes saves the answer, the original conversation stays selected. When Hermes queues the answer for delivery it selects the new branch, even if delivery later fails. For a Telegram voice note, retry uses the saved transcript and does not request another transcription. Neither command can retract messages already delivered to other people.

Other text goes to the model. The only supported incoming media are opt-in Telegram voice notes. Remote senders cannot execute workspace, shell or MCP tools.

A route is scoped to the platform, bot identity, sender, chat and thread. The host processes up to four independent routes concurrently per platform. Turns within a route stay in arrival order. A stop request can interrupt a pending turn immediately. The host creates a separate chat-only profile in `<profile-home>/messaging/profiles/<scope-id>`. It inherits the selected model settings. It omits the operator's workspace, personal instructions, project files and chat history.

The local SQLite journal at `<profile-home>/messaging.db` holds route mappings, event receipts, sync cursors and pending work. Treat the whole profile as private. Run one host per profile. Accepted messages are queued before acknowledgement where the transport supports it. The host rechecks permissions on restart, resumes queued work and sends replies that were ready but unsent. If the process stopped during transcription, a model call or a network send, it skips that uncertain operation to avoid duplicate calls or replies. Check the conversation before resending. Messages sent while a socket was disconnected may never reach the host.

## Offline verification

Run `dotnet test tests/Hermes.Messaging.Tests` from the solution directory. Fixtures exercise all eight configurations, HTTP, WebSocket and Signal event streams, sender and channel rejection, bot loops, restart recovery, reply routing, conversation selection, reset races, encrypted-room rejection and CLI host callbacks. Run `dotnet test tests/Hermes.Application.Tests --filter FullyQualifiedName~Messaging` for the native conversation callbacks. The tests use synthetic credentials with in-memory transports. They start no bridges and send no live messages.

Email tests adapt [upstream mail fixtures](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tests/gateway/test_email.py) to an in-memory mailbox. They parse real MIME bytes and exercise header rejection before body reads, authentication alignment, mailbox restarts, thread isolation, recipient revocation, duplicate messages and unconfirmed delivery. They do not authenticate with a provider or test a live TLS connection.

The embedded Signal events come from the upstream [SSE resume test](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tests/gateway/test_signal_sse_resume.py). WhatsApp samples come from the upstream `extractBridgeEvent` and `bridgeAuthProof` helpers applied to synthetic input. These fixtures verify the expected wire formats, proof checks and routing. Live authentication and platform permissions require accounts you control.

Telegram tests use a synthetic Ogg header marker matching the [upstream voice fixture](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tests/gateway/test_spoken_wake_word_gate.py). They run the native speech client against a fake multipart endpoint, including checks for duplicate notes, revoked access, changed providers and malformed downloads. They use no recordings or speech service accounts.

Scheduled-report tests use fake service responses on all five outgoing platforms. They cover profile separation, credential rotation, account and address changes, revoked access between chunks, encrypted rooms, rate limits, lost responses and cancellation during delivery.

The chat control fixtures exercise concurrent senders, threads, accounts and channels. They also check late responses, replayed stops, revoked permissions, model choices, interrupted multi-part replies and recovery of pending work from an older messaging journal. Run `dotnet test tests/Hermes.Application.Tests --filter FullyQualifiedName~Messaging` for additional tests with an offline provider. These verify prompt replay, non-destructive undo, style isolation, chat-only permissions, private insights, usage attribution and context estimates after compression.
