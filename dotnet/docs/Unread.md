# Unread replies on this device

**NEW** in the desktop sidebar means a saved private chat has a completed reply you have not viewed yet. If several answers arrive, the newest one determines the badge. **LIVE** takes precedence while the chat is running.

Open the chat in the selected pane and follow it to the latest reply. The badge clears on the next refresh once the answer has reached the screen. It stays while a dialog is open, the window is minimized or inactive, or the chat is in the other pane of a split view. Reading an older page, scrolling up and viewing an abbreviated preview also defer this. Another desktop window showing the reply in the foreground can clear the same badge.

- Use **Chat actions → Mark read** to acknowledge one chat without opening it.
- Use **Mark all private chats read…** in Chat actions or **Mark all private chats read** in the command palette. Review the profile and count before confirming. This includes all unarchived private chats, even those outside the current filter or page.
- Replies arriving after the menu or confirmation opened stay unread. Repeat the action to include them.

![Confirming the number of unread chats before marking them read](images/unread-all.png)

## What counts

Successful assistant answers saved by a native client in the same profile count, including local model and Mixture of Agents answers. Drafts, prompts, tool calls, partial streams, interrupted replies and hidden summaries do not count. A change to a title, pin, model or usage counter cannot create an unread reply.

The original desktop tracks per-profile completion markers and message counts. The native clients share one pair of chat and message IDs for each unread conversation in `conversations.db`. Saving the reply and replacing the marker happen together. This keeps changes visible after a restart, even if the desktop was closed while another native client finished. The marker contains no message text and does not change chat activity dates or automatic deletion settings.

## History and scope

Existing history starts read when upgrading. A client built before this feature cannot create markers. Compression preserves the original visible message ID. Archiving or deleting a chat clears its marker. Restoring an archived chat keeps its old replies read. A [rewind or branch](Storage.md) starts a separate chat without copying the badge. Imports and [portable backups](Backup.md) bring across conversation history without unread state.

The private action applies only to the current native profile. Gateway badges, API-managed sessions, the routine inbox and temporary tab activity indicators have separate handling.
