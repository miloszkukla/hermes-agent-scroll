# Telegram transfer controls

Use the [local review guide](Transfers.md) to approve a destination and prepare a continuation note. This page covers what the [messaging host](Messaging.md) accepts from Telegram, when the note leaves the machine and how to recover from an interrupted request.

**Sending `/handoff pull` asks the bot to send the entire reviewed note to this Telegram chat.** A pull is already a disclosure. Accepting is a separate choice that starts a new conversation in this account’s isolated messaging profile.

## Commands in the private chat

| Type in Telegram | Effect |
| --- | --- |
| `/topic` or `/topic status` | Identify the current route as the main private chat or a distinct private topic. Show Telegram’s topic capabilities when known. |
| `/topic help` | Explain topic isolation and how to resume conversations within this topic. |
| `/sethome` or `/set-home` | Request local review of this exact destination. Give the request ID to the operator. |
| `/handoff` | Show instructions without retrieving a note. |
| `/handoff pull` | Request the pending reviewed note in the approved chat and topic. |
| `/handoff accept ID` | Use the exact 32-character lowercase hexadecimal offer ID shown with the note. Select a fresh chat with the note as context. |

Type the command as one plain text message. Use lowercase and single spaces. A Telegram command suffix for the authenticated bot is supported, such as `/topic@YourBot status`. Numeric account IDs, topic IDs, display names and destination aliases in the command cannot select a recipient. A forwarded message, caption, voice recording or transcription cannot act as consent.

The operator and recipient each have a separate decision. The operator reviews `/sethome approve ID` locally and offers a note with `/handoff telegram`. Creating an offer sends nothing. The recipient explicitly pulls the note and can then accept it. These controls do not start a model turn. A later message can send the accepted context to the profile’s configured model.

## Identity and timing

- Configure `TELEGRAM_BOT_TOKEN` and an explicit `TELEGRAM_ALLOWED_USERS` list for the [messaging host](Messaging.md). Each user ID must be an exact positive decimal identifier. A wildcard grants no access. Keep the token out of chat and command arguments.
- The host authenticates the bot through `getMe` at Telegram’s fixed Bot API endpoint. The token must still belong to that bot, and the sender must match the private chat ID. A topic requires both Telegram’s topic flag and a positive thread ID. Conflicting metadata is rejected. Missing bot capability flags are reported as unknown.
- The destination includes the bot, user, chat, actual topic and messaging journal. The main private chat and each topic have distinct histories. Replacing the journal with a fresh one requires a new destination review.
- Use one host per profile. Its clock must track Telegram time. Actionable requests expire after two minutes, including time spent waiting behind another turn. A missing, malformed or future message date prevents the action. Send a pull after approval and an acceptance after the first pull. Telegram timestamps have one-second precision, so a request in the same second can require a fresh command.
- New requests, pulls and acceptances are withheld while the operator pauses service. A paused request stays withheld after service resumes. Local help and route status remain available.

Group chats and other adapters cannot request, pull or accept these transfers. The native topic control leaves Telegram settings alone. Use `/resume` within the intended topic to return to a conversation there. Scheduled report destinations and message delivery preferences remain independent.

## Lost replies and interruptions

The host reserves transfer commands before ordinary chat dispatch. Each admitted event has a durable receipt and a snapshot of the conversation selection. A fresh `/new`, `/stop` or subsequent selection invalidates older claims, even if the previous chat becomes current again. Acceptance verifies the still-running receipt and selection revision, records a unique publication and updates the route in one SQLite transaction. The new chat starts without any prior model or personality override.

A private pull uses one Telegram reply to the verified chat and thread, with content protection requested and link previews disabled. The host keeps the outgoing note out of the messaging reply queue. Telegram still receives the text. A lost confirmation can mean the recipient saw the note. Revocation cannot recall copies already disclosed.

Interrupted controls and uncertain replies are never automatically sent again. Check the current conversation and ask the operator to check `/handoff status` before trying again. A new explicit acceptance can complete an interrupted creation for the same unchanged destination. An already published handoff cannot overwrite a later selection. If the route, permissions or offer changed, cancel the stale offer locally and repeat the review.

## Upstream scope

Pinned main can [set a platform home](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/gateway/slash_commands.py#L973-L1013), [manage Telegram topic sessions](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/gateway/slash_commands_session.py#L1143-L1208) and [move a live session into messaging](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/gateway/run_startup.py#L1921-L1965). The native implementation limits the home to reviewed continuation notes, keeps topic controls informational and preserves the local conversation. The recipient receives only the explicitly reviewed note.
