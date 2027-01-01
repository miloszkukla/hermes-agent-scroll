# Find a terminal command

Open `hermes-dotnet chat` and wait for the `you ›` prompt. Press **Ctrl+P** or enter `/palette`. Type part of a command or description. You can also start with a filter, for example `/palette hstry`.

Use **↑** and **↓** to move, **Page Up** and **Page Down** to scroll, or **Home** and **End** to jump. **Backspace** removes a character and **Ctrl+U** clears the filter.

**Enter stages the highlighted command.** Edit the staged line, add any arguments and press Enter again to submit it. Buffered keystrokes are discarded when the picker closes. **Esc** returns to the prompt without choosing anything.

If the prompt already contains text, Ctrl+P opens a read-only list. Enter or Esc returns to your unchanged draft and cursor. Clear the draft first if you want to stage a command. Up and Down still browse input history from the first or last line of the prompt.

## Search without opening the picker

| Command | Result |
| --- | --- |
| `/help` or `/?` | Show the main controls for this chat. |
| `/help context` | Match a substring of a command name, argument hint or description. |
| `/help --keep` | Find the private context compression options. |
| `/help skills` | List direct skill shortcuts in an eligible private chat. |
| `/palette rwnd` | Find `/rewind` by its letters in order. |
| `/redraw` or **Ctrl+L** | Repaint the current editor after a terminal resize or display glitch. |

The picker ranks exact command names, prefixes, substrings, letters in order and then description matches. A search result always inserts the exact command name. For example, searching for `hstry` stages `/history ` with a space for arguments.

## What stays private

Private chats can show skill and bundle descriptions when the Skills toolset is available. The list excludes skill bodies and bundle instructions. Browsing never activates a skill. Connected chats and the standalone GGUF terminal have separate command lists and show no private library shortcuts. The selected owner can still decline an unsupported operation.

Use the picker at the ordinary idle prompt. Approval prompts, rewind edits, steering and pasted messages retain their own input rules. Pasting into the picker is ignored. During a response, `/stop` stays available to interrupt it. Opening the picker leaves attachments, queued messages and held drafts untouched.

Redraw clears the visible viewport and repaints the editor. It keeps the chat and scrollback, without replaying earlier prompts or approval details. `/clear` starts a new conversation where supported.

Without an interactive editor, `/palette` prints matches for manual entry. `/redraw` leaves plain output unchanged. Only terminals with bracketed paste support can reliably distinguish paste from typing. See the [terminal guide](CLI.md) for other input modes.
