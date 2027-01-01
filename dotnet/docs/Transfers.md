# Continue a private chat in Telegram

An operator can offer one short note from an idle local conversation to an approved Telegram private chat. The recipient first requests the note and then decides whether to use it in a new chat. The original conversation and the recipient’s previous chat stay intact.

**A pull reveals the entire note to Telegram and the recipient.** Accepting creates a new chat without contacting a model. A later question in that chat can send the note to the configured provider and incur ordinary usage charges.

## Approve a destination

1. Configure [messaging](Messaging.md) for a dedicated profile. The messaging host and the local desktop or terminal need the same profile, Telegram bot credentials and explicit sender allowlist. Run one messaging host for that profile.
2. In the intended private Telegram chat or topic, send `/topic status` to check the destination. Send `/sethome` there to request approval. Telegram returns a request ID valid for 15 minutes.
3. In the local private desktop or interactive terminal, use `/sethome` to list requests. Enter `/sethome approve ID` with that exact request ID. Compare the profile, numeric bot ID, sender, chat and actual topic with the intended destination before confirming. The root conversation and every private topic are distinct.

The pin applies only to continuation notes. It grants no bot access and leaves scheduled reports, routines and delivery preferences unchanged. A new approved pin cancels the previous offer and clears other pending requests. Use `/sethome revoke` locally to remove the pin and its offer. The alias `/set-home` also works.

![Review of the private account, bot, topic and expiration for a synthetic Telegram request](images/telegram-home.png)

## Offer and accept a note

1. Select the local private conversation and finish any running or queued work. Enter `/handoff telegram`. Type the note when prompted. Keep it out of the command itself.
2. Review the destination, source chat, expiry and **exact text** available on request. Confirm only if the recipient should read that text. Saving an offer sends nothing. Inform the recipient separately.
3. Within 15 minutes of the review, the same Telegram account in the approved chat and topic can send `/handoff pull`. This asks the bot to disclose the note. Bare `/handoff` displays guidance only.
4. To continue, the recipient replies `/handoff accept ID` using the exact offer ID shown with the note. The bot selects a new chat in that sender’s isolated messaging profile. A subsequent ordinary message starts the first model turn.

Telegram records message times to the second. Send a pull after the approval second, and send acceptance after the first pull second. If either happens in the same second, wait a moment and issue a fresh command. Commands older than two minutes, from the future or missing a verified date are refused. Keep the bot host’s clock accurate. The operator’s local review steps require no delay.

The note is plain text limited to 2,000 UTF-16 code units and 4,096 UTF-8 bytes. Use ordinary readable text and line feeds. Slash-command lines, file references, live invitations, hidden controls and detected credentials are refused. Check for sensitive information yourself. The checks cannot identify every secret.

No transcript, draft, files, tools, credentials, model selection, style or workspace permissions are copied from the original chat. The new chat records the note as attributed context. The messaging retry and undo controls skip that context when selecting user turns.

![Final review of the exact message and recipient before the note becomes available](images/telegram-note.png)

## Check, cancel or recover

- Use `/handoff status` locally to check the outstanding offer and whether the recipient has requested it. Treat a requested note as disclosed even if no delivery confirmation arrived.
- Use `/handoff cancel` locally to withdraw an offer. Cancellation and revocation block future admissions. Once a pull has been approved, that reply may still reach Telegram even if you revoke the destination before delivery. Both remain available while the operator has paused new work.
- An offer belongs to the reviewed profile, source state, pin revision and exact Telegram route. A different sender, bot, topic, revoked permission, changed source, active work or expired approval blocks use. Editing or archiving the source can require a fresh offer. A changed destination conversation after a pull also requires fresh review.
- If a reply is lost, check the current conversation before requesting another pull or acceptance. A fresh explicit acceptance can reuse a matching creation receipt after interruption. It cannot create a duplicate or switch back over a later selection. If the state is uncertain, cancel the stale offer locally and review a new one.
- The messaging journal never automatically retries these controls. A process failure before route publication can leave a reserved copy of the explicitly accepted note in the isolated recipient database. It cannot be selected through the ordinary messaging history until publication succeeds.

Requests and pending offers are local operational data. Expiry prevents further use. It does not securely erase database pages. Profile backups omit the pin, pending requests, offers, journal and acceptance receipts. A restored or copied profile requires a fresh destination request and local approval. Replacing the journal or either conversation database also invalidates the corresponding authority.

Only authenticated Telegram private messages support this flow. Group conversations, other adapters, voice transcriptions and connected gateway chats cannot grant or accept these transfers. No operator can enable them by putting a command in an automated report.
