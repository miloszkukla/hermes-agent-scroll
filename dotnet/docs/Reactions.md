# Quick reactions

Open **Settings → Behavior → Quick reactions**, or find **Quick reactions** in the command palette with Ctrl+K or Cmd+K. Turn on **Show quick reaction buttons in private chats** and choose **Save reactions**. This saves the choice immediately for the current local profile. It starts off.

Use the smile button by a saved message or answer. Choose **❤️ Love**, **👍 Like**, **👎 Dislike**, **😂 Laugh**, **‼️ Emphasis** or **❓ Question**. A different choice replaces your previous reaction. Select the same choice again to remove it.

The picker supports Tab and the arrow keys. Press Enter or Space to choose and Esc to dismiss. The buttons carry text labels for keyboard and screen-reader users. The exact emoji appearance depends on installed fonts.

![An emphasis reaction on the second of two similar conversations](images/quick-reactions-split.png)

## Where reactions appear

Your reaction belongs to one saved message. Repeated text in the same chat or another chat has independent choices. Earlier transcript pages retain their badges, including turns preserved through compression. Expand a large preview before reacting. Streaming text, interrupted replies, tool activity and automatic prompts have no picker.

Turning off the controls keeps saved badges visible. Archived chats also show existing badges without allowing changes. Deleting a message or chat removes its reactions. A rewind into a new private branch starts without badges.

Another desktop window using the same profile sees changes on refresh. If a picker goes stale, reopen it to see the current choice. The app checks the original database, chat, saved row and reaction revision before writing. Clearing a reaction retains only a revision guard for that row.

## Privacy and compatibility

These are your private annotations. The six choices follow the original desktop’s quick picker. This native feature does not offer a full emoji catalog, agent reactions or remote synchronization.

The local database stores the setting and reactions separately from the transcript. A reaction stores a message ID, the selected emoji and a revision. It adds no copy of your text. Model requests, learning, messaging, shared API sessions, exports and [portable backups](Backup.md) receive no reaction data. Existing profiles and older archives start with the controls off and no new annotations.
