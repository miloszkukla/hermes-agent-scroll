# Edit an earlier terminal prompt

In an active private [terminal chat](CLI.md), go back to a question without deleting the original conversation. Every branch starts immediately before the selected question. Choosing a prompt never sends it.

| Command | What happens |
| --- | --- |
| `/undo` | Open a branch before your most recent prompt. |
| `/undo 3` | Go back three prompts. A larger count stops at the first one. |
| `/rewind` | Browse prompts. You can also press Esc twice at an empty `you ›` prompt in the interactive editor. |
| `/rewind 2` | Edit the second prompt from the start. The branch opens when you submit the edit. |
| `/rewind fork 2` | Open that branch immediately and prepare the second prompt for editing. |

The picker shows ten prompts per page, newest first. Type `older` or `newer` to change pages. Enter a displayed number to edit, or `fork N` to branch immediately. Press Enter on a blank line or type `q` to cancel.

At `edit ›`, revise the text and press Enter to send. Leading slashes in the editor are literal. Esc or an empty edit cancels. In a plain terminal such as `TERM=dumb`, type a replacement below the unsent draft. An empty line cancels and a slash command leaves the edit. Hermes asks for a replacement if the old prompt exceeds 16,384 characters or appears to contain sensitive or hidden text.

An immediate branch remains open if you cancel. Type `/resume SOURCE_ID` using the original chat ID shown when the branch opened. If another client changed the source before branching, select the prompt again.

Earlier attachments stay with the original prompt. Use `/attach PATH` outside the editor to stage a file. Pending files and skills need confirmation before sending an edit. Saved [workspace references](TerminalReferences.md) need a fresh preview and approval of the current contents.

Rewinding leaves workspace files and external actions unchanged. In the original chat, `/checkpoints` lists file snapshots available in this process. Use `/rollback [ID]` to restore one.
