# Choose a conversation in the terminal

Use a name you will recognize when returning to a project. A private name belongs to one Hermes profile. A gateway name belongs to the connected owner. Check the ID with `/title` before sharing a prompt.

```sh
hermes-dotnet chat --name "Release notes" --workspace .
hermes-dotnet chat -c "Release notes"
hermes-dotnet chat -c "Next release" --create-if-missing
hermes-dotnet chat -c --workspace .
hermes-dotnet chat -r SESSION_ID
```

| Option | Selection |
| --- | --- |
| `--name NAME` | Create a fresh conversation. A conflicting private name fails before a prompt is sent. |
| `-c NAME` or `--continue NAME` | Open a named conversation. In private chat this always looks up the title, even when it resembles another chat’s ID or a number. |
| `-c NAME --create-if-missing` | Resolve the name or create it in one operation. An existing chat keeps its workspace. |
| `-c` | Open the most recently updated private conversation. An explicit workspace or project narrows the lookup. A connected terminal asks the owner for its latest CLI conversation. |
| `-r ID` or `--resume ID` | Resume by ID. A unique private prefix also works. Use complete IDs for automation and connected sessions. |

Private names allow 100 Unicode characters. Whitespace is normalized. Hidden controls are rejected. A private name remains reserved while its chat is archived. Restore it first or choose a different name. Selecting a chat leaves existing provider review requirements in place.

## Browse and select

Use `/resume` to see up to ten chats at a time. Type a displayed number at the `pick ›` prompt. Press Enter to cancel. Use `n` and `p` for adjacent pages. After 100 pages, narrow your search. A plain number at `you ›` is always a message.

| Command | Result |
| --- | --- |
| `/resume full` | Include full IDs, models and message counts. |
| `/resume all` | Browse all accessible active chats within the current selection scope. Archived and API-managed chats stay out of the private picker. |
| `/resume search release` or `/resume --search release` | Filter by title, ID or matching visible text in private chat. Connected search follows the owner's indexing rules. |
| `/resume 2` | Select the second chat from a fresh first page. For a numbered match in a previous search, reopen that search and use its picker. |
| `/resume Release notes` or `/resume SESSION_ID` | Open a specific chat. Use quotes for reserved names such as `/resume "latest"` or `/resume "5"`. |
| `/continue` | Select the latest conversation. |

Choose a displayed row when working across clients. Its selection refers to the displayed ID. If the private conversation or native gateway selection changed, refresh the list and choose again. A classic gateway has fewer revision checks. The terminal checks the returned ID and title. A failed selection leaves the current conversation in place.

## Name or branch

```text
/title Release notes
/branch --here Alternate wording
/title
/resume Release notes
/new Next release
```

Use `/title` to display the active ID and name, or `/title NAME` and `/rename NAME` to set a title. `/new`, `/reset` and `/clear` start a fresh chat with an optional title. `/clear` also clears the visible screen on a supported terminal.

`/branch` and `/fork` copy the current conversation through its latest saved turn and select the new copy. The optional leading `--here` means the current boundary. Branches keep the source conversation intact. For an earlier boundary use [prompt rewind](TerminalRewind.md) or `hermes-dotnet sessions branch SESSION_ID --through SEQUENCE --name "Early copy"`. That administrative command can also create a private copy of a shared API chat.

## Drafts, queues and paste

- A saved desktop draft stays in its own chat. A terminal draft held by pause or a declined file review blocks switching. Type `/draft` to retry in place, `/draft discard` to drop it, or enter a replacement.
- When switching from an existing private chat, staged files and loaded skills stay in this process under the source ID. Return to that chat and type `/draft` to put them back into the composer. This restores the staged input without sending it. `/draft discard` drops it. Restore requires the same workspace, provider and model. The terminal keeps at most eight parked sets, up to 32 million encoded characters in total. Close the terminal to release them. A fresh composer with staged input needs a name or an initial message before it can be left.
- Each [queue](TerminalQueue.md) belongs to its original chat. Returning to a chat gives no permission to drain held messages. A connected chat with pending images or side work must resolve them first.
- Supported terminals use bracketed paste. A complete paste becomes editable message text. Review it, then press Enter to send literally, even if it starts with `/new` or `/approve`. Esc clears the editor. Pasted input cannot answer an approval or a picker. During a response an ordinary paste waits for the next composer. The private terminal preserves an existing draft if another paste arrives.
- The editor rejects embedded control sequences and paste bodies over 128 KiB of UTF-8. A partial paste waits for its terminator. Ctrl+C cancels the current operation. Terminals without bracketed paste, including `TERM=dumb`, cannot distinguish pasted keystrokes from typing. For long or untrusted text use [the external composer](TerminalComposer.md).

## Connected conversations

The gateway owns the list, mount, title and branch. No local private session is created. Start with `hermes-dotnet gateway chat --name "Release notes"` on a native owner. The owner selects the workspace and model for a named creation. Classic owners can resolve or create a name but cannot promise fresh creation, so `--name` and `/new NAME` are refused there. With `-c NAME --create-if-missing`, inspect the reopened conversation interactively before providing a prompt. A classic owner cannot use this option to receive an immediate startup prompt.

Wait for the current response to finish before changing chats. Standalone GGUF sessions stay on their original model and do not support switching, naming or branching while running.
