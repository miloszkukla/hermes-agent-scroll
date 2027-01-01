# Reading settings

Open **Ctrl+K → Reading settings** or **Settings → Behavior → Reading settings**. Choose a chat text scale and a session list layout. The samples update as you select each option. **Apply** saves both choices. **Cancel** leaves them unchanged. **Reset** selects the defaults for both, ready for you to review.

![Previewing larger chat text and a detailed session list](images/reading-scale-dialog.png)

## Adjust text while reading

| Action | Windows and Linux | macOS |
| --- | --- | --- |
| Next larger size | Ctrl + plus or equals | Cmd + plus or equals |
| Next smaller size | Ctrl + minus | Cmd + minus |
| Restore the default size | Ctrl + 0 | Cmd + 0 |

These shortcuts save immediately. They work in the conversation and composer, including during a reply. Search and settings fields keep their editing shortcuts. The reset shortcut leaves the sidebar alone.

The six sizes are **90%, 100%, 110%, 125%, 150% and 175%**. The default **110%** preserves your agent’s original text size. For example, 150% displays a 15-unit base at about 20.5 units. Change the base size or typeface in **Appearance**.

Text scales in both chat panes, including the composer, live replies, Markdown headings, code and tool details. The smallest sizes have legibility limits. Buttons, approval dialogs and window controls retain their usual size. A change keeps drafts, attachments, queued work and provider reviews intact.

## Choose a session list layout

| Layout | Pinned and recent chats |
| --- | --- |
| **Compact** | One title line with the usual age or status indicator. This is the default. |
| **Comfortable** | Adds the local date and time of the last update. |
| **Detailed** | Allows a second title line and adds activity such as pinned, current or working. |

Search results keep their existing matching excerpts. The list uses information already available to the window. Selecting a layout never retrieves extra messages, model IDs or file paths.

## Where choices are saved

The desktop stores these choices in `reading.json` in the local Hermes home. Each home has its own file, shared by its agent profiles. The reading dialog saves independently of its parent Settings window. Canceling the outer window leaves any reading choices you already applied in place.

Hermes checks the file before replacing it. An unreadable, linked or unrecognized file is left intact. If another window changed the choices while you were reviewing them, reopen **Reading settings** to see the current values.
