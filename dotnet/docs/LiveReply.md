# Watch one reply on this device

Live viewing is off by default. You can show the current assistant response in a second local window while keeping the original window in control of the chat. The desktop and the [interactive terminal](TerminalLive.md) can watch each other.

**Choose a trusted viewer.** Both clients must already have access to the same private chat under the same OS account and profile. An assistant can repeat private information from previous turns, tools or files. Keep the invitation off recorded screens, shared clipboards, shell command lines and chat messages.

## Share

1. Open the same saved private chat in both windows. Finish queued or automatic work first.
2. In the writer, type `/live share`. On the desktop you can also use `/live` and choose **Share my next reply**. Check the conversation and confirm.
3. In the other window, type `/live watch`. Enter the complete invitation only in the masked field. The viewer has two minutes to connect.
4. Check `/live status` in the writer, then type a fresh plain text message. Only this direct reply is shared. The writer keeps all approvals, questions, steering and cancellation controls.
5. To end viewing early, use `/live stop`. The current generation can continue privately. A dropped or expired connection requires a fresh invitation for a new turn.

The invitation applies to the selected chat, its saved position and provider. If these change before submission, review the unsent message. Make another explicit choice to share or send privately. A rejected or spent invitation cannot submit again. Nothing is sent merely by arming a reply or connecting a viewer.

![Writer review naming the profile, chat and model before creating an invitation](images/live-consent.png)

## What appears

The viewer sees temporary replacements for the visible text of the current assistant response. When the writer saves a message, the preview clears. A tool call, tool result or steering message starts a new boundary. Short replies may finish before a preview appears. Read saved messages in the ordinary chat history.

The preview omits separate reasoning, tool arguments and results, user input, approvals, attachments, diagnostics and internal prompts. Hermes screens assistant text for inline thinking blocks, known credentials and recognizable secret formats. Possible split credentials can delay the end of the preview. Unsafe text and segments over 64 KiB can leave it blank. Filtering cannot guarantee that every sensitive value is recognized.

The viewer makes no model request and never writes a partial transcript. The normal chat retains its usual history and usage. The preview and invitation have no history, backup or replay mechanism. Viewing ends when the turn ends, when either side closes the connection, or after at most 30 minutes.

![Read-only viewer with the incoming text in a separate panel above its unsent draft](images/live-preview.png)

## Limits

Sharing excludes API and gateway chats, managed GGUF sessions, queued submissions, automatic or unattended turns, subagent output, file selections, attachments and skill bundles. The selected provider stays in use for the shared turn. A viewer cannot switch providers or approve actions.

If a connection fails, compare the account, profile home and chat ID in both windows. A branch, a copied database or a restored profile cannot use the original invitation. See [local transport and platform limits](LiveTransport.md) for pipe availability, temporary directory settings and scope checks.
