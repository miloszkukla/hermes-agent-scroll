# Reopen a closed tab or undo an archive

These controls apply to private chats on this device. Both histories belong to the current desktop window. Switching agents, changing between local and connected mode, or closing the window clears them.

| What you want to do | Where to find it | Shortcut |
| --- | --- | --- |
| Reopen the most recently closed chat tab | Chat menu or Command center → **Reopen closed tab** | Ctrl+Shift+T |
| Undo the latest archive | **Undo** in the archive notice | Ctrl+Z |
| Choose a particular archive | **Recent…** in the notice, or Command center → **Undo a recent archive** | Ctrl+K opens Command center |

Use Command in place of Ctrl on macOS. The recovery shortcuts yield to editors, editable controls and open dialogs. If the composer has focus, Ctrl+Z remains text undo. Use the chat menu or Command center for recovery without leaving the composer.

![A recent archive with Undo and Recent actions](images/undo-archive.png)

## Reopening a tab

Close a saved chat with the tab’s close button, middle-click or Ctrl+W. Reopening puts the chat back near its previous position and focuses it. The window remembers up to 50 distinct closed chats, most recent first. Opening a chat through any other route removes it from this list.

Reopening uses the regular chat loader. It reads the current transcript and draft, including edits from another client. If the draft you are leaving conflicts with a saved edit, compare the drafts first and try again. A missing or archived chat is skipped. A similarly named chat cannot take its place.

An unsaved new-chat tab, a running turn, a shared API chat, an active standalone model and a connected chat do not enter this history. A running turn can continue after you close its tab. Open it from the conversation list to check its progress. Recovery does not start a model request, grant an approval or drain a queue.

## Undoing one archive

Choose **Archive** from a private chat’s menu. **Undo** belongs to that specific archive. **Dismiss** hides its notice. The last 10 distinct archive actions remain available through the recent archive picker until used or superseded. Restoring a chat returns it to the conversation list and leaves your current editor in place.

Another client may have restored, archived again, renamed, pinned or deleted the chat. An outdated Undo cannot change that later state. If Hermes cannot verify the archive, inspect **Archived** and choose a chat manually. If a chat is temporarily busy, retry the same action after it becomes available.

Undo cannot recover a permanent deletion. The short-lived lists store no copies of transcripts, drafts, attached files, tool permissions or queue approvals.
